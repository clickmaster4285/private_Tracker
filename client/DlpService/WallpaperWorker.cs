using System.Diagnostics;

namespace AlphaAITracker.Service;

/// <summary>
/// Keeps the web wallpaper on every account (see <see cref="WallpaperEnforcer"/>): a full pass over
/// every profile every 60 s and at once when the web changes it (<see cref="DlpSignals.RequestWallpaper"/>),
/// and every 3 s the console user's hive + HKLM, so a value an administrator deletes or changes is
/// back within seconds. After a change it refreshes the signed-in desktop through
/// <c>client.exe --wallpaper-apply</c> (as that user).
///
/// Never paused: not for an administrator at the screen, not by "Remove restrictions" or
/// "Pause lockdown". It stops only for Remove on the web (restores every account's own wallpaper),
/// remote / Control Panel uninstall and pipe teardown (they clear it themselves), and the local
/// switch ALPHA_DLP_WALLPAPER=false.
/// </summary>
internal sealed class WallpaperWorker : BackgroundService
{
    private static readonly TimeSpan FullEvery = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ConsoleEvery = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ResultWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ExplorerWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LaunchGap = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LaunchWindow = TimeSpan.FromMinutes(10);
    private const int MaxLaunchesPerWindow = 3;

    private readonly DlpConfig _cfg;
    private readonly PolicyStore _store;
    private readonly ILogger<WallpaperWorker> _log;

    private DateTimeOffset _nextFull = DateTimeOffset.MinValue;
    private string _lastAudit = "";
    private DateTimeOffset _lastRevertAudit = DateTimeOffset.MinValue;
    private DateTimeOffset _lastErrorLog = DateTimeOffset.MinValue;
    private bool _teardownSeen;
    private Refresh? _refresh;

    /// <summary>Desktop refresh of one sign-in (session + account).</summary>
    private sealed class Refresh
    {
        public int Session;
        public string Sid = "";
        public string User = "";
        public string? ProfileDir;
        /// <summary>The wallpaper this desktop is known to show ("" = unknown).</summary>
        public string LastOkKey = "";
        /// <summary>Start of the refresh that last succeeded (or first sight of this sign-in).</summary>
        public DateTimeOffset OkSince = DateTimeOffset.MinValue;
        /// <summary>Last time we rewrote this user's values (a refresh started before it is stale).</summary>
        public DateTimeOffset LastForceAt = DateTimeOffset.MinValue;
        public DateTimeOffset DueSince = DateTimeOffset.MinValue;
        public string PendingKey = "";
        public DateTimeOffset PendingSince = DateTimeOffset.MinValue;
        public DateTimeOffset LastLaunch = DateTimeOffset.MinValue;
        public string LaunchKey = "";
        public readonly List<DateTimeOffset> Launches = new();
    }

    public WallpaperWorker(DlpConfig cfg, PolicyStore store, ILogger<WallpaperWorker> log)
    {
        _cfg = cfg;
        _store = store;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { await Task.Delay(TimeSpan.FromSeconds(3), ct); } catch { return; }
        try
        {
            WallpaperEnforcer.UnmountLeftovers(_log);
            WallpaperEnforcer.LoadFromDisk(_log);
            WallpaperEnforcer.EnsureFolderAcl();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Wallpaper: startup check failed");
        }

        var forceFull = true;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync(forceFull, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (DateTimeOffset.UtcNow - _lastErrorLog > TimeSpan.FromMinutes(10))
                {
                    _lastErrorLog = DateTimeOffset.UtcNow;
                    _log.LogWarning(ex, "Wallpaper: pass failed");
                }
            }
            try
            {
                forceFull = await DlpSignals.WaitWallpaperAsync(ConsoleEvery, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task TickAsync(bool forceFull, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (RemoteUninstall.Active) return; // the uninstall clears it itself

        if (TeardownGate.IsTrusted(_cfg.DataDir))
        {
            // Protected uninstall / teardown: the pipe already restored everything; make sure once.
            if (!_teardownSeen)
            {
                _teardownSeen = true;
                var t = WallpaperEnforcer.Clear("teardown", _log);
                if (t.Changed)
                {
                    WallpaperEnforcer.LaunchSessionRefresh(_log);
                    await AuditAsync("wallpaper_clear", t.Detail, ct);
                }
            }
            return;
        }

        var due = forceFull || now >= _nextFull;
        if (due) _nextFull = now + FullEvery;

        var cleared = false;
        if (!_cfg.WallpaperEnforce)
        {
            WallpaperEnforcer.SetLocalOff(true);
            if (due && (WallpaperEnforcer.HasAppliedState || WallpaperEnforcer.Desired.Active))
            {
                var c = WallpaperEnforcer.Clear("disabled_local", _log);
                cleared = c.Changed;
                if (c.Changed) await AuditAsync("wallpaper_clear", c.Detail, ct);
            }
            TrackSession(WallpaperDesired.Off, "off", cleared, false, now);
            return;
        }
        WallpaperEnforcer.SetLocalOff(false);

        var d = WallpaperEnforcer.Desired;
        if (!d.Active)
        {
            if (due && WallpaperEnforcer.HasAppliedState)
            {
                var c = WallpaperEnforcer.Clear("removed", _log);
                cleared = c.Changed;
                if (c.Changed) await AuditAsync("wallpaper_clear", c.Detail, ct);
            }
            // Values put back: refresh the signed-in desktop (it still shows our picture).
            TrackSession(d, "off", cleared, false, now);
            return;
        }

        if (!WallpaperEnforcer.IsReady(d))
        {
            // Picture not here (yet): the machine sync downloads it; the previous one stays on screen.
            TrackSession(d, "", false, false, now);
            return;
        }

        WallpaperEnforcer.Result r;
        if (due)
        {
            r = WallpaperEnforcer.Apply(d, _log);
        }
        else
        {
            var session = MachineInventory.ActiveConsoleSessionId();
            var sid = WallpaperEnforcer.SessionSid(session);
            var dir = _refresh is { } cur && cur.Session == session && string.Equals(cur.Sid, sid, StringComparison.OrdinalIgnoreCase)
                ? cur.ProfileDir
                : sid is null ? null : WallpaperEnforcer.ProfileDir(sid);
            r = WallpaperEnforcer.ApplyConsole(d, sid, dir, _log);
        }

        if (r.Detail.Length > 0 && !string.Equals(r.Detail, _lastAudit, StringComparison.Ordinal))
        {
            _lastAudit = r.Detail;
            if (r.Written > 0 || r.Errors.Count > 0 || due)
                _log.LogInformation("Wallpaper: {Detail}", r.Detail);
            await AuditAsync("wallpaper_apply", r.Detail, ct);
        }
        else if (r.ConsoleDrift && now - _lastRevertAudit > TimeSpan.FromMinutes(10))
        {
            _lastRevertAudit = now;
            _log.LogWarning("Wallpaper: the signed-in user's wallpaper was changed — put back");
            await AuditAsync("wallpaper_tamper", "changed on the PC — put back", ct);
        }

        TrackSession(d, d.Key, r.ConsoleWritten, r.ConsoleDrift, now);
    }

    /// <summary>
    /// Refreshes the console desktop when what it shows is not what this PC enforces: on first sight
    /// of a sign-in the desktop is assumed right (Windows applied the values at sign-in) unless we
    /// just changed that user's values; afterwards when the wallpaper changes or we rewrote values.
    /// At most one launch per 15 s and 3 per 10 min for the same wallpaper.
    /// </summary>
    private void TrackSession(WallpaperDesired d, string key, bool consoleWritten, bool consoleDrift, DateTimeOffset now)
    {
        var session = MachineInventory.ActiveConsoleSessionId();
        var user = session > 0 ? MachineInventory.SessionUserName(session) : "";
        var sid = user.Length > 0 ? WallpaperEnforcer.SessionSid(session) : null;
        if (session <= 0 || user.Length == 0 || sid is null || FaceGate.IsGate(user))
        {
            _refresh = null;
            WallpaperEnforcer.SetRefreshState(false, null);
            return;
        }
        if (key.Length == 0) return; // picture not ready: nothing to show yet

        var rf = _refresh;
        if (rf is null || rf.Session != session || !string.Equals(rf.Sid, sid, StringComparison.OrdinalIgnoreCase))
        {
            var forced = consoleWritten || consoleDrift;
            rf = new Refresh
            {
                Session = session,
                Sid = sid,
                User = user,
                ProfileDir = WallpaperEnforcer.ProfileDir(sid),
                LastOkKey = forced ? "" : key,
                OkSince = forced ? DateTimeOffset.MinValue : now,
            };
            _refresh = rf;
        }
        if (consoleWritten || consoleDrift) rf.LastForceAt = now;

        // A launched helper answered (wallpaper_apply.json in the user's LocalAppData).
        if (rf.PendingKey.Length > 0)
        {
            if (rf.ProfileDir != null && WallpaperEnforcer.ReadApplyResult(rf.ProfileDir, rf.PendingKey, rf.PendingSince))
            {
                if (string.Equals(rf.PendingKey, key, StringComparison.Ordinal))
                {
                    rf.LastOkKey = key;
                    rf.OkSince = rf.PendingSince;
                }
                rf.PendingKey = "";
            }
            else if (now - rf.PendingSince > ResultWait)
            {
                rf.PendingKey = ""; // no answer: launched again below if still needed
            }
        }

        // Due: another wallpaper than the desktop shows, or we rewrote values after the last refresh began.
        var needed = !string.Equals(rf.LastOkKey, key, StringComparison.Ordinal) || rf.LastForceAt > rf.OkSince;
        if (!needed)
        {
            rf.DueSince = DateTimeOffset.MinValue;
            WallpaperEnforcer.SetRefreshState(false, null);
            return;
        }
        if (rf.DueSince == DateTimeOffset.MinValue) rf.DueSince = now;
        if (rf.PendingKey.Length > 0)
        {
            WallpaperEnforcer.SetRefreshState(true, null);
            return;
        }

        if (!string.Equals(rf.LaunchKey, key, StringComparison.Ordinal))
        {
            rf.LaunchKey = key;
            rf.Launches.Clear();
        }
        rf.Launches.RemoveAll(t => now - t > LaunchWindow);
        if (rf.Launches.Count >= MaxLaunchesPerWindow)
        {
            WallpaperEnforcer.SetRefreshState(false, $"wallpaper keeps changing in {user}'s session");
            return;
        }
        if (now - rf.LastLaunch < LaunchGap || UpdatePaths.IsUpdateInProgressBlocking())
        {
            WallpaperEnforcer.SetRefreshState(true, null);
            return;
        }
        // Right after sign-in the desktop is not there yet: wait for Explorer (at most a minute).
        if (now - rf.DueSince < ExplorerWait && !ExplorerRunning(session))
        {
            WallpaperEnforcer.SetRefreshState(true, null);
            return;
        }
        var exe = TrackerWatchdogWorker.ResolveClientExe();
        if (exe is null)
        {
            WallpaperEnforcer.SetRefreshState(false, null);
            return;
        }

        rf.LastLaunch = now;
        rf.Launches.Add(now);
        if (UserSessionProcessLauncher.TryLaunch(exe, "--wallpaper-apply", _log))
        {
            rf.PendingKey = key;
            rf.PendingSince = now;
            _log.LogInformation("Wallpaper: refreshing {User}'s desktop ({What})", user,
                d.Active ? WallpaperPlan.Short(d.Sha256) + " " + d.Style : "own wallpaper back");
        }
        WallpaperEnforcer.SetRefreshState(true, null);
    }

    private static bool ExplorerRunning(int session)
    {
        try
        {
            var found = false;
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                using (p)
                {
                    if (!found && p.SessionId == session) found = true;
                }
            }
            return found;
        }
        catch
        {
            return true;
        }
    }

    private async Task AuditAsync(string kind, string detail, CancellationToken ct)
    {
        try
        {
            await _store.AuditAsync(kind, detail, ct);
        }
        catch
        {
            // Policy store not open (yet): the service log has it.
        }
    }
}
