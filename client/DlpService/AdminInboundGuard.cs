using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace AlphaAITracker.Service;

/// <summary>
/// Lets the Alpha server and the management network reach the PC for discovery and deployment
/// (Net Deploy scan, remote install, Remote Desktop) while every other inbound connection stays
/// blocked. The lockdown turns the Windows firewall on for every profile with inbound = block, and on
/// a new / "Public" network Windows' own ping and file-sharing rules are off, so the PC was invisible.
///
/// Rules (inbound, allow, all profiles), only from the server IP and <c>ALPHA_ADMIN_INBOUND_FROM</c>
/// (comma-separated IPs / CIDRs; "off" removes the rules):
///   ICMPv4 echo (ping), TCP 135 / 445 / 3389 / 5985, UDP 137.
/// Rule names start with <see cref="Prefix"/>: outside the AlphaAI-DLP-* namespace the lockdown
/// enforcers prune, and inside the AlphaAI* cleanup that uninstall runs. Re-checked every 10 minutes.
/// </summary>
internal static class AdminInboundGuard
{
    internal const string Prefix = "AlphaAI-ADMIN-IN-";
    private static readonly (string Name, string Spec)[] Rules =
    [
        (Prefix + "PING", "protocol=icmpv4:8,any"),
        (Prefix + "TCP", "protocol=tcp localport=135,445,3389,5985"),
        (Prefix + "NBNS", "protocol=udp localport=137"),
    ];

    private static ILogger? _log;
    private static int _started;
    private static string _applied = "";

    internal static void Start(ILogger log)
    {
        if (!OperatingSystem.IsWindows() || Interlocked.Exchange(ref _started, 1) == 1) return;
        _log = log;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20));
            while (true)
            {
                try { Apply(); }
                catch (Exception ex) { _log?.LogDebug(ex, "Admin inbound rules failed"); }
                await Task.Delay(TimeSpan.FromMinutes(10));
            }
        });
    }

    private static void Apply()
    {
        var raw = (Environment.GetEnvironmentVariable("ALPHA_ADMIN_INBOUND_FROM") ?? "").Trim();
        if (raw.Equals("off", StringComparison.OrdinalIgnoreCase) || raw.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            if (_applied != "off")
            {
                foreach (var (name, _) in Rules) DomainBlockEnforcer.RunNetsh($"advfirewall firewall delete rule name=\"{name}\"");
                _applied = "off";
                _log?.LogInformation("Admin inbound rules removed (ALPHA_ADMIN_INBOUND_FROM=off)");
            }
            return;
        }

        var sources = RemoteSources(raw, Environment.GetEnvironmentVariable("ALPHA_SERVER_URL"));
        if (sources.Count == 0) return;
        var remote = string.Join(",", sources);

        // Same sources as last time and every rule still there: nothing to do.
        if (_applied == remote && Rules.All(r => DomainBlockEnforcer.RunNetsh($"advfirewall firewall show rule name=\"{r.Name}\"").Ok))
            return;

        foreach (var (name, spec) in Rules)
        {
            DomainBlockEnforcer.RunNetsh($"advfirewall firewall delete rule name=\"{name}\"");
            var (ok, output) = DomainBlockEnforcer.RunNetsh(
                $"advfirewall firewall add rule name=\"{name}\" dir=in action=allow {spec} remoteip={remote} profile=any enable=yes");
            if (!ok) { _log?.LogWarning("Admin inbound rule {Name} failed: {Output}", name, output); return; }
        }
        _applied = remote;
        _log?.LogInformation("Admin inbound rules set (ping, 135/445/3389/5985, UDP 137) from {Remote}", remote);
    }

    /// <summary>Server IP (from the server URL, when it is an IPv4 literal) plus each valid IPv4 / CIDR
    /// in <paramref name="configured"/>. Anything else is ignored so nothing odd reaches netsh.</summary>
    internal static List<string> RemoteSources(string configured, string? serverUrl)
    {
        var list = new List<string>();
        if (Uri.TryCreate(serverUrl ?? "", UriKind.Absolute, out var u) &&
            IPAddress.TryParse(u.Host, out var sip) && sip.AddressFamily == AddressFamily.InterNetwork)
            list.Add(sip.ToString());
        foreach (var tok in configured.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok.Contains('/'))
            {
                if (IPNetwork.TryParse(tok, out var net) && net.BaseAddress.AddressFamily == AddressFamily.InterNetwork
                    && net.PrefixLength >= 8)
                    list.Add(net.ToString());
            }
            else if (IPAddress.TryParse(tok, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                list.Add(ip.ToString());
        }
        return list.Distinct(StringComparer.Ordinal).ToList();
    }
}
