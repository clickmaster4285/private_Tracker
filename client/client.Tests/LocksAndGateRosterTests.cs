using System.Text.Json;
using System.Text.Json.Nodes;
using AlphaAITracker.Service;
using client.Services.ScreenGuard;
using Xunit;

namespace client.Tests;

/// <summary>Alerts that lock the PC, the siren button's password check, and the gate's shift list.</summary>
public class LocksAndGateRosterTests
{
    [Theory]
    [InlineData("CAPTURE_ALERT", "capture")]
    [InlineData("WRISTWATCH_ALERT", "wristwatch")]
    [InlineData("EARBUDS_ALERT", "earbuds")]
    [InlineData("USB_ALERT", "usb")]
    public void LockReason_PerAlert(string type, string reason) =>
        Assert.Equal(reason, ScreenGuardService.LockReasonFor(new SgEvent { Event = type }));

    [Fact]
    public void CameraBlocked_InVisionHostMode_JoinsTheHostSession()
    {
        var host = new SgEvent { SessionId = "11111111-1111-1111-1111-111111111111", PresentTotalS = 90, AbsentTotalS = 5 };
        var ev = ScreenGuardService.CameraBlockedEvent(host, null, 3, 0.5, 1.2);
        Assert.Equal("PERSON_ALERT", ev.Event);
        Assert.Equal("camera_blocked", ScreenGuardService.LockReasonFor(ev));
        Assert.Equal(host.SessionId, ev.SessionId);
        Assert.Equal(90, ev.PresentTotalS);
        Assert.True(Guid.TryParse(ScreenGuardService.CameraBlockedEvent(null, null, 3, 0.5, 1).SessionId, out _));
    }

    [Fact]
    public void UsbEvent_HasWhatTheTrackerReads()
    {
        var doc = JsonNode.Parse(UsbLockEvent.ToJson("id1", "CIIS-0018", "Kingston", "serial 1", DateTimeOffset.UtcNow))!;
        Assert.Equal("USB_ALERT", doc["event"]!.GetValue<string>());
        Assert.Equal("CIIS-0018", doc["employeeId"]!.GetValue<string>());
        Assert.Equal("Kingston", doc["payload"]!["device"]!.GetValue<string>());
        Assert.True(Guid.TryParse(doc["sessionId"]!.GetValue<string>(), out _));
    }

    [Fact]
    public void Siren_NeedsAnAdministrator_AndClosesAfterFiveWrongTries()
    {
        SirenStop.Reset();
        var now = DateTimeOffset.UtcNow;
        var stops = 0;
        string Try(bool admin, DateTimeOffset at) =>
            JsonSerializer.Serialize(SirenStop.TryStop("u", "p", at, (_, _) => admin, () => stops++));

        for (var i = 0; i < SirenStop.MaxWrong; i++) Assert.Contains("refused", Try(false, now));
        Assert.Contains("too_many", Try(true, now)); // even the right password waits
        Assert.Equal(0, stops);
        Assert.Contains("\"ok\":true", Try(true, now + SirenStop.LockFor + TimeSpan.FromSeconds(1)));
        Assert.Equal(1, stops);
        SirenStop.Reset();
    }

    private static string Schedule(string start, string end, string name) =>
        "{\"timezone\":\"Asia/Karachi\",\"weeklyPattern\":{},\"holidays\":[],\"datedShifts\":true,\"shifts\":["
        + string.Join(",", new[] { "2026-12-30", "2026-12-31", "2027-01-01" }.Select(d =>
            $"{{\"date\":\"{d}\",\"start\":\"{start}\",\"end\":\"{end}\",\"name\":\"{name}\"}}")) + "]}";

    // 31 Dec 2026, 09:30 in Karachi (UTC+5).
    private static readonly DateTimeOffset Morning = new(2026, 12, 31, 4, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Roster_ShowsOnlyTheEmployeeOnShift()
    {
        var rows = GateRoster.Build(new[]
        {
            ("CIIS-0018", Schedule("07:00", "14:59", "Day Shift")),
            ("CIIS-0017", Schedule("15:00", "23:00", "Evening Shift")),
        }, Morning);
        var r = Assert.Single(rows);
        Assert.Equal(("CIIS-0018", "Day Shift", true, "07:00 to 14:59"), (r.EmployeeId, r.Shift, r.OnNow, r.Time));
    }

    [Fact]
    public void Roster_NightShift_IsStillOnAfterMidnight()
    {
        // 31 Dec, 02:00 in Karachi: the shift that began on 30 Dec at 22:00.
        var r = Assert.Single(GateRoster.Build(new[] { ("N", Schedule("22:00", "06:00", "Night Shift")) },
            new DateTimeOffset(2026, 12, 30, 21, 0, 0, TimeSpan.Zero)));
        Assert.True(r.OnNow);
        Assert.Equal(("Night Shift", "22:00 to 06:00"), (r.Shift, r.Time));
    }

    [Fact]
    public void Roster_NobodyOnShift_ShowsWhoComesNext()
    {
        var r = Assert.Single(GateRoster.Build(new[]
        {
            ("LATE", Schedule("18:00", "23:00", "Late")),
            ("NEXT", Schedule("15:00", "18:00", "Evening")),
        }, Morning));
        Assert.Equal(("NEXT", false, "today"), (r.EmployeeId, r.OnNow, r.Day));
    }
}
