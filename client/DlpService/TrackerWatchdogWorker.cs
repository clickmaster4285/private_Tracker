namespace AlphaAITracker.Service;

/// <summary>
/// Keeps the user-session tracker alive after Task Manager "End Task".
/// LocalSystem cannot make a process truly unkillable for a local admin, but
/// restarting within seconds restores tracking. Skips when teardown.ok exists
/// (authorized uninstall) or device.auth is missing (logged out / wiped).
/// Always relaunches the normal headless <c>--background</c> tracker when its mutex is free.
/// </summary>
internal sealed class TrackerWatchdogWorker : BackgroundService
{
    private readonly DlpConfig _cfg;
    private readonly ILogger<TrackerWatchdogWorker> _log;
    private DateTimeOffset _lastLaunchAttempt = DateTimeOffset.MinValue;

    private static string TrackerMutexName => $@"Global\{ServiceIdentity.AppMutex}";

    public TrackerWatchdogWorker(
        DlpConfig cfg,
        ILogger<TrackerWatchdogWorker> log)
    {
        _cfg = cfg;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            // Linux user-unit Restart=always owns tracker reopen (L2 handoff).
            _log.LogInformation("Tracker watchdog parked (Windows-only; Linux uses user systemd)");
            return;
        }

        if (!_cfg.WatchdogEnabled)
        {
            _log.LogInformation("Tracker watchdog parked (ALPHA_DLP_WATCHDOG=false)");
            return;
        }

        // Short settle; post-update relaunch_tracker must not wait a full 20s if the
        // service just came back from a silent apply.
        try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
        catch (OperationCanceledException) { return; }

        var poll = TimeSpan.FromSeconds(Math.Clamp(_cfg.WatchdogPollSec, 3, 60));
        var exeName = ServiceIdentity.ExecutableName;
        _log.LogInformation(
            "Tracker watchdog active (process={Name}, poll={Poll}s)",
            exeName, poll.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Watchdog tick failed");
            }

            bool woken;
            try { woken = await DlpSignals.WaitTrackerLaunchAsync(poll, stoppingToken); }
            catch (OperationCanceledException) { break; }
            if (woken)
                _lastLaunchAttempt = DateTimeOffset.MinValue; // user switch: skip the 15 s cooldown
        }
    }

    private void Tick()
    {
        if (File.Exists(TeardownGate.PathIn(_cfg.DataDir)))
            return;

        // (One user at a time is enforced by SessionSwitchWorker every 2 s.)

        // Face Gate session: only the camera screen runs there, never the tracker.
        if (FaceGate.Enabled)
        {
            var screenSession = MachineInventory.ActiveConsoleSessionId();
            if (screenSession >= 0 && FaceGate.IsGate(MachineInventory.SessionUserName(screenSession)))
                return;
        }

        // Nobody signed in at the screen (sign-out / restart): forget the last user so the
        // sign-in screen pre-selects nobody — employee accounts have no password.
        var forgot = MachineInventory.ForgetLastSignedInUser();
        if (forgot != null)
            _log.LogInformation("Sign-in screen: {Note}", forgot);

        // Stale update_in_progress (failed helper) must not park relaunch forever.
        if (UpdatePaths.IsUpdateInProgressBlocking())
            return;

        // Normally only relaunch after an Alpha login exists. Exception: the person at the
        // screen is signed into a Windows account Alpha created for an employee — start the
        // tracker there so it signs that employee in automatically (fresh PC, first sign-in).
        var hasLogin = DeviceCredentialStore.TryLoad(out _, out var tok) && !string.IsNullOrWhiteSpace(tok);
        var employeeAtScreen = MachineInventory.ActiveUserIsAlphaManaged(MachineAccountWorker.ManagedMarker);
        if (!hasLogin && !employeeAtScreen)
            return;

        // The tracker follows the employee at the screen: a tracker left running in another
        // (switched-away) session — e.g. the admin's, started by the installer — holds the
        // one-per-PC lock and would keep this employee's tracker from ever starting.
        if (employeeAtScreen)
        {
            var closed = MachineInventory.CloseTrackersOutsideActiveSession(ServiceIdentity.ExecutableName);
            if (closed > 0)
            {
                _log.LogWarning("Watchdog: closed {N} tracker(s) in other sessions — starting it for the employee at the screen", closed);
                _lastLaunchAttempt = DateTimeOffset.MinValue;
                Thread.Sleep(1500); // let the old instance release its lock
            }
        }

        var path = ResolveClientExe();
        if (path is null)
        {
            _log.LogDebug("Watchdog: client.exe not found under Program Files");
            return;
        }

        // Celebration UI removed — never launch --celebrate-update; clear leftover flag.
        UpdatePaths.ClearCelebrate();

        // Post-silent-update: helper cleared in_progress and asked us to bring the tracker back.
        var afterUpdate = UpdatePaths.ConsumeTrackerRelaunchRequest();
        if (afterUpdate)
        {
            if (UserSessionProcessLauncher.IsNamedMutexPresent(TrackerMutexName))
            {
                _log.LogInformation("Watchdog: post-update relaunch skipped — tracker already running");
                return;
            }

            _log.LogWarning(
                "Watchdog: post-update relaunch — starting --background --restart {Path}", path);
            UserSessionProcessLauncher.TryLaunch(path, "--background --restart", _log);
            _lastLaunchAttempt = DateTimeOffset.UtcNow;
            return;
        }

        if (UserSessionProcessLauncher.IsNamedMutexPresent(TrackerMutexName))
            return;

        if (!CooldownOk(ref _lastLaunchAttempt))
            return;

        _log.LogWarning("Watchdog: tracker mutex free — relaunching --background {Path}", path);
        UserSessionProcessLauncher.TryLaunch(path, "--background", _log);
    }

    private static bool CooldownOk(ref DateTimeOffset last)
    {
        if (DateTimeOffset.UtcNow - last < TimeSpan.FromSeconds(15))
            return false;
        last = DateTimeOffset.UtcNow;
        return true;
    }

    internal static string? ResolveClientExe()
    {
        var name = ServiceIdentity.ExecutableName + ".exe";
        var folder = ServiceIdentity.DisplayName;
        var candidates = new[]
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                folder, name),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                folder, name),
        };

        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        var beside = Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(beside)) return beside;

        return null;
    }
}
