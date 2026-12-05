using System.Text.Json;
using client.Core;
using client.Services;
using Xunit;

namespace client.Tests;

public class ShiftNoticeTests
{
    private static readonly HashSet<string> NoHolidays = new(StringComparer.Ordinal);

    private static ShiftUnlockGate.Schedule Dated(params ShiftUnlockGate.DatedWindow[] w) =>
        new("UTC", new Dictionary<string, string>(), NoHolidays, null, w);

    private static ShiftUnlockGate.DatedWindow W(string date, string start, string end,
        string name = "", int shiftId = 0, int before = 0, int after = 0) =>
        new(date, start, end, name, shiftId, before, after);

    [Fact]
    public void ParseDated_ReadsNameShiftIdAndExtraMinutes()
    {
        using var doc = JsonDocument.Parse(
            """[{"date":"2026-12-05","start":"09:00","end":"10:20","shiftId":7,"name":"A","kind":"own","extraBeforeMinutes":0,"extraAfterMinutes":20}]""");
        var w = Assert.Single(ShiftUnlockGate.ParseDated(doc.RootElement));
        Assert.Equal("A", w.Name);
        Assert.Equal(7, w.ShiftId);
        Assert.Equal(20, w.ExtraAfterMinutes);
        Assert.Equal("10:20", w.End);
    }

    [Fact]
    public void ParseDated_OldServerWithoutNewFields_StillWorks()
    {
        using var doc = JsonDocument.Parse("""[{"date":"2026-12-05","start":"09:00","end":"10:00"}]""");
        var w = Assert.Single(ShiftUnlockGate.ParseDated(doc.RootElement));
        Assert.Equal("", w.Name);
        Assert.Equal(0, w.ExtraAfterMinutes);
    }

    [Theory]
    [InlineData(20, null)]
    [InlineData(15, 15)]
    [InlineData(12, 15)]
    [InlineData(5, 5)]
    [InlineData(3, 5)]
    [InlineData(1, 1)]
    public void EndingThreshold_PicksSmallestContainingThreshold(int minutesLeft, int? expected) =>
        Assert.Equal(expected, ShiftNoticeService.EndingThreshold(TimeSpan.FromMinutes(minutesLeft)));

    [Fact]
    public void ExtraTimeAdded_ShowsCumulativeGainAndNewEnd()
    {
        var now = new DateTimeOffset(2026, 12, 5, 9, 30, 0, TimeSpan.Zero);
        var before = Dated(W("2026-12-05", "09:00", "10:10", "A", 1, 0, 10));
        var after = Dated(W("2026-12-05", "09:00", "10:20", "A", 1, 0, 20));
        var d1 = ShiftUnlockGate.Evaluate(now, before);
        var d2 = ShiftUnlockGate.Evaluate(now, after);
        var cards = ShiftNoticeService.Changes(
            ShiftNoticeService.Take(before, d1, now), ShiftNoticeService.Take(after, d2, now), d2, now);
        var card = Assert.Single(cards);
        Assert.Contains("+10 minutes", card.Message);
        Assert.Contains("10:20", card.Message);
    }

    [Fact]
    public void NewShiftAssigned_ShowsAssignedCard()
    {
        var now = new DateTimeOffset(2026, 12, 5, 9, 30, 0, TimeSpan.Zero);
        var before = Dated(W("2026-12-05", "09:00", "10:00", "A", 1));
        var after = Dated(W("2026-12-05", "09:00", "10:00", "A", 1), W("2026-12-05", "10:00", "11:00", "B", 2));
        var d1 = ShiftUnlockGate.Evaluate(now, before);
        var d2 = ShiftUnlockGate.Evaluate(now, after);
        var cards = ShiftNoticeService.Changes(
            ShiftNoticeService.Take(before, d1, now), ShiftNoticeService.Take(after, d2, now), d2, now);
        var card = Assert.Single(cards);
        Assert.Contains("Shift B (10:00–11:00)", card.Message);
        Assert.Contains("today", card.Message);
    }

    [Fact]
    public void ShiftShortened_ShowsChangedCard()
    {
        var now = new DateTimeOffset(2026, 12, 5, 9, 30, 0, TimeSpan.Zero);
        var before = Dated(W("2026-12-05", "09:00", "11:00", "A", 1));
        var after = Dated(W("2026-12-05", "09:00", "10:00", "A", 1));
        var d1 = ShiftUnlockGate.Evaluate(now, before);
        var d2 = ShiftUnlockGate.Evaluate(now, after);
        var card = Assert.Single(ShiftNoticeService.Changes(
            ShiftNoticeService.Take(before, d1, now), ShiftNoticeService.Take(after, d2, now), d2, now));
        Assert.Contains("10:00", card.Message);
    }

    [Fact]
    public void Midnight_NoBogusAssignedCards()
    {
        var day1 = new DateTimeOffset(2026, 12, 5, 23, 59, 0, TimeSpan.Zero);
        var day2 = day1.AddMinutes(2);
        var s = Dated(W("2026-12-06", "09:00", "10:00", "A", 1), W("2026-12-07", "09:00", "10:00", "A", 1));
        var d1 = ShiftUnlockGate.Evaluate(day1, s);
        var d2 = ShiftUnlockGate.Evaluate(day2, s);
        Assert.Empty(ShiftNoticeService.Changes(
            ShiftNoticeService.Take(s, d1, day1), ShiftNoticeService.Take(s, d2, day2), d2, day2));
    }

    [Fact]
    public void HasSchedule_DatedOnlyCounts()
    {
        Assert.True(ShiftEndEnforcer.HasSchedule(Dated(W("2026-12-05", "09:00", "10:00"))));
        Assert.False(ShiftEndEnforcer.HasSchedule(Dated()));
        Assert.False(ShiftEndEnforcer.HasSchedule(null));
    }
}
