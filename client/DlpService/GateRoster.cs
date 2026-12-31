using System.Globalization;
using System.Text.Json;

namespace AlphaAITracker.Service;

/// <summary>
/// "On shift now" list on the Face Gate screen: the employees assigned to this PC whose shift is open
/// at this moment, or, when nobody is on shift, who comes next. Read from the service's own shift store,
/// so it works offline too. Display only: who may sign in is decided by <see cref="FaceGate"/>.
/// </summary>
internal static class GateRoster
{
    internal sealed record Row(string EmployeeId, string Shift, bool OnNow, DateTimeOffset Start, DateTimeOffset End,
        string Time, string Day);

    private static readonly object Gate = new();
    private static DateTimeOffset _at;
    private static List<Row> _cached = [];

    internal static object Snapshot()
    {
        lock (Gate)
        {
            var now = DateTimeOffset.UtcNow;
            if (now - _at > TimeSpan.FromSeconds(10))
            {
                _cached = Build(FaceGate.AssignedEmployeeIds()
                    .Select(id => (id, ShiftStore.Load(id)))
                    .Where(x => x.Item2 is { NoShift: false, ScheduleJson.Length: > 0 })
                    .Select(x => (x.id, x.Item2!.ScheduleJson!)), now);
                _at = now;
            }
            return new { ok = true, employees = _cached };
        }
    }

    /// <summary>Pure: everybody on shift at <paramref name="now"/>; nobody → the next shift(s) to start.</summary>
    internal static List<Row> Build(IEnumerable<(string EmployeeId, string ScheduleJson)> schedules, DateTimeOffset now)
    {
        var on = new List<Row>();
        var next = new List<Row>();
        foreach (var (id, json) in schedules)
        {
            var shift = LogonHoursWorker.ParseShift(json);
            if (!LogonHoursPlan.HasAny(shift)) continue;
            var windows = LogonHoursPlan.Upcoming(now, shift, out var zone);
            if (windows.Count == 0) continue;
            var (s, e) = windows[0];
            var row = new Row(id, ShiftName(json, s, zone), s <= now, s, e,
                $"{ShiftReservation.Clock(s, zone)} to {ShiftReservation.Clock(e, zone)}", ShiftReservation.DayWord(s, now, zone));
            (row.OnNow ? on : next).Add(row);
        }
        if (on.Count > 0) return on.OrderBy(r => r.End).ThenBy(r => r.EmployeeId, StringComparer.Ordinal).ToList();
        if (next.Count == 0) return next;
        var first = next.Min(r => r.Start);
        return next.Where(r => r.Start == first).OrderBy(r => r.EmployeeId, StringComparer.Ordinal).ToList();
    }

    /// <summary>Name of the dated shift that starts at this moment ("" when the server sent no names).</summary>
    private static string ShiftName(string json, DateTimeOffset start, TimeZoneInfo zone)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("shifts", out var list) || list.ValueKind != JsonValueKind.Array) return "";
            var local = TimeZoneInfo.ConvertTime(start, zone);
            foreach (var x in list.EnumerateArray())
            {
                string Str(string n) => x.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                if (Str("date").StartsWith(local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal)
                    && TimeSpan.TryParse(Str("start"), CultureInfo.InvariantCulture, out var t)
                    && t.Hours == local.Hour && t.Minutes == local.Minute)
                    return Str("name").Trim();
            }
        }
        catch (JsonException) { /* no name */ }
        return "";
    }
}
