using AlphaAITracker.Service;
using Xunit;

namespace client.Tests;

public class WifiGuardTests
{
    private const string Connected = """
        <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
          <System><Provider Name="Microsoft-Windows-WLAN-AutoConfig"/><EventID>8001</EventID><EventRecordID>412</EventRecordID></System>
          <EventData>
            <Data Name="InterfaceGuid">{11111111-2222-3333-4444-555555555555}</Data>
            <Data Name="InterfaceDescription">Intel(R) Wi-Fi 6 AX201 160MHz</Data>
            <Data Name="ConnectionMode">Manual connection with a profile</Data>
            <Data Name="ProfileName">Office Guest</Data>
            <Data Name="SSID">Office Guest</Data>
            <Data Name="BSSType">Infrastructure</Data>
          </EventData>
        </Event>
        """;

    private const string Failed = """
        <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
          <System><EventID>8002</EventID></System>
          <EventData>
            <Data Name="InterfaceDescription">Realtek 8821CE Wireless LAN</Data>
            <Data Name="ConnectionMode">Manual connection with a profile</Data>
            <Data Name="ProfileName">Ali iPhone</Data>
            <Data Name="SSID">Ali iPhone</Data>
            <Data Name="FailureReason">The specific network is not available.</Data>
          </EventData>
        </Event>
        """;

    [Fact]
    public void Connected_event_gives_a_connected_alert_with_the_network_name()
    {
        var e = WifiGuard.ParseEvent(Connected);
        Assert.NotNull(e);
        Assert.Equal(8001, e!.Id);
        Assert.Equal("Office Guest", e.Ssid);
        var (type, severity, detail) = WifiGuard.Describe(e);
        Assert.Equal("wifi_connected", type);
        Assert.Equal("medium", severity);
        Assert.Contains("\"Office Guest\"", detail);
        Assert.Contains("Intel(R) Wi-Fi 6 AX201", detail);
    }

    [Fact]
    public void Failed_event_gives_an_attempt_alert_with_the_reason()
    {
        var e = WifiGuard.ParseEvent(Failed);
        Assert.NotNull(e);
        var (type, _, detail) = WifiGuard.Describe(e!);
        Assert.Equal("wifi_connect_attempt", type);
        Assert.Contains("\"Ali iPhone\"", detail);
        Assert.Contains("did not connect (The specific network is not available).", detail);
    }

    [Fact]
    public void Hidden_network_uses_the_profile_name_then_a_plain_text()
    {
        var e = new WifiGuard.WlanEvent(8001, "", "Saved profile", "", "", "");
        Assert.Contains("\"Saved profile\"", WifiGuard.Describe(e).Detail);
        Assert.Contains("(hidden network)", WifiGuard.Describe(e with { Profile = "" }).Detail);
    }

    [Theory]
    [InlineData("<Event><System><EventID>8003</EventID></System></Event>")] // disconnected: not an alert
    [InlineData("<Event><System><EventID>abc</EventID></System></Event>")]
    [InlineData("not xml at all")]
    [InlineData("")]
    public void Other_or_broken_events_are_ignored(string xml) => Assert.Null(WifiGuard.ParseEvent(xml));

    [Theory]
    [InlineData(71, 0x84, @"PCI\VEN_8086&DEV_A0F0\3&11583659&0&A3", true)]   // physical Wi-Fi card
    [InlineData(71, 0x4, @"USB\VID_0BDA&PID_8179\00E04C0001", true)]         // USB Wi-Fi stick
    [InlineData(6, 0x84, @"PCI\VEN_10EC&DEV_8168\01000000684CE00000", false)] // Ethernet
    [InlineData(71, 0x1, @"{5D624F94-8850-40C3-A3FA-A4FD2080BAF3}\VWIFIMP_WFD\5&1", false)] // Wi-Fi Direct virtual
    [InlineData(71, 0x84, "", false)]
    public void Only_physical_wifi_adapters_count(int ifType, int characteristics, string id, bool expected) =>
        Assert.Equal(expected, WifiGuard.IsWifiAdapter(ifType, characteristics, id));

    [Fact]
    public void Missing_registry_values_are_not_wifi()
    {
        Assert.False(WifiGuard.IsWifiAdapter(null, 0x84, "X"));
        Assert.False(WifiGuard.IsWifiAdapter(71, null, "X"));
        Assert.Equal(71, WifiGuard.ToInt("71"));
        Assert.Equal(132, WifiGuard.ToInt(132));
        Assert.Null(WifiGuard.ToInt("x"));
        Assert.Null(WifiGuard.ToInt(null));
    }

    [Fact]
    public void Blocked_list_round_trips_and_an_empty_list_removes_the_file()
    {
        var path = Path.Combine(Path.GetTempPath(), "wifi_blocked_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            Assert.Empty(WifiGuard.LoadBlocked(path));
            WifiGuard.SaveBlocked(path, new HashSet<string> { @"PCI\VEN_8086&DEV_A0F0\3" });
            var back = WifiGuard.LoadBlocked(path);
            Assert.Single(back);
            Assert.Contains(@"pci\ven_8086&dev_a0f0\3", back); // device ids are not case sensitive
            WifiGuard.SaveBlocked(path, new HashSet<string>());
            Assert.False(File.Exists(path));
            File.WriteAllText(path, "{broken");
            Assert.Empty(WifiGuard.LoadBlocked(path));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}

public class GoodbyeReasonTests
{
    [Theory]
    [InlineData(true, false, false, "shutdown")]
    [InlineData(true, true, true, "shutdown")]      // Windows going down wins
    [InlineData(false, true, false, "uninstall")]
    [InlineData(false, false, true, "update")]
    [InlineData(false, false, false, "service_stop")] // stopped while Windows keeps running
    public void Reason(bool shuttingDown, bool uninstalling, bool updating, string want) =>
        Assert.Equal(want, MachineAccountWorker.GoodbyeReason(shuttingDown, uninstalling, updating));
}
