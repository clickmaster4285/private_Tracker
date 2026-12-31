using AlphaAITracker.Service;
using Xunit;

namespace client.Tests;

[Collection("OfflineUnlock")] // shared static state
public class OfflineUnlockTests
{
    // sha256("test"); the same vectors are pinned on the server (machine_offline_unlock_test.go).
    private const string Hash = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
    private static readonly DateTimeOffset T0 = new(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Same_numbers_as_the_server()
    {
        Assert.Equal(Hash, OfflineUnlock.TokenHash("test"));
        Assert.Equal(Hash, OfflineUnlock.TokenHash("  test \n"));
        Assert.Equal("76", OfflineUnlock.Check(Hash, "482719"));
        Assert.Equal("430681", OfflineUnlock.Answer(Hash, "48271976"));
        Assert.Equal("31", OfflineUnlock.Check(Hash, "000000"));
        Assert.Equal("704648", OfflineUnlock.Answer(Hash, "00000031"));
        Assert.Equal("4827-1976", OfflineUnlock.Show("48271976"));
    }

    [Fact]
    public void Right_answer_opens_once_and_only_that_lock()
    {
        OfflineUnlock.Reset();
        var s = OfflineUnlock.Status("lock-1", T0, Hash, _ => 482719);
        Assert.True(s.Ok);
        Assert.Equal("4827-1976", s.Code);
        // Same lock, a minute later: the same code (the employee is still reading it out).
        Assert.Equal("4827-1976", OfflineUnlock.Status("lock-1", T0.AddMinutes(1), Hash, _ => 111111).Code);
        // The answer does not open another lock.
        Assert.Equal("no_code", OfflineUnlock.Verify("lock-2", "430681", T0.AddMinutes(1), Hash).Error);
        var ok = OfflineUnlock.Verify("lock-1", "430 681", T0.AddMinutes(2), Hash);
        Assert.True(ok.Ok);
        Assert.Equal("48271976", ok.UsedCode);
        // Used: the same answer is worth nothing afterwards.
        Assert.False(OfflineUnlock.Verify("lock-1", "430681", T0.AddMinutes(3), Hash).Ok);
    }

    [Fact]
    public void Code_changes_after_ten_minutes_and_the_old_answer_has_three_more_minutes()
    {
        OfflineUnlock.Reset();
        OfflineUnlock.Status("lock-1", T0, Hash, _ => 482719);
        var next = OfflineUnlock.Status("lock-1", T0.AddMinutes(10), Hash, _ => 0);
        Assert.Equal("0000-0031", next.Code);
        Assert.True(OfflineUnlock.Verify("lock-1", "430681", T0.AddMinutes(12), Hash).Ok); // answer was on its way by phone

        OfflineUnlock.Reset();
        OfflineUnlock.Status("lock-1", T0, Hash, _ => 482719);
        OfflineUnlock.Status("lock-1", T0.AddMinutes(10), Hash, _ => 0);
        Assert.False(OfflineUnlock.Verify("lock-1", "430681", T0.AddMinutes(14), Hash).Ok); // too late
        Assert.True(OfflineUnlock.Verify("lock-1", "704648", T0.AddMinutes(14), Hash).Ok);  // the new one works
    }

    [Fact]
    public void Five_wrong_answers_close_it_for_five_minutes()
    {
        OfflineUnlock.Reset();
        OfflineUnlock.Status("lock-1", T0, Hash, _ => 482719);
        for (var i = 0; i < 4; i++) Assert.Equal("refused", OfflineUnlock.Verify("lock-1", "000000", T0, Hash).Error);
        Assert.Equal("too_many", OfflineUnlock.Verify("lock-1", "000000", T0, Hash).Error);
        // Even the right answer waits.
        Assert.Equal("too_many", OfflineUnlock.Verify("lock-1", "430681", T0.AddMinutes(4), Hash).Error);
        Assert.True(OfflineUnlock.Status("lock-1", T0.AddMinutes(4), Hash, _ => 1).WaitSec > 0);
        Assert.True(OfflineUnlock.Verify("lock-1", "430681", T0.AddMinutes(5).AddSeconds(1), Hash).Ok);
    }

    [Fact]
    public void Not_registered_pc_and_bad_input()
    {
        OfflineUnlock.Reset();
        Assert.Equal("not_registered", OfflineUnlock.Status("lock-1", T0, null, _ => 1).Error);
        Assert.Equal("not_registered", OfflineUnlock.Verify("lock-1", "123456", T0, "").Error);
        OfflineUnlock.Status("lock-1", T0, Hash, _ => 482719);
        Assert.Equal("empty", OfflineUnlock.Verify("lock-1", "12345", T0, Hash).Error);
        Assert.Equal("empty", OfflineUnlock.Verify("lock-1", "abc", T0, Hash).Error);
        // Another PC's secret gives another answer.
        Assert.NotEqual(OfflineUnlock.Answer(Hash, "48271976"), OfflineUnlock.Answer(OfflineUnlock.TokenHash("other"), "48271976"));
    }
}

public class NetworkDiagnosisTests
{
    private static NetFacts F(bool link = true, bool addr = true, bool dhcp = true, bool gw = true, bool gwOk = true,
        bool dns = true, bool same = false, bool serverArp = false) => new(link, addr, dhcp, gw, gwOk, dns, same, serverArp);

    [Fact]
    public void Cause_from_what_the_pc_measured()
    {
        Assert.Equal(NetCause.Cable, NetworkDiagnosis.Decide(F(link: false)));
        Assert.Equal(NetCause.NoAddress, NetworkDiagnosis.Decide(F(addr: false)));
        // Server on the same network as the PC.
        Assert.Equal(NetCause.ServerApp, NetworkDiagnosis.Decide(F(same: true, serverArp: true)));
        Assert.Equal(NetCause.ServerOff, NetworkDiagnosis.Decide(F(same: true, serverArp: false)));
        Assert.Equal(NetCause.ServerOff, NetworkDiagnosis.Decide(F(same: true, gw: false, gwOk: false)));
        Assert.Equal(NetCause.Gateway, NetworkDiagnosis.Decide(F(same: true, gwOk: false))); // nothing answers at all
        // Server behind the gateway.
        Assert.Equal(NetCause.NoGateway, NetworkDiagnosis.Decide(F(gw: false, gwOk: false)));
        Assert.Equal(NetCause.Gateway, NetworkDiagnosis.Decide(F(gwOk: false)));
        Assert.Equal(NetCause.Server, NetworkDiagnosis.Decide(F()));
        Assert.Equal(NetCause.Dns, NetworkDiagnosis.Decide(F(dns: false)));
        Assert.Equal(NetCause.Gateway, NetworkDiagnosis.Decide(F(dns: false, gwOk: false))); // the name fails because the network does
    }

    [Fact]
    public void Repairs_are_mild_first_spaced_and_never_for_cable_or_server()
    {
        double? Never(string _) => null;
        foreach (var c in new[] { NetCause.Cable, NetCause.ServerOff, NetCause.ServerApp, NetCause.Server, NetCause.NoGateway })
            Assert.Null(NetworkDiagnosis.NextRepair(c, true, 600, Never, true));

        Assert.Null(NetworkDiagnosis.NextRepair(NetCause.NoAddress, true, 5, Never, true));
        Assert.Equal("renew_address", NetworkDiagnosis.NextRepair(NetCause.NoAddress, true, 12, Never, true));
        Assert.Null(NetworkDiagnosis.NextRepair(NetCause.NoAddress, true, 40, s => 30, true));   // asked 30 s ago
        Assert.Equal("renew_address", NetworkDiagnosis.NextRepair(NetCause.NoAddress, true, 80, s => 61, true));
        Assert.Null(NetworkDiagnosis.NextRepair(NetCause.NoAddress, false, 80, Never, true));    // fixed address: nothing to renew

        Assert.Null(NetworkDiagnosis.NextRepair(NetCause.Gateway, true, 10, Never, true));
        Assert.Equal("clear_neighbours", NetworkDiagnosis.NextRepair(NetCause.Gateway, true, 25, Never, true));
        Assert.Equal("renew_address", NetworkDiagnosis.NextRepair(NetCause.Gateway, true, 45, s => s == "clear_neighbours" ? 20 : null, true));
        // Two minutes in, the milder steps were just tried: restart the card, once per 30 minutes.
        double? Recent(string s) => s == "restart_card" ? null : 30;
        Assert.Equal("restart_card", NetworkDiagnosis.NextRepair(NetCause.Gateway, true, 125, Recent, true));
        Assert.Null(NetworkDiagnosis.NextRepair(NetCause.Gateway, true, 125, Recent, false));    // switched off
        Assert.Null(NetworkDiagnosis.NextRepair(NetCause.Gateway, true, 900, s => s == "restart_card" ? 700 : 30, true));
        Assert.Equal("clear_names", NetworkDiagnosis.NextRepair(NetCause.Dns, true, 15, Never, true));
    }

    [Fact]
    public void Report_says_how_long_why_and_what_was_tried()
    {
        var from = new DateTimeOffset(2026, 12, 31, 10, 4, 12, TimeSpan.Zero);
        var text = NetworkDiagnosis.Report(from, from.AddSeconds(148), new[] { NetCause.NoAddress }, new[] { "renew_address", "renew_address" });
        Assert.Contains("2 min 28 s", text);
        Assert.Contains("no network address", text);
        Assert.Contains("asked for a new network address", text);
        Assert.Equal(1, text.Split("asked for a new network address").Length - 1); // listed once
        Assert.Contains("Nothing to repair on the PC itself", NetworkDiagnosis.Report(from, from.AddMinutes(90), new[] { NetCause.Cable }, Array.Empty<string>()));
        Assert.Contains("1 h 30 min", NetworkDiagnosis.Report(from, from.AddMinutes(90), new[] { NetCause.Cable }, Array.Empty<string>()));
        foreach (NetCause c in Enum.GetValues<NetCause>())
        {
            Assert.False(string.IsNullOrWhiteSpace(NetworkDiagnosis.Text(c)));
            if (c != NetCause.None) Assert.False(string.IsNullOrWhiteSpace(NetworkDiagnosis.EmployeeText(c)));
        }
    }

    [Fact]
    public void Same_subnet()
    {
        var mask = System.Net.IPAddress.Parse("255.255.255.0");
        Assert.True(NetworkWatchdogWorker.SameSubnet(System.Net.IPAddress.Parse("10.60.10.150"), System.Net.IPAddress.Parse("10.60.10.201"), mask));
        Assert.False(NetworkWatchdogWorker.SameSubnet(System.Net.IPAddress.Parse("10.60.10.150"), System.Net.IPAddress.Parse("10.60.30.40"), mask));
    }
}
