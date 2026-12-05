using System.Runtime.InteropServices;
using System.Security.Principal;
using client.Configuration;
using client.Core;
using client.Core.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace client.Services;

/// <summary>
/// Shift PCs (Windows): the employee is tracked for their whole shift — screen locked or not —
/// and signed out of Windows the moment it ends, which closes this tracker and every program in
/// the session and returns the PC to the sign-in screen for the next shift.
///
/// Sign-out, not just a screen lock: shift accounts have no password, so a locked screen could be
/// reopened with one click — and with the tracker gone, nothing would show the face lock again.
/// After sign-out, signing back in outside the shift is refused by the face lock
/// (<see cref="ShiftUnlockGate"/>) and signed out again after <see cref="OutsideShiftGrace"/>.
///
/// Rules: never acts without a cached shift (no schedule → never signs anyone out); never on an
/// Administrator account (IT / <c>team</c>); off with <c>ALPHA_SHIFT_END_SIGNOUT=false</c> or
/// <c>ALPHA_FACE_SHIFT_GATE=false</c>. Unsent tracking data stays in this user's local database
/// and syncs at their next sign-in.
/// </summary>
public sealed class ShiftEndEnforcer : BackgroundService
{
    /// <summary>Local SQLite read only — short so sign-out lands within seconds of the shift end.</summary>
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(5);
    /// <summary>Signed in outside the shift: time to read the face-lock message before sign-out.</summary>
    internal static readonly TimeSpan OutsideShiftGrace = TimeSpan.FromSeconds(60);

    private readonly ILogStore _store;
    private readonly AppConfig _config;
    private readonly ILogger<ShiftEndEnforcer> _logger;

    public ShiftEndEnforcer(ILogStore store, AppConfig config, ILogger<ShiftEndEnforcer> logger)
    {
        _store = store;
        _config = config;
        _logger = logger;
    }

    /// <summary>What to do on one check (pure, unit-tested).</summary>
    internal enum Action { None, SignOutNow }

    /// <summary>
    /// <paramref name="wasInShift"/>: this session has been inside the shift at some point.
    /// <paramref name="outsideSince"/>: first check that found the session outside the shift.
    /// </summary>
    internal static Action Decide(
        ShiftUnlockGate.Decision decision, bool hasSchedule,
        ref bool wasInShift, ref DateTimeOffset? outsideSince, DateTimeOffset now)
    {
        if (!hasSchedule || decision.Allowed)
        {
            if (hasSchedule) wasInShift = true;
            outsideSince = null;
            return Action.None;
        }
        if (wasInShift)
            return Action.SignOutNow; // shift just ended
        outsideSince ??= now;
        return now - outsideSince.Value >= OutsideShiftGrace ? Action.SignOutNow : Action.None;
    }

    /// <summary>Last seconds before sign-out shown as a countdown card.</summary>
    internal const int CountdownSeconds = 5;
    /// <summary>Shift ended: how long to wait for a fresh shift download before trusting the cached copy.</summary>
    private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ConfirmPoll = TimeSpan.FromSeconds(2);

    /// <summary>True when the copy has at least one shift (weekly pattern or dated windows).</summary>
    internal static bool HasSchedule(ShiftUnlockGate.Schedule? schedule) =>
        schedule != null && (schedule.WeeklyPattern.Count > 0 || schedule.Dated is { Count: > 0 });

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !_config.ShiftEndSignOut || !_config.FaceShiftGate)
            return;
        if (IsAdministrator())
        {
            _logger.LogInformation("ShiftEndEnforcer: administrator account — end-of-shift sign-out off");
            return;
        }

        var wasInShift = false;
        DateTimeOffset? outsideSince = null;
        var outsideNoticeShown = false;
        string? employeeId = null;
        var started = DateTimeOffset.UtcNow;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Restrictions removed on the web for this Windows account: no end-of-shift sign-out.
                // Once they are back the normal rule applies again (with the fresh-shift grace below).
                if (client.Core.TrackingStop.Stopped)
                {
                    wasInShift = false;
                    outsideSince = null;
                    outsideNoticeShown = false;
                    started = DateTimeOffset.UtcNow;
                    await Task.Delay(Poll, ct);
                    continue;
                }

                var emp = await _store.GetEmployeeInfoAsync(ct);
                if (emp != null && !string.IsNullOrWhiteSpace(emp.EmployeeId))
                {
                    if (!string.Equals(employeeId, emp.EmployeeId, StringComparison.Ordinal))
                    {
                        employeeId = emp.EmployeeId; // new login in this session: start fresh
                        wasInShift = false;
                        outsideSince = null;
                        outsideNoticeShown = false;
                    }

                    var source = await ShiftSource.LoadAsync(emp.EmployeeId, _config, ct);
                    var schedule = source.Schedule;
                    var now = DateTimeOffset.UtcNow;
                    var decision = ShiftUnlockGate.Evaluate(now, schedule, _config.FaceShiftEarlyMinutes);
                    var hasSchedule = HasSchedule(schedule);

                    // Never sign anyone out on a stale copy: right after sign-in the tracker is
                    // downloading the current shift. Wait for that download (or 2 min if the
                    // server is unreachable, then trust the cached copy).
                    var fresh = source.FetchedAt is { } fetched && fetched >= started.AddSeconds(-5);
                    if (!wasInShift && !decision.Allowed && now - started < TimeSpan.FromMinutes(2)
                        && !fresh && !await ScheduleFreshSinceAsync(started, ct))
                        hasSchedule = false;

                    var action = Decide(decision, hasSchedule, ref wasInShift, ref outsideSince, now);

                    // Signed in outside the shift: tell the employee once, then the last seconds
                    // of the grace are the countdown card.
                    if (outsideSince is { } since && !wasInShift)
                    {
                        if (!outsideNoticeShown)
                        {
                            outsideNoticeShown = true;
                            client.Services.ShiftNotice.ShiftNotices.Show(
                                "You are outside your shift",
                                $"This PC signs out in {(int)OutsideShiftGrace.TotalSeconds} s. "
                                + ShiftUnlockGate.Describe(decision, now).Replace(" This PC unlocks then.", ""),
                                20);
                        }
                        if (action == Action.None
                            && now - since >= OutsideShiftGrace - TimeSpan.FromSeconds(CountdownSeconds))
                            action = Action.SignOutNow;
                    }
                    else
                    {
                        outsideNoticeShown = false;
                    }

                    if (action == Action.SignOutNow)
                    {
                        var shiftEnded = wasInShift;
                        if (shiftEnded)
                        {
                            // One check said "ended" — an admin may be editing extra time / shifts
                            // right now. Ask for a fresh copy before acting on it.
                            var confirmed = await ConfirmShiftEndedAsync(emp.EmployeeId, now, ct);
                            if (confirmed is { } open)
                            {
                                _logger.LogInformation(
                                    "ShiftEndEnforcer: fresh shift for {Emp} does not end it now (until {Until:O}) — no sign-out",
                                    employeeId, open.ClosesAt);
                                await Task.Delay(Poll, ct);
                                continue;
                            }
                        }

                        await ShiftNotice.ShiftNotices.CountdownAsync(
                            shiftEnded ? "Your shift has ended" : "You are outside your shift",
                            left => $"Signing out in {left} s…",
                            CountdownSeconds, ct);
                        ct.ThrowIfCancellationRequested();

                        // Last look: extra time may have arrived during the countdown.
                        var last = await ShiftSource.LoadAsync(emp.EmployeeId, _config, ct);
                        var lastNow = DateTimeOffset.UtcNow;
                        var lastDecision = ShiftUnlockGate.Evaluate(lastNow, last.Schedule, _config.FaceShiftEarlyMinutes);
                        if (lastDecision.Allowed && HasSchedule(last.Schedule))
                        {
                            wasInShift = true;
                            outsideSince = null;
                            outsideNoticeShown = false;
                            ShowNowEnds(shiftEnded ? "Extra time received" : "Your shift has started", lastDecision);
                            _logger.LogInformation(
                                "ShiftEndEnforcer: shift for {Emp} open again during the countdown — sign-out cancelled",
                                employeeId);
                            await Task.Delay(Poll, ct);
                            continue;
                        }

                        _logger.LogWarning(
                            "ShiftEndEnforcer: outside shift for {Emp} ({Reason}) — signing out of Windows",
                            employeeId, shiftEnded ? "shift ended" : "signed in outside shift");
                        SignOutOfWindows();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "ShiftEndEnforcer check failed");
            }

            try { await Task.Delay(Poll, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static void ShowNowEnds(string title, ShiftUnlockGate.Decision d)
    {
        var text = d.ClosesAt is { } closes
            ? $"Your shift now ends at {TimeZoneInfo.ConvertTime(closes, d.Zone):HH:mm}."
            : "You can keep working.";
        ShiftNotice.ShiftNotices.Show(title, text, 15);
    }

    /// <summary>
    /// The shift looked over at <paramref name="detectedAt"/>. Wake the service's shift refresh and
    /// the tracker's own pull, then wait up to <see cref="ConfirmTimeout"/> for a copy downloaded after
    /// that moment. Returns the open decision when the fresh copy says the shift goes on; null when it
    /// is really over (or no fresh copy came — offline: the cached copy is trusted).
    /// </summary>
    private async Task<ShiftUnlockGate.Decision?> ConfirmShiftEndedAsync(
        string employeeId, DateTimeOffset detectedAt, CancellationToken ct)
    {
        try
        {
            _ = await DlpPipeClient.SendAsync(new { op = "RequestPolicyPull" },
                connectTimeoutMs: 1_500, responseTimeoutMs: 3_000, ct: ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* service unreachable — the tracker pull below still runs */ }
        try { ScheduleCacheService.Current?.RequestImmediatePull(); }
        catch { /* ignore */ }

        // An admin editing extra time (delete, then re-add) briefly closes the shift: the first
        // fresh copy may still say "closed". So a fresh "open" ends the wait at once, but "closed"
        // is only believed at the deadline — the whole window is given to the edit to finish
        // (every save pushes policy_changed, so the re-added time arrives within seconds).
        ShiftNotice.ShiftNotices.Show("Your shift has ended",
            "Checking for extra time before signing out…", (int)ConfirmTimeout.TotalSeconds);
        var deadline = DateTimeOffset.UtcNow + ConfirmTimeout;
        var repulled = false;
        var sawFresh = false;
        ShiftUnlockGate.Decision? lastDecision = null;
        ShiftSource.Result? lastSource = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(ConfirmPoll, ct);
            var source = await ShiftSource.LoadAsync(employeeId, _config, ct);
            var fresh = source.FromService
                ? source.FetchedAt is { } at && at > detectedAt
                : await ScheduleFreshSinceAsync(detectedAt.AddSeconds(5), ct);

            var now = DateTimeOffset.UtcNow;
            var decision = ShiftUnlockGate.Evaluate(now, source.Schedule, _config.FaceShiftEarlyMinutes);
            if (decision.Allowed && HasSchedule(source.Schedule)) return decision; // open again
            if (!fresh) continue;
            sawFresh = true;
            lastDecision = decision;
            lastSource = source;

            // Half-way: ask once more, in case the first refresh ran before the admin's save.
            if (!repulled && deadline - DateTimeOffset.UtcNow < ConfirmTimeout / 2)
            {
                repulled = true;
                try
                {
                    _ = await DlpPipeClient.SendAsync(new { op = "RequestPolicyPull" },
                        connectTimeoutMs: 1_500, responseTimeoutMs: 3_000, ct: ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { /* ignore */ }
                try { ScheduleCacheService.Current?.RequestImmediatePull(); }
                catch { /* ignore */ }
            }
        }
        if (sawFresh && lastSource != null && !HasSchedule(lastSource.Schedule) && !lastSource.NoShift)
            return lastDecision; // no copy at all: never sign out on nothing
        if (sawFresh)
            _logger.LogInformation("ShiftEndEnforcer: fresh shift still says ended after {Sec} s for {Emp}",
                (int)ConfirmTimeout.TotalSeconds, employeeId);
        else
            _logger.LogInformation(
                "ShiftEndEnforcer: no fresh shift within {Sec} s for {Emp} — trusting the cached copy",
                (int)ConfirmTimeout.TotalSeconds, employeeId);
        return null;
    }

    /// <summary>True when ScheduleCacheService finished a server pull after <paramref name="since"/>.</summary>
    private async Task<bool> ScheduleFreshSinceAsync(DateTimeOffset since, CancellationToken ct)
    {
        var raw = await _store.GetStatusAsync("ta_last_schedule_pull_at", ct);
        return DateTimeOffset.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                   System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
               && at >= since.AddSeconds(-5);
    }

    /// <summary>
    /// Member of the local Administrators group — checked through the account database, not
    /// the token, because under UAC an admin's normal token marks Administrators deny-only
    /// (IsInRole would say false for <c>team</c>).
    /// </summary>
    internal static bool IsAdministrator()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var user = Environment.UserName;
            if (NetUserGetLocalGroups(null, user, 0, LG_INCLUDE_INDIRECT, out var buf,
                    MAX_PREFERRED_LENGTH, out var read, out _) != 0)
                return false;
            try
            {
                var adminName = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
                    .Translate(typeof(NTAccount)).Value.Split('\\').Last();
                for (var i = 0; i < read; i++)
                {
                    var namePtr = Marshal.ReadIntPtr(buf, i * IntPtr.Size);
                    if (string.Equals(Marshal.PtrToStringUni(namePtr), adminName, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            finally
            {
                NetApiBufferFree(buf);
            }
        }
        catch
        {
            return false;
        }
    }

    private const int LG_INCLUDE_INDIRECT = 1;
    private const int MAX_PREFERRED_LENGTH = -1;

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetLocalGroups(string? server, string user, int level, int flags,
        out IntPtr buffer, int prefMaxLen, out int entriesRead, out int totalEntries);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    private const uint EWX_LOGOFF = 0x00000000;
    private const uint EWX_FORCE = 0x00000004;
    private const uint SHTDN_REASON_FLAG_PLANNED = 0x80000000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool ExitWindowsEx(uint flags, uint reason);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    private void SignOutOfWindows()
    {
        // Lock first so nothing stays on screen while programs close; then force sign-out so an
        // unsaved document cannot hold the session open past the shift.
        try { LockWorkStation(); } catch { /* best-effort */ }
        if (!ExitWindowsEx(EWX_LOGOFF | EWX_FORCE, SHTDN_REASON_FLAG_PLANNED))
            _logger.LogWarning("ShiftEndEnforcer: ExitWindowsEx failed ({Err})", Marshal.GetLastWin32Error());
    }
}
