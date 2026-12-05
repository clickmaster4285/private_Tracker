using System.Security.AccessControl;
using System.Security.Principal;
using AlphaAITracker.Service;
using Xunit;
using SvcStop = AlphaAITracker.Service.TrackingStop;
using TrackerStop = client.Core.TrackingStop;

namespace client.Tests;

/// <summary>
/// Web "Remove restrictions" for one employee on one PC: who is matched, when it ends by itself (also
/// offline), what the PC reports, and that a file the service did not write never unrestricts anybody.
/// </summary>
public class TrackingStopTests
{
    private const string Pc = "THISPC";
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private static SvcStop.StoppedAccount Entry(string emp, string user, string sid = "", DateTimeOffset? until = null) =>
        new(emp, user, sid, Now.AddMinutes(-5), "Admin", until);

    // ── Matching the console user / pipe caller to an entry ────────────────────────────────────

    [Fact]
    public void Sid_Matches()
    {
        var list = new[] { Entry("EMP-1", "ali", "S-1-5-21-1-2-3-1001") };
        Assert.Equal("EMP-1", SvcStop.Match(list, "S-1-5-21-1-2-3-1001", "THISPC\\ali", Pc)?.EmployeeId);
    }

    [Fact]
    public void EntryWithSid_OtherSidSameName_DoesNotMatch()
    {
        // A different account that happens to have the same name is another person.
        var list = new[] { Entry("EMP-1", "ali", "S-1-5-21-1-2-3-1001") };
        Assert.Null(SvcStop.Match(list, "S-1-5-21-1-2-3-1002", "THISPC\\ali", Pc));
    }

    [Fact]
    public void EntryWithSid_CallerWithoutSid_DoesNotMatchByName()
    {
        var list = new[] { Entry("EMP-1", "ali", "S-1-5-21-1-2-3-1001") };
        Assert.Null(SvcStop.Match(list, "", "THISPC\\ali", Pc));
    }

    [Theory]
    [InlineData("ali")]
    [InlineData("THISPC\\ali")]
    [InlineData(".\\ali")]
    [InlineData("thispc\\ALI")]
    public void EntryWithoutSid_LocalNameFallback(string caller)
    {
        var list = new[] { Entry("EMP-1", "ali") };
        Assert.Equal("EMP-1", SvcStop.Match(list, "S-1-5-21-9-9-9-1001", caller, Pc)?.EmployeeId);
    }

    [Fact]
    public void EntryWithoutSid_DomainAccount_DoesNotMatch()
    {
        var list = new[] { Entry("EMP-1", "ali") };
        Assert.Null(SvcStop.Match(list, "S-1-5-21-9-9-9-1001", "CORP\\ali", Pc));
    }

    [Fact]
    public void Nobody_DoesNotMatch()
    {
        var list = new[] { Entry("EMP-1", "ali") };
        Assert.Null(SvcStop.Match(list, "", "", Pc));
        Assert.Null(SvcStop.Match(list, null, null, Pc));
        Assert.Null(SvcStop.Match(Array.Empty<SvcStop.StoppedAccount>(), "S-1-5-21-1", "ali", Pc));
    }

    [Theory]
    [InlineData("ali", "ali")]
    [InlineData(".\\ali", "ali")]
    [InlineData("THISPC\\ali", "ali")]
    [InlineData("CORP\\ali", "")]
    [InlineData("", "")]
    public void LocalName(string user, string expected) => Assert.Equal(expected, SvcStop.LocalName(user, Pc));

    // ── Local expiry (works offline) ────────────────────────────────────────────────────────────

    [Fact]
    public void NoEndTime_IsInForce() => Assert.True(SvcStop.IsInForce(Entry("EMP-1", "ali"), Now));

    [Fact]
    public void FutureEnd_IsInForce() => Assert.True(SvcStop.IsInForce(Entry("EMP-1", "ali", until: Now.AddMinutes(1)), Now));

    [Fact]
    public void PastOrNowEnd_IsNotInForce()
    {
        Assert.False(SvcStop.IsInForce(Entry("EMP-1", "ali", until: Now.AddSeconds(-1)), Now));
        Assert.False(SvcStop.IsInForce(Entry("EMP-1", "ali", until: Now), Now));
    }

    [Fact]
    public void ExpiredEntry_NoLongerMatches()
    {
        var list = new[] { Entry("EMP-1", "ali", "S-1-5-21-1-2-3-1001", until: Now.AddMinutes(-1)) };
        Assert.Null(SvcStop.Match(SvcStop.InForce(list, Now), "S-1-5-21-1-2-3-1001", "ali", Pc));
    }

    // ── pcStatus.trackingStopped ───────────────────────────────────────────────────────────────

    [Fact]
    public void PcStatusList_InForceOnly_SortedDistinct()
    {
        var list = new[]
        {
            Entry("EMP-3", "carl"),
            Entry("EMP-1", "ali", until: Now.AddHours(1)),
            Entry("EMP-2", "bea", until: Now.AddMinutes(-1)), // time ended
            Entry("emp-1", "ali2"),
            Entry("", "nobody"),
        };
        Assert.Equal(new[] { "EMP-1", "EMP-3" }, SvcStop.InForceEmployeeIds(list, Now));
    }

    // ── ConsolePause precedence ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true, true, "admin_console")]
    [InlineData(true, false, "admin_console")]
    [InlineData(false, true, "tracking_stopped")]
    [InlineData(false, false, null)]
    public void ConsolePause_AdminWins(bool admin, bool stopped, string? expected) =>
        Assert.Equal(expected, ConsolePause.ReasonOf(admin, stopped));

    [Theory]
    [InlineData("tracking_stopped", true)]
    [InlineData("admin_console", true)]
    [InlineData("disabled_local", true)]
    [InlineData("lockdown_off", true)]
    [InlineData("failed", false)]
    [InlineData(null, false)]
    public void ConsolePause_IntentionalOff(string? state, bool expected) =>
        Assert.Equal(expected, ConsolePause.IsIntentionalOff(state));

    [Fact]
    public void ProductionFailClosed_AllowsTrackingStopped()
    {
        Assert.True(ProductionFailClosed.AllowFailOpen("tracking_stopped", out var detail));
        Assert.True(detail == "tracking_stopped" || detail.StartsWith("lab_profile:", StringComparison.Ordinal), detail);
    }

    // ── tracking_stop.json ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void File_RoundTrip()
    {
        var list = new[]
        {
            Entry("EMP-2", "bea", "S-1-5-21-1-2-3-1002", until: Now.AddHours(2)),
            Entry("EMP-1", "ali", "S-1-5-21-1-2-3-1001"),
        };
        var back = SvcStop.Parse(SvcStop.Serialize(list, Now));
        Assert.Equal(2, back.Count);
        Assert.Equal("EMP-1", back[0].EmployeeId); // normalized order
        Assert.Null(back[0].StoppedUntil);
        Assert.Equal(Now.AddHours(2), back[1].StoppedUntil);
        Assert.Equal("S-1-5-21-1-2-3-1002", back[1].WindowsSid);
        Assert.Equal("Admin", back[1].StoppedBy);
    }

    [Fact]
    public void File_UnreadableEndTime_EntryDropped()
    {
        const string json = """
            {"accounts":[
              {"employeeId":"EMP-1","windowsUser":"ali","stoppedUntil":"soon"},
              {"employeeId":"EMP-2","windowsUser":"bea","stoppedUntil":12},
              {"employeeId":"EMP-3","windowsUser":"carl","stoppedUntil":null},
              {"employeeId":"EMP-4","windowsUser":"","windowsSid":""}
            ]}
            """;
        var list = SvcStop.Parse(json);
        Assert.Single(list);
        Assert.Equal("EMP-3", list[0].EmployeeId);
    }

    [Fact]
    public void Server_TimeFormats()
    {
        Assert.True(SvcStop.TryParseTime(null, out var none));
        Assert.Null(none);
        Assert.True(SvcStop.TryParseTime("2026-12-04T17:30:00Z", out var utc));
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 17, 30, 0, TimeSpan.Zero), utc);
        Assert.True(SvcStop.TryParseTime("2026-12-04T22:30:00.123456+05:00", out var pk));
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 17, 30, 0, 123, TimeSpan.Zero).AddTicks(4560), pk!.Value.ToUniversalTime());
        Assert.False(SvcStop.TryParseTime("not a time", out _));
    }

    [Fact]
    public void UntrustedFile_IsIgnoredAndDeleted()
    {
        var path = WriteTemp(SvcStop.Serialize(new[] { Entry("EMP-1", "ali") }, Now));
        try
        {
            Assert.Empty(SvcStop.LoadFrom(path, _ => false));
            Assert.False(File.Exists(path));
        }
        finally { TryDelete(path); }
    }

    [Fact]
    public void TrustedFile_IsLoaded()
    {
        var path = WriteTemp(SvcStop.Serialize(new[] { Entry("EMP-1", "ali") }, Now));
        try
        {
            var list = SvcStop.LoadFrom(path, _ => true);
            Assert.Equal("EMP-1", Assert.Single(list).EmployeeId);
        }
        finally { TryDelete(path); }
    }

    [Fact]
    public void MissingOrBrokenFile_Nobody()
    {
        Assert.Empty(SvcStop.LoadFrom(Path.Combine(Path.GetTempPath(), "alpha-ts-missing-" + Guid.NewGuid() + ".json"), _ => true));
        var path = WriteTemp("{ not json");
        try { Assert.Empty(SvcStop.LoadFrom(path, _ => true)); }
        finally { TryDelete(path); }
    }

    [Fact]
    public void FileOwnedByAUser_IsNotTrusted()
    {
        var path = WriteTemp("{}");
        try
        {
            // What a standard user can plant in the dlp folder: a file they own.
            var me = WindowsIdentity.GetCurrent().User!;
            var fi = new FileInfo(path);
            var sec = fi.GetAccessControl();
            sec.SetOwner(me);
            fi.SetAccessControl(sec);
            Assert.False(SvcStop.IsTrusted(path));
            Assert.False(SvcStop.IsTrusted(path + ".missing"));
        }
        finally { TryDelete(path); }
    }

    // ── Tracker: the service's answer over the pipe ────────────────────────────────────────────

    [Fact]
    public void Tracker_Stopped()
    {
        var a = TrackerStop.Parse("""{"ok":true,"stopped":true,"employeeId":"EMP-1","stoppedAt":"2026-12-04T11:55:00Z","stoppedBy":"Admin","stoppedUntil":"2026-12-04T13:00:00Z"}""");
        Assert.NotNull(a);
        Assert.True(a!.Stopped);
        Assert.Equal("EMP-1", a.EmployeeId);
        Assert.Equal("Admin", a.StoppedBy);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.Zero), a.StoppedUntil);
    }

    [Fact]
    public void Tracker_StoppedUntilReAdded()
    {
        var a = TrackerStop.Parse("""{"ok":true,"stopped":true,"employeeId":"EMP-1","stoppedAt":null,"stoppedBy":"","stoppedUntil":null}""");
        Assert.True(a!.Stopped);
        Assert.Null(a.StoppedUntil);
    }

    [Fact]
    public void Tracker_ExplicitNotStopped()
    {
        var a = TrackerStop.Parse("""{"ok":true,"stopped":false,"employeeId":"","stoppedAt":null,"stoppedBy":"","stoppedUntil":null}""");
        Assert.NotNull(a);
        Assert.False(a!.Stopped);
    }

    [Theory]
    [InlineData("""{"ok":false,"error":"unknown_op"}""")]    // older service
    [InlineData("""{"ok":false,"error":"caller_unknown"}""")]
    [InlineData("""{"stopped":true}""")]                      // no ok
    [InlineData("not json")]
    [InlineData("")]
    [InlineData(null)]
    public void Tracker_NoAnswer(string? body) => Assert.Null(TrackerStop.Parse(body));

    [Fact]
    public void Tracker_UnreadableEndTime_NotStopped()
    {
        var a = TrackerStop.Parse("""{"ok":true,"stopped":true,"employeeId":"EMP-1","stoppedUntil":"later"}""");
        Assert.False(a!.Stopped);
    }

    [Fact]
    public void Tracker_FreshAnswer_Counts()
    {
        var a = new TrackerStop.Answer(true, "EMP-1", "Admin", Now, Now.AddHours(1));
        Assert.Same(a, TrackerStop.Effective(a, answerAtMs: 100_000, nowMs: 105_000, now: Now));
    }

    [Fact]
    public void Tracker_StaleAnswer_RestrictionsOn()
    {
        var a = new TrackerStop.Answer(true, "EMP-1", "Admin", Now, null);
        Assert.Null(TrackerStop.Effective(a, answerAtMs: 100_000, nowMs: 100_000 + 10_001, now: Now));
    }

    [Fact]
    public void Tracker_EndTimePassed_RestrictionsOnEvenWithoutService()
    {
        var a = new TrackerStop.Answer(true, "EMP-1", "Admin", Now.AddHours(-1), Now.AddMinutes(-1));
        Assert.Null(TrackerStop.Effective(a, answerAtMs: 100_000, nowMs: 100_500, now: Now));
    }

    [Fact]
    public void Tracker_NoAnswerOrNotStopped_RestrictionsOn()
    {
        Assert.Null(TrackerStop.Effective(null, 0, 0, Now));
        Assert.Null(TrackerStop.Effective(new TrackerStop.Answer(false, "", "", null, null), 100, 100, Now));
    }

    private static string WriteTemp(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), "alpha-ts-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, content);
        return path;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* ignore */ }
    }
}
