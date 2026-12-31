using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>Why this PC cannot reach the server.</summary>
internal enum NetCause { None, Cable, NoAddress, NoGateway, Gateway, Dns, ServerOff, ServerApp, Server }

/// <summary>What the PC measured when the server stopped answering.</summary>
internal sealed record NetFacts(
    bool LinkUp,            // a physical network card has a link (cable / Wi-Fi connected)
    bool HasAddress,        // it has a usable IPv4 address (not 169.254.x.x)
    bool Dhcp,              // the address comes from DHCP
    bool HasGateway,
    bool GatewayAnswers,    // the gateway answers on the local network (ARP: not stopped by the firewall)
    bool DnsOk,             // the server's name resolves (true when the server is given as an address)
    bool ServerSameSubnet,
    bool ServerAnswersArp); // the server PC itself answers on the local network

/// <summary>Pure rules: which cause, which text, which repair next. Unit-tested.</summary>
internal static class NetworkDiagnosis
{
    internal static NetCause Decide(NetFacts f)
    {
        if (!f.LinkUp) return NetCause.Cable;
        if (!f.HasAddress) return NetCause.NoAddress;
        if (f.DnsOk && f.ServerSameSubnet)
        {
            if (f.ServerAnswersArp) return NetCause.ServerApp;
            // Not even the gateway answers: the fault is on this PC's side of the network.
            return f.HasGateway && !f.GatewayAnswers ? NetCause.Gateway : NetCause.ServerOff;
        }
        if (!f.HasGateway) return NetCause.NoGateway;
        if (!f.GatewayAnswers) return NetCause.Gateway;
        return f.DnsOk ? NetCause.Server : NetCause.Dns;
    }

    /// <summary>For the administrator (alert text).</summary>
    internal static string Text(NetCause c) => c switch
    {
        NetCause.Cable => "the network cable was unplugged, or the switch port was off",
        NetCause.NoAddress => "the PC had no network address (the DHCP server gave none)",
        NetCause.NoGateway => "no gateway was set on the PC",
        NetCause.Gateway => "the cable was connected but nothing on the network answered (switch, uplink or gateway)",
        NetCause.Dns => "the server's name could not be found (DNS)",
        NetCause.ServerOff => "the PC's network worked but the server PC did not answer (off, unplugged or a changed address)",
        NetCause.ServerApp => "the server PC was on but the Alpha server program was not answering",
        NetCause.Server => "the gateway answered but the server could not be reached (server off, or blocked on the way)",
        _ => "not known",
    };

    /// <summary>For the employee (lock screen): short, no technical words.</summary>
    internal static string EmployeeText(NetCause c) => c switch
    {
        NetCause.Cable => "The network cable of this PC is not connected.",
        NetCause.NoAddress or NetCause.NoGateway or NetCause.Gateway or NetCause.Dns => "This PC is not connected to the office network.",
        NetCause.ServerOff or NetCause.ServerApp or NetCause.Server => "The office server is not answering.",
        _ => "",
    };

    /// <summary>
    /// The next repair to try, or null. One step per check, mildest first, each with its own pause so a
    /// broken network is never hammered. Restarting the network card is last and rare.
    /// </summary>
    internal static string? NextRepair(NetCause cause, bool dhcp, double offlineSec, Func<string, double?> secSince, bool mayRestartCard)
    {
        bool Due(string step, double after, double every) =>
            offlineSec >= after && (secSince(step) is not { } s || s >= every);
        switch (cause)
        {
            case NetCause.NoAddress:
                return dhcp && Due("renew_address", 10, 60) ? "renew_address" : null;
            case NetCause.Gateway:
                if (Due("clear_neighbours", 20, 120)) return "clear_neighbours";
                if (dhcp && Due("renew_address", 40, 120)) return "renew_address";
                return mayRestartCard && Due("restart_card", 120, 1800) ? "restart_card" : null;
            case NetCause.Dns:
                return Due("clear_names", 10, 120) ? "clear_names" : null;
            default:
                return null; // cable / server: nothing this PC can repair
        }
    }

    internal static string RepairText(string step) => step switch
    {
        "renew_address" => "asked for a new network address",
        "clear_neighbours" => "cleared the list of network neighbours",
        "clear_names" => "cleared saved server names",
        "restart_card" => "restarted the network card",
        _ => step,
    };

    internal static string Span(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{t.TotalSeconds:0} s"
        : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s"
        : $"{(int)t.TotalHours} h {t.Minutes} min";

    /// <summary>The alert the administrator reads once the PC is back.</summary>
    internal static string Report(DateTimeOffset from, DateTimeOffset to, IReadOnlyList<NetCause> causes, IReadOnlyList<string> repairs)
    {
        var why = causes.Count == 0 ? "not known" : string.Join("; then ", causes.Select(Text));
        var tried = repairs.Count == 0
            ? "Nothing to repair on the PC itself."
            : "The PC " + string.Join(", ", repairs.Distinct().Select(RepairText)) + ".";
        return $"This PC could not reach the server for {Span(to - from)} ({from.ToLocalTime():HH:mm:ss} to {to.ToLocalTime():HH:mm:ss}). "
            + $"Cause: {why}. {tried}";
    }
}

/// <summary>What other parts of the service ask: is the server reachable right now, and why not.</summary>
internal static class NetworkWatchdog
{
    internal sealed record State(bool Reachable, NetCause Cause, DateTimeOffset CheckedAt);

    private static volatile State _state = new(true, NetCause.None, default);
    private static (string Host, int Port)? _target;

    internal static State Current => _state;
    internal static void Set(bool reachable, NetCause cause) => _state = new(reachable, cause, DateTimeOffset.UtcNow);
    internal static void Target(string host, int port) => _target = (host, port);

    /// <summary>
    /// For the lock screen: the state, re-measured when it is older than 4 s, so a pulled cable shows
    /// the unlock code at once and not at the next round of the watchdog.
    /// </summary>
    internal static State FreshState()
    {
        var s = _state;
        if (_target is not { } t || DateTimeOffset.UtcNow - s.CheckedAt < TimeSpan.FromSeconds(4)) return s;
        var ok = Probe(t.Host, t.Port, 1500);
        s = new(ok, ok ? NetCause.None : s.Cause == NetCause.None ? NetCause.Server : s.Cause, DateTimeOffset.UtcNow);
        _state = s;
        return s;
    }

    /// <summary>Can a connection to the server's port be opened? (the only thing the lockdown firewall always allows)</summary>
    internal static bool Probe(string host, int port, int timeoutMs)
    {
        try
        {
            using var c = new TcpClient();
            return c.ConnectAsync(host, port).Wait(timeoutMs) && c.Connected;
        }
        catch { return false; }
    }
}

/// <summary>
/// Network watchdog: when the server stops answering, find out why (cable, address, gateway, server),
/// try the safe repairs, and tell the administrator the reason once the PC is back
/// (alert <c>network_report</c>). Works with nobody signed in. Switches (service.env, default on):
/// <c>ALPHA_NET_WATCHDOG</c>, <c>ALPHA_NET_WATCHDOG_REPAIR</c>, <c>ALPHA_NET_WATCHDOG_RESTART_CARD</c>.
/// </summary>
public sealed class NetworkWatchdogWorker : BackgroundService
{
    private readonly DlpConfig _cfg;
    private readonly ILogger<NetworkWatchdogWorker> _log;

    public NetworkWatchdogWorker(DlpConfig cfg, ILogger<NetworkWatchdogWorker> log)
    {
        _cfg = cfg;
        _log = log;
        OfflineUnlock.Configure(cfg);
    }

    private sealed class Episode
    {
        public DateTimeOffset StartedAt { get; set; }
        public List<NetCause> Causes { get; set; } = new();
        public List<string> Repairs { get; set; } = new();
    }

    private string EpisodePath => Path.Combine(_cfg.DataDir, "network_watchdog.json");
    private string LogPath => Path.Combine(_cfg.DataDir, "network_watchdog.log");
    private readonly Dictionary<string, DateTimeOffset> _lastRepair = new();

    private static bool On(string name) =>
        !string.Equals((Environment.GetEnvironmentVariable(name) ?? "").Trim(), "false", StringComparison.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !On("ALPHA_NET_WATCHDOG")) return;
        try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { return; } // Windows is still bringing the network up
        var episode = LoadEpisode(); // offline when the service last stopped: the same outage goes on
        var fails = episode is null ? 0 : 2;
        while (!ct.IsCancellationRequested)
        {
            var delay = 10;
            try
            {
                var target = ServerTarget();
                if (target is { } t)
                {
                    NetworkWatchdog.Target(t.Host, t.Port);
                    if (NetworkWatchdog.Probe(t.Host, t.Port, 3000))
                    {
                        NetworkWatchdog.Set(true, NetCause.None);
                        fails = 0;
                        if (episode is not null) { Recovered(episode); episode = null; }
                        await OfflineUnlock.FlushUsedAsync(ct);
                    }
                    else
                    {
                        fails++;
                        var facts = Measure(t.Host);
                        var cause = NetworkDiagnosis.Decide(facts.Facts);
                        NetworkWatchdog.Set(false, cause);
                        delay = 5;
                        if (fails >= 2) // one lost answer is not an outage
                        {
                            if (episode is null)
                            {
                                episode = new Episode { StartedAt = DateTimeOffset.UtcNow.AddSeconds(-10) };
                                _lastRepair.Clear();
                            }
                            if (episode.Causes.Count == 0 || episode.Causes[^1] != cause)
                            {
                                episode.Causes.Add(cause);
                                Note($"server not reachable: {NetworkDiagnosis.Text(cause)}");
                                _log.LogWarning("Network watchdog: server not reachable — {Cause}", NetworkDiagnosis.Text(cause));
                                SaveEpisode(episode);
                            }
                            if (On("ALPHA_NET_WATCHDOG_REPAIR") && !RemoteUninstall.Active)
                                Repair(episode, cause, facts);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogDebug(ex, "Network watchdog round failed");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(delay), ct); } catch (OperationCanceledException) { break; }
        }
    }

    private (string Host, int Port)? ServerTarget()
    {
        var url = MachineAccountWorker.CurrentMachineAuth(_cfg)?.ServerUrl;
        if (string.IsNullOrWhiteSpace(url)) url = _cfg.ServerUrl;
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.Length > 0 ? (u.Host, u.Port) : null;
    }

    private void Recovered(Episode e)
    {
        var now = DateTimeOffset.UtcNow;
        var text = NetworkDiagnosis.Report(e.StartedAt, now, e.Causes, e.Repairs);
        Note("server reachable again. " + text);
        _log.LogInformation("Network watchdog: {Report}", text);
        try { File.Delete(EpisodePath); } catch { }
        // Short blips are logged only; the administrator hears about real outages.
        if (now - e.StartedAt >= TimeSpan.FromSeconds(60))
            MachineAccountWorker.RaiseSecurityAlert("network_report", "low", text, action: "alerted");
    }

    private void Repair(Episode e, NetCause cause, Measured m)
    {
        var now = DateTimeOffset.UtcNow;
        var step = NetworkDiagnosis.NextRepair(cause, m.Facts.Dhcp, (now - e.StartedAt).TotalSeconds,
            s => _lastRepair.TryGetValue(s, out var at) ? (now - at).TotalSeconds : null,
            On("ALPHA_NET_WATCHDOG_RESTART_CARD") && m.CardName.Length > 0);
        if (step is null) return;
        _lastRepair[step] = now;
        e.Repairs.Add(step);
        SaveEpisode(e);
        var sys = Environment.SystemDirectory;
        var ok = step switch
        {
            "renew_address" => Run(Path.Combine(sys, "ipconfig.exe"), 45, "/renew"),
            "clear_names" => Run(Path.Combine(sys, "ipconfig.exe"), 15, "/flushdns"),
            "clear_neighbours" => Run(Path.Combine(sys, "netsh.exe"), 15, "interface", "ip", "delete", "arpcache"),
            "restart_card" => RestartCard(m.CardName),
            _ => false,
        };
        Note($"repair: {NetworkDiagnosis.RepairText(step)} ({(ok ? "done" : "failed")})");
        _log.LogWarning("Network watchdog repair: {Step} — {Result}", NetworkDiagnosis.RepairText(step), ok ? "done" : "failed");
    }

    /// <summary>Off, 3 s, on. Switching it back on is tried until Windows reports it enabled.</summary>
    private bool RestartCard(string name)
    {
        var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        if (!Run(netsh, 20, "interface", "set", "interface", $"name={name}", "admin=disabled")) return false;
        Thread.Sleep(3000);
        for (var i = 0; i < 6; i++)
        {
            Run(netsh, 20, "interface", "set", "interface", $"name={name}", "admin=enabled");
            Thread.Sleep(2000);
            var card = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Name == name);
            if (card is not null && card.OperationalStatus != OperationalStatus.Down) return true;
            // "Down" right after enabling can also mean "no cable": enabled is what counts.
            if (card is not null && i >= 2) return true;
        }
        return false;
    }

    private static bool Run(string exe, int timeoutSec, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) return false;
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutSec * 1000)) { try { p.Kill(true); } catch { } return false; }
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    // ── measuring ───────────────────────────────────────────────────────────────────────

    private sealed record Measured(NetFacts Facts, string CardName);

    private static Measured Measure(string serverHost)
    {
        var cards = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
                or NetworkInterfaceType.Wireless80211 && IsPhysical(n.Id))
            .Where(n => IsPhysical(n.Id))
            .ToList();
        IPAddress? Gateway(NetworkInterface n) => n.GetIPProperties().GatewayAddresses
            .Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
        UnicastIPAddressInformation? Address(NetworkInterface n) => n.GetIPProperties().UnicastAddresses
            .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254."));
        bool OnServerNet(NetworkInterface n, IPAddress? srv)
        {
            try { return srv is not null && Address(n) is { } a && SameSubnet(a.Address, srv, a.IPv4Mask); }
            catch { return false; }
        }

        var up = cards.Where(n => n.OperationalStatus == OperationalStatus.Up).ToList();
        if (up.Count == 0) return new(new NetFacts(false, false, false, false, false, true, false, false), "");

        IPAddress? server = null;
        var dnsOk = true;
        if (!IPAddress.TryParse(serverHost, out server))
        {
            try
            {
                var task = Dns.GetHostAddressesAsync(serverHost);
                server = task.Wait(3000) ? task.Result.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) : null;
            }
            catch { server = null; }
            dnsOk = server is not null;
        }
        // The card set up for the server's network has no link (fixed address, cable out), while another
        // card is still up: the cable of THAT card is the fault.
        var downOnServerNet = cards.FirstOrDefault(n => n.OperationalStatus != OperationalStatus.Up && OnServerNet(n, server));
        if (downOnServerNet is not null && !up.Any(n => OnServerNet(n, server)))
            return new(new NetFacts(false, false, false, false, false, dnsOk, true, false), downOnServerNet.Name);

        // The card that leads to the server: on the server's own network, else the one with a gateway.
        var card = up.FirstOrDefault(n => OnServerNet(n, server)) ?? up.FirstOrDefault(n => Gateway(n) is not null)
            ?? up.FirstOrDefault(n => Address(n) is not null) ?? up[0];
        var addr = Address(card);
        var gw = Gateway(card);
        var dhcp = false;
        try { dhcp = card.GetIPProperties().GetIPv4Properties()?.IsDhcpEnabled ?? false; } catch { }
        if (addr is null) return new(new NetFacts(true, false, dhcp, gw is not null, false, true, false, false), card.Name);

        var same = server is not null && server.AddressFamily == AddressFamily.InterNetwork && SameSubnet(addr.Address, server, addr.IPv4Mask);
        var gwAnswers = gw is not null && Arp(gw, addr.Address);
        var serverAnswers = same && Arp(server!, addr.Address);
        return new(new NetFacts(true, true, dhcp, gw is not null, gwAnswers, dnsOk, same, serverAnswers), card.Name);
    }

    internal static bool SameSubnet(IPAddress a, IPAddress b, IPAddress mask)
    {
        var x = a.GetAddressBytes(); var y = b.GetAddressBytes(); var m = mask.GetAddressBytes();
        if (x.Length != 4 || y.Length != 4 || m.Length != 4) return false;
        for (var i = 0; i < 4; i++)
            if ((x[i] & m[i]) != (y[i] & m[i])) return false;
        return true;
    }

    /// <summary>"Is that device on my local network?" Asked below the firewall, so the lockdown does not hide it.</summary>
    private static bool Arp(IPAddress dest, IPAddress source)
    {
        try
        {
            var task = Task.Run(() =>
            {
                var mac = new byte[6];
                uint len = 6;
                return SendARP(BitConverter.ToUInt32(dest.GetAddressBytes(), 0), BitConverter.ToUInt32(source.GetAddressBytes(), 0), mac, ref len) == 0
                    && mac.Any(b => b != 0);
            });
            return task.Wait(4000) && task.Result;
        }
        catch { return false; }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] mac, ref uint macLen);

    private static readonly Dictionary<string, bool> PhysicalCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A real network card (Windows marks it NCF_PHYSICAL), not a virtual switch / VPN / tunnel card:
    /// those stay "up" with the cable out and would hide the real fault.
    /// </summary>
    private static bool IsPhysical(string id)
    {
        lock (PhysicalCache)
        {
            if (PhysicalCache.TryGetValue(id, out var known)) return known;
            var physical = false;
            try
            {
                using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}");
                foreach (var name in cls?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    try
                    {
                        using var k = cls!.OpenSubKey(name);
                        if (!string.Equals(k?.GetValue("NetCfgInstanceId") as string, id, StringComparison.OrdinalIgnoreCase)) continue;
                        physical = k?.GetValue("Characteristics") is int c && (c & 0x4) != 0;
                        break;
                    }
                    catch { /* "Properties" sub key: no access */ }
                }
            }
            catch { }
            PhysicalCache[id] = physical;
            return physical;
        }
    }

    // ── files ───────────────────────────────────────────────────────────────────────────

    private Episode? LoadEpisode()
    {
        try
        {
            return File.Exists(EpisodePath) ? JsonSerializer.Deserialize<Episode>(File.ReadAllText(EpisodePath)) : null;
        }
        catch { return null; }
    }

    private void SaveEpisode(Episode e)
    {
        try { File.WriteAllText(EpisodePath, JsonSerializer.Serialize(e)); } catch { }
    }

    /// <summary>Short history for the diagnostics report (newest 200 lines).</summary>
    private void Note(string line)
    {
        try
        {
            var all = File.Exists(LogPath) ? File.ReadAllLines(LogPath).ToList() : new List<string>();
            all.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}");
            if (all.Count > 200) all = all.GetRange(all.Count - 200, 200);
            File.WriteAllLines(LogPath, all);
        }
        catch { }
    }
}
