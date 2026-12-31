using System.Globalization;

namespace AlphaAITracker.Service;

/// <summary>
/// Pure logic: turn an employee's shift into Windows logon hours.
///
/// Windows stores logon hours as 21 bytes = 168 bits, one per hour of the week, in UTC,
/// starting Sunday 00:00 UTC (bit 0 = Sun 00:00–01:00 UTC, little-endian bit order within
/// each byte). We fill the next 168 hours from "now" against the real calendar, so holidays
/// and day-offs in the coming week are honoured. An hour is allowed when it overlaps the shift
/// window at all (hour granularity — the tracker's end-of-shift sign-out handles the minutes).
/// </summary>
internal static class LogonHoursPlan
{
    /// <summary>Extra time an admin gave for one work date ("Give extra time").</summary>
    public sealed record Extra(int BeforeMinutes, int AfterMinutes);

    public sealed record Shift(
        string Timezone,
        IReadOnlyDictionary<string, string> WeeklyPattern, // "mon" → "09:00-17:00"
        IReadOnlySet<string> HolidayDates,                  // "yyyy-MM-dd" in the shift timezone
        IReadOnlyDictionary<string, Extra>? Extensions = null, // "yyyy-MM-dd" → extra minutes
        // Server sent datedShifts=true: every shift per work date (several per day, replaced
        // dates removed). Replaces WeeklyPattern. Null = older server.
        IReadOnlyList<(string Date, string Start, string End)>? Dated = null);

    /// <summary>The employee has a schedule: main working days, or the server's dated list (an
    /// empty dated list = every shift this week is replaced / off → account stays closed).</summary>
    public static bool HasAny([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Shift? shift) =>
        shift != null && (shift.WeeklyPattern.Count > 0 || shift.Dated != null);

    public const int Bytes = 21;

    /// <summary>All 168 hours allowed (Windows default).</summary>
    public static byte[] AllHours()
    {
        var b = new byte[Bytes];
        Array.Fill(b, (byte)0xFF);
        return b;
    }

    public static byte[] Compute(DateTimeOffset nowUtc, Shift shift, int earlyMinutes = 0)
    {
        var zone = ResolveZone(shift.Timezone);
        var mask = new byte[Bytes];
        var hour0 = new DateTimeOffset(nowUtc.UtcDateTime.Date.AddHours(nowUtc.UtcDateTime.Hour), TimeSpan.Zero);
        var windows = Windows(hour0, shift, zone, earlyMinutes);

        for (var h = 0; h < 168; h++)
        {
            var slotStart = hour0.AddHours(h);
            var slotEnd = slotStart.AddHours(1);
            // The current hour is decided by "is the shift open right now", not "does the shift
            // touch this hour": otherwise a shift ending at 15:39 leaves 15:39–16:00 open in
            // Windows. The worker re-runs every minute, so the hour opens at the shift start
            // and closes at the shift end to within about a minute.
            var allowed = h == 0
                ? windows.Any(w => w.Start <= nowUtc && w.End > nowUtc)
                : windows.Any(w => w.Start < slotEnd && w.End > slotStart);
            if (!allowed) continue;
            var bit = (int)slotStart.UtcDateTime.DayOfWeek * 24 + slotStart.UtcDateTime.Hour;
            mask[bit / 8] |= (byte)(1 << (bit % 8));
        }
        return mask;
    }

    /// <summary>Is the shift open right now, and until when / from when.</summary>
    /// <param name="Open">Now is inside a (merged) shift window.</param>
    /// <param name="Until">End of the merged window containing now (null when closed).</param>
    /// <param name="NextStart">Start of the next window (null when open, or no window ahead).</param>
    /// <param name="Zone">The shift's timezone (for showing times to people).</param>
    public sealed record OpenState(bool Open, DateTimeOffset? Until, DateTimeOffset? NextStart, TimeZoneInfo Zone);

    /// <summary>
    /// Pure: same windows as <see cref="Compute"/> (dated or weekly, extra time and holidays
    /// applied) at minute precision. Touching / overlapping windows are merged, so back-to-back
    /// shifts (09–10 + 10–11) are one window that ends at 11:00.
    /// </summary>
    public static OpenState OpenNow(DateTimeOffset nowUtc, Shift shift, int earlyMinutes = 0)
    {
        var zone = ResolveZone(shift.Timezone);
        var merged = Merge(Windows(nowUtc, shift, zone, earlyMinutes));
        foreach (var (s, e) in merged)
        {
            if (s <= nowUtc && e > nowUtc) return new OpenState(true, e, null, zone);
        }
        DateTimeOffset? next = null;
        foreach (var (s, _) in merged)
        {
            if (s > nowUtc && (next == null || s < next)) next = s;
        }
        return new OpenState(false, null, next, zone);
    }

    /// <summary>Every window (not merged) that has not ended yet, earliest first — for showing people.</summary>
    internal static List<(DateTimeOffset Start, DateTimeOffset End)> Upcoming(DateTimeOffset nowUtc, Shift shift, out TimeZoneInfo zone)
    {
        zone = ResolveZone(shift.Timezone);
        return Windows(nowUtc, shift, zone, 0).Where(w => w.End > nowUtc && w.End > w.Start).OrderBy(w => w.Start).ToList();
    }

    /// <summary>Sorted, with touching / overlapping windows joined.</summary>
    internal static List<(DateTimeOffset Start, DateTimeOffset End)> Merge(
        IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> windows)
    {
        var result = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        foreach (var w in windows.Where(w => w.End > w.Start).OrderBy(w => w.Start))
        {
            if (result.Count > 0 && w.Start <= result[^1].End)
            {
                var last = result[^1];
                if (w.End > last.End) result[^1] = (last.Start, w.End);
            }
            else
            {
                result.Add(w);
            }
        }
        return result;
    }

    /// <summary>Every shift window that can touch the next 168 h after <paramref name="fromUtc"/>
    /// (one day of slack each side), the early minutes already subtracted.</summary>
    private static List<(DateTimeOffset Start, DateTimeOffset End)> Windows(
        DateTimeOffset fromUtc, Shift shift, TimeZoneInfo zone, int earlyMinutes)
    {
        var early = TimeSpan.FromMinutes(Math.Clamp(earlyMinutes, 0, 240));
        var windows = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        if (shift.Dated != null)
        {
            foreach (var (s, e) in DatedWindows(shift, zone))
                windows.Add((s - early, e));
        }
        else
        {
            var firstLocal = TimeZoneInfo.ConvertTime(fromUtc, zone).Date.AddDays(-1);
            for (var d = 0; d <= 9; d++)
            {
                if (TryWindow(firstLocal.AddDays(d), shift, zone, out var s, out var e))
                    windows.Add((s - early, e));
            }
        }
        return windows;
    }

    /// <summary>Is <paramref name="utc"/> inside an allowed hour of <paramref name="mask"/>?</summary>
    public static bool IsAllowed(byte[] mask, DateTimeOffset utc)
    {
        var bit = (int)utc.UtcDateTime.DayOfWeek * 24 + utc.UtcDateTime.Hour;
        return (mask[bit / 8] & (1 << (bit % 8))) != 0;
    }

    /// <summary>Dated shifts as UTC windows; the date's extra time widens its first start and
    /// last end (same rule as the tracker's ShiftUnlockGate).</summary>
    private static List<(DateTimeOffset Start, DateTimeOffset End)> DatedWindows(Shift shift, TimeZoneInfo zone)
    {
        var raw = new List<(string Date, DateTime S, DateTime E)>();
        foreach (var (date, st, en) in shift.Dated ?? [])
        {
            // No holiday filter here: the server already leaves holiday work dates out, and Date is the
            // local date of the window START (extra time before the start may move it to the day before).
            if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                || !TimeSpan.TryParse(st, CultureInfo.InvariantCulture, out var s)
                || !TimeSpan.TryParse(en, CultureInfo.InvariantCulture, out var e))
                continue;
            var start = day + s;
            var end = day + e;
            if (end <= start) end = end.AddDays(1);
            raw.Add((date, start, end));
        }
        if (shift.Extensions != null)
        {
            foreach (var date in raw.Select(r => r.Date).Distinct().ToList())
            {
                if (!shift.Extensions.TryGetValue(date, out var extra)) continue;
                int first = -1, last = -1;
                for (var i = 0; i < raw.Count; i++)
                {
                    if (raw[i].Date != date) continue;
                    if (first < 0 || raw[i].S < raw[first].S) first = i;
                    if (last < 0 || raw[i].E > raw[last].E) last = i;
                }
                raw[first] = (raw[first].Date, raw[first].S.AddMinutes(-Math.Max(0, extra.BeforeMinutes)), raw[first].E);
                raw[last] = (raw[last].Date, raw[last].S, raw[last].E.AddMinutes(Math.Max(0, extra.AfterMinutes)));
            }
        }
        return raw.Select(r => (new DateTimeOffset(r.S, zone.GetUtcOffset(r.S)), new DateTimeOffset(r.E, zone.GetUtcOffset(r.E)))).ToList();
    }

    private static bool TryWindow(DateTime localDate, Shift shift, TimeZoneInfo zone,
        out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        if (shift.HolidayDates.Contains(localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
            return false;
        var key = localDate.DayOfWeek.ToString()[..3].ToLowerInvariant();
        if (!shift.WeeklyPattern.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            return false;
        var parts = value.Split('-', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2
            || !TimeSpan.TryParse(parts[0], CultureInfo.InvariantCulture, out var s)
            || !TimeSpan.TryParse(parts[1], CultureInfo.InvariantCulture, out var e))
            return false;
        var startLocal = localDate + s;
        var endLocal = localDate + e;
        if (endLocal <= startLocal) endLocal = endLocal.AddDays(1); // overnight shift
        // Admin-granted extra time for this work date: account opens earlier / closes later.
        if (shift.Extensions != null
            && shift.Extensions.TryGetValue(localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), out var extra))
        {
            startLocal = startLocal.AddMinutes(-Math.Max(0, extra.BeforeMinutes));
            endLocal = endLocal.AddMinutes(Math.Max(0, extra.AfterMinutes));
        }
        start = new DateTimeOffset(startLocal, zone.GetUtcOffset(startLocal));
        end = new DateTimeOffset(endLocal, zone.GetUtcOffset(endLocal));
        return true;
    }

    private static TimeZoneInfo ResolveZone(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id.Trim()); }
            catch { /* unknown → local */ }
        }
        return TimeZoneInfo.Local;
    }
}
