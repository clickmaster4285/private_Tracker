using System.Diagnostics;

namespace AlphaAITracker.Service;

/// <summary>
/// Shift PCs: when another employee becomes active (Switch user / sign-in), sign the previous
/// user's left-behind session out right away, make sure their tracker is gone, and start the
/// new user's tracker immediately — instead of waiting for the 60 s enforce tick + grace.
/// Polls WTS sessions every 2 s (cheap). Only acts while the single-session guard is armed
/// (ALPHA_DLP_SINGLE_SESSION on, machine not paused). Never signs out the active session,
/// the same account, or ALPHA_DLP_SINGLE_SESSION_EXEMPT_USERS.
/// </summary>
internal sealed class SessionSwitchWorker : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TrackerExitWait = TimeSpan.FromSeconds(10);

    private readonly DlpConfig _cfg;
    private readonly ILogger<SessionSwitchWorker> _log;

    public SessionSwitchWorker(DlpConfig cfg, ILogger<SessionSwitchWorker> log)
    {
        _cfg = cfg;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Face Gate hand-over / account locking / gate screen (no-op when the gate is off).
                FaceGate.Tick(_log);
                UpdateCover.Tick();

                // One user at a time (independent of DLP): whoever is signed in at the screen
                // stays; every other signed-in user is signed out at once. Off with
                // ALPHA_MACHINE_ONE_USER=false — then the DLP single-session rules below apply.
                var oneUser = !string.Equals(Environment.GetEnvironmentVariable("ALPHA_MACHINE_ONE_USER"), "false",
                    StringComparison.OrdinalIgnoreCase);
                var active = oneUser ? MachineInventory.ActiveConsoleSessionId() : -1;
                if (active >= 0 && MachineInventory.SessionUserName(active).Length > 0)
                {
                    // PC reserved by another employee still inside their (extended) shift: the
                    // newcomer is signed out, the reserving employee keeps the PC.
                    var before = SignOutIfReserved(active)
                        ? []
                        : SessionGuardEnforcer.LogoffAllExcept(active);
                    if (before.Count > 0)
                    {
                        _log.LogWarning("One user at a time: signed out {Users} — {Current} is at the screen",
                            string.Join(", ", before), MachineInventory.SessionUserName(active));
                        DlpSignals.RequestTrackerLaunch();
                    }
                }
                else if (!oneUser && _cfg.SingleSession && SessionGuardEnforcer.Armed)
                {
                    var grace = _cfg.SwitchImmediate
                        ? TimeSpan.Zero
                        : TimeSpan.FromSeconds(_cfg.SingleSessionGraceSec);
                    var signedOut = SessionGuardEnforcer.SignOutStale(grace, _cfg.SingleSessionExemptUsers);
                    if (signedOut.Count > 0)
                    {
                        _log.LogWarning("User switch: signed out previous session(s) {Who}",
                            string.Join(", ", signedOut.Select(s => s.Domain + "\\" + s.User + "#" + s.Id)));
                        await EnsureTrackersGoneAsync(signedOut.Select(s => s.Id).ToHashSet(), ct);
                        DlpSignals.RequestTrackerLaunch();
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Session switch check failed");
            }

            try { await Task.Delay(Poll, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private readonly Dictionary<string, DateTimeOffset> _reservedLogAt = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Sessions this worker asked Windows to sign out (sign-out takes 10–30 s).</summary>
    private readonly Dictionary<int, DateTimeOffset> _signingOut = new();
    /// <summary>When this worker first saw each signed-in session (who signed in first).</summary>
    private readonly Dictionary<int, DateTimeOffset> _firstSeen = new();
    private static readonly TimeSpan SignOutForget = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The employee at the screen (X) signed in while another employee (Y) — signed in EARLIER —
    /// is still inside Y's (extended) shift → sign X out and keep Y. Administrators and the Face
    /// Gate account are never signed out here. True when X is being signed out (then nobody else
    /// is signed out on this tick).
    /// </summary>
    private bool SignOutIfReserved(int active)
    {
        var sessions = SessionGuardEnforcer.SignedInSessions();
        var now = DateTimeOffset.UtcNow;
        var ids = sessions.Select(s => s.Id).ToHashSet();
        foreach (var gone in _firstSeen.Keys.Where(id => !ids.Contains(id)).ToList()) _firstSeen.Remove(gone);
        foreach (var id in ids) _firstSeen.TryAdd(id, now);
        foreach (var old in _signingOut.Where(kv => !ids.Contains(kv.Key) || now - kv.Value > SignOutForget)
                     .Select(kv => kv.Key).ToList())
            _signingOut.Remove(old);

        // X is already on the way out: do not touch anyone else meanwhile (Y keeps the PC).
        if (_signingOut.ContainsKey(active)) return true;

        var at = sessions.FirstOrDefault(s => s.Id == active);
        if (at == null || FaceGate.IsGate(at.User) || LocalAdmins.IsAdminUser(at.Domain, at.User)) return false;
        var employee = FaceGate.EmployeeForUser(at.User);
        if (employee == null) return false;
        if (TrackingStop.InForceEmployeeIds(TrackingStop.Accounts, now).Contains(employee, StringComparer.OrdinalIgnoreCase))
            return false; // restrictions removed for X on this PC
        var reserved = ShiftReservation.ReservedBy(employee, _signingOut.Keys.ToHashSet());
        if (reserved == null || reserved.SessionId == active
            || string.Equals(reserved.WindowsUser, at.User, StringComparison.OrdinalIgnoreCase))
            return false;
        // The reservation only applies to the LATER sign-in: Y must have been signed in before X
        // (a tie — e.g. right after a service restart — never signs anyone out).
        if (!_firstSeen.TryGetValue(reserved.SessionId, out var ySeen)
            || !_firstSeen.TryGetValue(active, out var xSeen) || ySeen >= xSeen)
            return false;

        if (!SessionGuardEnforcer.LogoffSession(active)) return false;
        _signingOut[active] = now;
        var key = employee + "|" + reserved.EmployeeId;
        if (!_reservedLogAt.TryGetValue(key, out var last) || now - last > TimeSpan.FromMinutes(1))
        {
            _reservedLogAt[key] = now;
            _log.LogWarning("PC reserved by {Other} ({OtherUser}) until {Until} — signed out {Employee} ({User})",
                reserved.EmployeeId, reserved.WindowsUser, ShiftReservation.Clock(reserved.Until, reserved.Zone),
                employee, at.User);
        }
        return true;
    }

    /// <summary>
    /// Sign-out lets the tracker shut down cleanly (unsent data stays in that user's profile).
    /// If it is still holding the machine-wide lock after a few seconds, end it so the new
    /// user's tracker can start.
    /// </summary>
    private async Task EnsureTrackersGoneAsync(HashSet<int> sessionIds, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TrackerExitWait;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var alive = TrackersIn(sessionIds);
            var any = alive.Count > 0;
            foreach (var p in alive) p.Dispose();
            if (!any) return;
            await Task.Delay(500, ct);
        }
        foreach (var p in TrackersIn(sessionIds))
        {
            try
            {
                p.Kill(entireProcessTree: true);
                _log.LogWarning("User switch: ended leftover tracker pid={Pid} session={Sid}", p.Id, p.SessionId);
            }
            catch { /* already gone */ }
            finally { p.Dispose(); }
        }
    }

    private static List<Process> TrackersIn(HashSet<int> sessionIds)
    {
        var list = new List<Process>();
        foreach (var p in Process.GetProcessesByName(ServiceIdentity.ExecutableName))
        {
            var keep = false;
            try { keep = sessionIds.Contains(p.SessionId); }
            catch { /* exited */ }
            if (keep) list.Add(p);
            else p.Dispose();
        }
        return list;
    }
}
