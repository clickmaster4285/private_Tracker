using System.Globalization;
using client.Configuration;
using client.Core;
using client.Core.Abstractions;
using client.Services.ShiftNotice;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace client.Services;

/// <summary>
/// Shift PCs (Windows, tracker only): small cards on the employee's desktop about their shift —
/// "Your shift ends in 15 / 5 / 1 minute(s)", "+10 minutes extra time given — your shift now ends
/// at 10:20", "Shift NIGHT (11:00–11:30) assigned to you today", "Your shift was changed". The
/// sign-out countdown itself is shown by <see cref="ShiftEndEnforcer"/>.
///
/// Same guards as <see cref="ShiftEndEnforcer"/>: off with <c>ALPHA_SHIFT_END_SIGNOUT=false</c> /
/// <c>ALPHA_FACE_SHIFT_GATE=false</c>, never on an Administrator account, idle while restrictions
/// are removed for this account (<see cref="TrackingStop"/>).
/// </summary>
public sealed class ShiftNoticeService : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(5);
    /// <summary>"Ends soon" cards, minutes before the end (largest first is irrelevant; sorted below).</summary>
    internal static readonly int[] EndingThresholds = [15, 5, 1];

    private readonly ILogStore _store;
    private readonly AppConfig _config;
    private readonly ILogger<ShiftNoticeService> _logger;

    public ShiftNoticeService(ILogStore store, AppConfig config, ILogger<ShiftNoticeService> logger)
    {
        _store = store;
        _config = config;
        _logger = logger;
    }

    /// <summary>One window the employee sees for today / tomorrow.</summary>
    internal sealed record WindowInfo(string Key, string Name, string Start, string End, string DayLabel);

    /// <summary>What the cards compare between ticks.</summary>
    internal sealed record Snapshot(
        string TodayDate,
        IReadOnlyDictionary<string, WindowInfo> Windows,
        int ExtraToday,
        DateTimeOffset? OpenUntil)
    {
        public string Signature =>
            TodayDate + "|" + ExtraToday + "|" + OpenUntil?.ToUnixTimeSeconds() + "|"
            + string.Join(",", Windows.Keys.OrderBy(k => k, StringComparer.Ordinal));
    }

    /// <summary>Pure: today's / tomorrow's windows, today's extra time and the open window end.</summary>
    internal static Snapshot Take(ShiftUnlockGate.Schedule schedule, ShiftUnlockGate.Decision decision, DateTimeOffset nowUtc)
    {
        var today = TimeZoneInfo.ConvertTime(nowUtc, decision.Zone).Date;
        var todayKey = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var tomorrowKey = today.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var windows = new Dictionary<string, WindowInfo>(StringComparer.Ordinal);
        var extra = 0;
        if (schedule.Dated != null)
        {
            foreach (var w in schedule.Dated)
            {
                // No holiday filter here: the server already leaves holiday work dates out, and Date is the
                // local date of the window START (extra time before the start may move it to the day before).
                string? label = w.Date == todayKey ? "today" : w.Date == tomorrowKey ? "tomorrow" : null;
                if (label == null) continue;
                var key = $"{w.Date}|{w.ShiftId}|{w.Name}";
                windows.TryAdd(key, new WindowInfo(key, w.Name, w.Start, w.End, label));
                if (label == "today") extra += Math.Max(0, w.ExtraBeforeMinutes) + Math.Max(0, w.ExtraAfterMinutes);
            }
        }
        // Older server: extra time arrives separately in "extensions" (never sent with dated shifts).
        if (schedule.Extensions != null && schedule.Extensions.TryGetValue(todayKey, out var ext))
            extra += Math.Max(0, ext.BeforeMinutes) + Math.Max(0, ext.AfterMinutes);
        return new Snapshot(todayKey, windows, extra, decision.Allowed ? decision.ClosesAt : null);
    }

    /// <summary>
    /// Pure: the smallest threshold (minutes) the remaining time is inside, or null. Signing in with
    /// 3 minutes left yields 5 (one card), never 15 and 5 and then 1 at once.
    /// </summary>
    internal static int? EndingThreshold(TimeSpan remaining)
    {
        int? best = null;
        foreach (var t in EndingThresholds)
            if (remaining > TimeSpan.Zero && remaining <= TimeSpan.FromMinutes(t) && (best == null || t < best))
                best = t;
        return best;
    }

    /// <summary>Pure: cards for a confirmed change from <paramref name="before"/> to <paramref name="after"/>.</summary>
    internal static List<(string Title, string Message)> Changes(
        Snapshot before, Snapshot after, ShiftUnlockGate.Decision decision, DateTimeOffset nowUtc)
    {
        var cards = new List<(string, string)>();
        if (before.TodayDate != after.TodayDate) return cards; // midnight: tomorrow became today — nothing new
        var added = after.Windows.Keys.Where(k => !before.Windows.ContainsKey(k)).ToList();
        foreach (var k in added)
        {
            var w = after.Windows[k];
            var name = string.IsNullOrWhiteSpace(w.Name) ? "A new shift" : $"Shift {w.Name}";
            cards.Add(("New shift assigned", $"{name} ({w.Start}–{w.End}) assigned to you {w.DayLabel}."));
        }
        var endText = decision.ClosesAt is { } closes
            ? $" — your shift now ends at {TimeZoneInfo.ConvertTime(closes, decision.Zone):HH:mm}"
            : "";
        var gained = after.ExtraToday - before.ExtraToday;
        if (gained > 0)
            cards.Add(("Extra time given", $"+{gained} minute{(gained == 1 ? "" : "s")} extra time given{endText}."));
        else if (added.Count == 0
                 && before.OpenUntil is { } was && after.OpenUntil is { } now
                 && was > nowUtc && now < was - TimeSpan.FromMinutes(1))
            cards.Add(("Your shift was changed",
                $"It now ends at {TimeZoneInfo.ConvertTime(now, decision.Zone):HH:mm}."));
        return cards;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !_config.ShiftEndSignOut || !_config.FaceShiftGate)
            return;
        if (ShiftEndEnforcer.IsAdministrator())
            return;

        string? employeeId = null;
        Snapshot? baseline = null;
        Snapshot? pending = null;
        var fired = new HashSet<(long ClosesAt, int Threshold)>();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (TrackingStop.Stopped)
                {
                    baseline = pending = null; // fresh baseline when restrictions come back
                }
                else
                {
                    var emp = await _store.GetEmployeeInfoAsync(ct);
                    if (emp != null && !string.IsNullOrWhiteSpace(emp.EmployeeId))
                    {
                        if (!string.Equals(employeeId, emp.EmployeeId, StringComparison.Ordinal))
                        {
                            employeeId = emp.EmployeeId;
                            baseline = pending = null;
                            fired.Clear();
                        }
                        var source = await ShiftSource.LoadAsync(emp.EmployeeId, _config, ct);
                        if (ShiftEndEnforcer.HasSchedule(source.Schedule))
                            Tick(source.Schedule!, ref baseline, ref pending, fired);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "ShiftNoticeService check failed");
            }

            try { await Task.Delay(Poll, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void Tick(ShiftUnlockGate.Schedule schedule, ref Snapshot? baseline, ref Snapshot? pending,
        HashSet<(long, int)> fired)
    {
        var now = DateTimeOffset.UtcNow;
        var decision = ShiftUnlockGate.Evaluate(now, schedule, _config.FaceShiftEarlyMinutes);

        // 1) Ending soon.
        if (decision.Allowed && decision.ClosesAt is { } closes
            && EndingThreshold(closes - now) is { } threshold
            && !fired.Contains((closes.ToUnixTimeSeconds(), threshold)))
        {
            foreach (var t in EndingThresholds)
                if (t >= threshold) fired.Add((closes.ToUnixTimeSeconds(), t));
            var minutes = Math.Max(1, (int)Math.Ceiling((closes - now).TotalMinutes));
            var at = TimeZoneInfo.ConvertTime(closes, decision.Zone);
            ShiftNotices.Show("Shift ending soon",
                $"Your shift ends in {minutes} minute{(minutes == 1 ? "" : "s")} (at {at:HH:mm}).",
                minutes <= 1 ? 20 : 15);
            _logger.LogInformation("ShiftNoticeService: shift ends in {Min} min ({At:HH:mm})", minutes, at);
        }

        // 2) Changes — only once the new state was seen on two checks in a row, so an admin
        //    deleting and re-adding extra time does not flash two cards.
        var snap = Take(schedule, decision, now);
        if (baseline == null)
        {
            baseline = pending = snap; // first copy after start / sign-in: no cards
            return;
        }
        if (snap.Signature == baseline.Signature)
        {
            pending = snap;
            return;
        }
        if (pending == null || snap.Signature != pending.Signature)
        {
            pending = snap;
            return;
        }
        foreach (var (title, message) in Changes(baseline, snap, decision, now))
        {
            ShiftNotices.Show(title, message, 15);
            _logger.LogInformation("ShiftNoticeService: {Title} — {Message}", title, message);
        }
        baseline = snap;
    }
}
