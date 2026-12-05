using System.Globalization;

namespace AlphaAITracker.Service;

/// <summary>
/// "Is this employee's shift open right now?" and "is this PC reserved by someone else's shift?"
/// — both read the service's own shift store (<see cref="ShiftStore"/>, filled by
/// <see cref="LogonHoursWorker"/>), never the network, so they answer at once and offline.
///
/// Reservation rule (owner, 2026-12-05): an employee who is SIGNED IN and still inside their
/// (extended) shift keeps the PC; another employee whose shift has already started cannot take
/// it over until the first one signs out or their time ends. Administrators and the Face Gate
/// account never reserve the PC.
/// </summary>
internal static class ShiftReservation
{
    internal enum Kind { Unknown, NoShift, Open, Closed }

    /// <param name="Kind">Unknown = no stored copy yet (callers keep their old behaviour).</param>
    /// <param name="Until">Open: end of the merged window containing now.</param>
    /// <param name="NextStart">Closed: next window start (null = none in the coming days).</param>
    /// <param name="Zone">Shift timezone for showing times.</param>
    internal sealed record State(Kind Kind, DateTimeOffset? Until, DateTimeOffset? NextStart, TimeZoneInfo Zone);

    internal sealed record Reservation(string EmployeeId, string WindowsUser, DateTimeOffset Until, TimeZoneInfo Zone, int SessionId);

    /// <summary>Same early minutes as <see cref="LogonHoursWorker"/> (Windows logon hours).</summary>
    private const int EarlyMinutes = 0;

    /// <summary>A stored copy older than this is not used to refuse or reserve anything.</summary>
    internal static readonly TimeSpan MaxStoredAge = TimeSpan.FromMinutes(30);

    internal static State ShiftState(string employeeId) => ShiftState(employeeId, DateTimeOffset.UtcNow);

    internal static State ShiftState(string employeeId, DateTimeOffset nowUtc)
    {
        var stored = ShiftStore.Load(employeeId);
        if (stored == null) return new State(Kind.Unknown, null, null, TimeZoneInfo.Local);
        // The store is refreshed every minute only while logon hours are applied (switch on, not
        // paused, restrictions in place). An old copy may miss a shift or extra time given since
        // (or have no dated windows left at all) — treat it as unknown: allow, as before.
        if (nowUtc - stored.FetchedAt > MaxStoredAge) return new State(Kind.Unknown, null, null, TimeZoneInfo.Local);
        if (stored.NoShift) return new State(Kind.NoShift, null, null, TimeZoneInfo.Local);
        var shift = LogonHoursWorker.ParseShift(stored.ScheduleJson ?? "");
        if (shift == null) return new State(Kind.Unknown, null, null, TimeZoneInfo.Local);
        if (!LogonHoursPlan.HasAny(shift))
            return new State(Kind.NoShift, null, null, TimeZoneInfo.Local);
        var open = LogonHoursPlan.OpenNow(nowUtc, shift, EarlyMinutes);
        return open.Open
            ? new State(Kind.Open, open.Until, null, open.Zone)
            : new State(Kind.Closed, null, open.NextStart, open.Zone);
    }

    /// <summary>
    /// Another employee assigned to this PC who is signed in right now and still inside their
    /// shift → that reservation; otherwise null.
    /// </summary>
    internal static Reservation? ReservedBy(string? exceptEmployeeId) => ReservedBy(exceptEmployeeId, null);

    /// <param name="ignoreSessionIds">Sessions already being signed out (they reserve nothing).</param>
    internal static Reservation? ReservedBy(string? exceptEmployeeId, IReadOnlySet<int>? ignoreSessionIds)
    {
        if (!OperatingSystem.IsWindows()) return null;
        List<SessionGuardEnforcer.SessionInfo> sessions;
        try { sessions = SessionGuardEnforcer.SignedInSessions(); }
        catch { return null; }

        var now = DateTimeOffset.UtcNow;
        foreach (var s in sessions)
        {
            if (ignoreSessionIds != null && ignoreSessionIds.Contains(s.Id)) continue;
            if (FaceGate.IsGate(s.User)) continue;
            var employeeId = FaceGate.EmployeeForUser(s.User);
            if (employeeId == null) continue;
            if (exceptEmployeeId != null && string.Equals(employeeId, exceptEmployeeId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (LocalAdmins.IsAdminUser(s.Domain, s.User)) continue;
            var state = ShiftState(employeeId, now);
            if (state.Kind == Kind.Open && state.Until is { } until)
                return new Reservation(employeeId, s.User, until, state.Zone, s.Id);
        }
        return null;
    }

    /// <summary>"HH:mm" in the shift's timezone.</summary>
    internal static string Clock(DateTimeOffset utc, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(utc, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"today" / "tomorrow" / weekday name of <paramref name="utc"/> seen from now, in the zone.</summary>
    internal static string DayWord(DateTimeOffset utc, DateTimeOffset nowUtc, TimeZoneInfo zone)
    {
        var day = TimeZoneInfo.ConvertTime(utc, zone).Date;
        var today = TimeZoneInfo.ConvertTime(nowUtc, zone).Date;
        if (day == today) return "today";
        if (day == today.AddDays(1)) return "tomorrow";
        return "on " + day.ToString("dddd", CultureInfo.InvariantCulture);
    }

    /// <summary>Text for an employee whose own shift does not allow them in right now.</summary>
    internal static string ClosedMessage(State state, DateTimeOffset nowUtc) => state.Kind switch
    {
        Kind.NoShift => "No shift is assigned to you. Go to HR and update your shift.",
        Kind.Closed when state.NextStart is { } next =>
            $"Your shift starts {DayWord(next, nowUtc, state.Zone)} at {Clock(next, state.Zone)}.",
        Kind.Closed => "Your shift has ended.",
        _ => "",
    };
}
