using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace AlphaAITracker.Service;

/// <summary>
/// Applies OS Deploy computer name + static IP after install (machine command
/// <c>apply_identity</c>). Mirrors SetupComplete.cmd: DHCP off on the matching NIC,
/// then Rename-Computer + scheduled reboot when the name changes.
/// </summary>
internal static class OsIdentityApplier
{
    internal sealed class Payload
    {
        public string Hostname { get; set; } = "";
        public string StaticIp { get; set; } = "";
        public int Prefix { get; set; } = 24;
        public string Gateway { get; set; } = "";
        public string[]? Dns { get; set; }
        public string Mac { get; set; } = "";
        /// <summary>True when the admin cleared the static IP — enable DHCP on the NIC.</summary>
        public bool ReleaseStatic { get; set; }
    }

    /// <summary>Parse the command secret JSON. Returns an error message or null.</summary>
    internal static string? TryParse(string? secret, out Payload payload)
    {
        payload = new Payload();
        if (string.IsNullOrWhiteSpace(secret))
            return "empty identity payload";
        try
        {
            var p = JsonSerializer.Deserialize<Payload>(secret, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });
            if (p is null)
                return "invalid identity payload";
            payload = p;
            payload.Hostname = (payload.Hostname ?? "").Trim().ToUpperInvariant();
            payload.StaticIp = (payload.StaticIp ?? "").Trim();
            payload.Gateway = (payload.Gateway ?? "").Trim();
            payload.Mac = (payload.Mac ?? "").Trim().ToUpperInvariant().Replace(':', '-');
            if (payload.Prefix <= 0 || payload.Prefix > 32)
                payload.Prefix = 24;
            return null;
        }
        catch (Exception ex)
        {
            return "identity JSON: " + ex.Message;
        }
    }

    /// <summary>Apply static IP / DHCP release and rename (if needed). Returns null on success.</summary>
    internal static string? Apply(Payload p, ILogger log)
    {
        if (!OperatingSystem.IsWindows())
            return "apply_identity is Windows-only";

        if (!string.IsNullOrEmpty(p.StaticIp))
        {
            if (string.IsNullOrEmpty(p.Mac))
                return "static IP needs the PC MAC";
            var ipErr = ApplyStaticIp(p, log);
            if (ipErr != null)
                return ipErr;
        }
        else if (p.ReleaseStatic)
        {
            if (string.IsNullOrEmpty(p.Mac))
                return "release static IP needs the PC MAC";
            var dhcpErr = ApplyDhcp(p, log);
            if (dhcpErr != null)
                return dhcpErr;
        }

        var want = p.Hostname;
        if (string.IsNullOrEmpty(want))
            return null;

        var current = Environment.MachineName;
        if (string.Equals(current, want, StringComparison.OrdinalIgnoreCase))
        {
            log.LogInformation("OS identity: hostname already {Name}", current);
            return null;
        }

        var (exit, stdout, stderr) = RunPowerShell(
            $"Rename-Computer -NewName '{EscapePs(want)}' -Force -ErrorAction Stop");
        if (exit != 0)
            return $"rename failed (exit {exit}): {Trim(stderr + " " + stdout)}";

        log.LogWarning("OS identity: renamed {Old} → {New}; rebooting in 45 s", current, want);
        // Name only sticks after reboot. Give the sync a moment to report "applied".
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shutdown.exe"),
                Arguments = "/r /t 45 /c \"Alpha: computer name changed to " + want + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex)
        {
            return "renamed, but reboot could not be scheduled: " + ex.Message;
        }
        return null;
    }

    private static string? ApplyStaticIp(Payload p, ILogger log)
    {
        // Match SetupComplete: Get-NetAdapter by MacAddress (xx-xx-… form).
        var dns = p.Dns is { Length: > 0 }
            ? "Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ServerAddresses @(" +
              string.Join(",", p.Dns.Select(d => "'" + EscapePs(d.Trim()) + "'")) + "); "
            : "Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ResetServerAddresses; ";

        var gw = string.IsNullOrEmpty(p.Gateway)
            ? ""
            : " -DefaultGateway '" + EscapePs(p.Gateway) + "'";

        var ps =
            "$a = Get-NetAdapter -Physical | Where-Object { $_.MacAddress -eq '" + EscapePs(p.Mac) +
            "' } | Select-Object -First 1; " +
            "if (-not $a) { throw 'adapter not found for MAC " + EscapePs(p.Mac) + "' }; " +
            "Set-NetIPInterface -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -Dhcp Disabled; " +
            "Get-NetIPAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue | " +
            "Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue; " +
            "Get-NetRoute -InterfaceIndex $a.ifIndex -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | " +
            "Remove-NetRoute -Confirm:$false -ErrorAction SilentlyContinue; " +
            "New-NetIPAddress -InterfaceIndex $a.ifIndex -IPAddress '" + EscapePs(p.StaticIp) +
            "' -PrefixLength " + p.Prefix + gw + " | Out-Null; " +
            dns +
            "exit 0";

        var (exit, stdout, stderr) = RunPowerShell(ps);
        if (exit != 0)
            return $"static IP failed (exit {exit}): {Trim(stderr + " " + stdout)}";
        log.LogInformation("OS identity: static IP {Ip}/{Prefix} on {Mac}", p.StaticIp, p.Prefix, p.Mac);
        return null;
    }

    /// <summary>Remove static addresses on the NIC and turn DHCP back on (IPv4 + DNS).</summary>
    private static string? ApplyDhcp(Payload p, ILogger log)
    {
        var ps =
            "$a = Get-NetAdapter -Physical | Where-Object { $_.MacAddress -eq '" + EscapePs(p.Mac) +
            "' } | Select-Object -First 1; " +
            "if (-not $a) { throw 'adapter not found for MAC " + EscapePs(p.Mac) + "' }; " +
            "Get-NetIPAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue | " +
            "Where-Object { $_.PrefixOrigin -eq 'Manual' } | " +
            "Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue; " +
            "Get-NetRoute -InterfaceIndex $a.ifIndex -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | " +
            "Where-Object { $_.Protocol -eq 'NetMgmt' } | " +
            "Remove-NetRoute -Confirm:$false -ErrorAction SilentlyContinue; " +
            "Set-NetIPInterface -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -Dhcp Enabled; " +
            "Set-DnsClientServerAddress -InterfaceIndex $a.ifIndex -ResetServerAddresses; " +
            "try { ipconfig /renew $a.Name | Out-Null } catch {}; " +
            "exit 0";

        var (exit, stdout, stderr) = RunPowerShell(ps);
        if (exit != 0)
            return $"DHCP restore failed (exit {exit}): {Trim(stderr + " " + stdout)}";
        log.LogInformation("OS identity: DHCP enabled on {Mac}", p.Mac);
        return null;
    }

    private static (int Exit, string StdOut, string StdErr) RunPowerShell(string command)
    {
        var psExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(psExe))
            psExe = "powershell.exe";
        var psi = new ProcessStartInfo
        {
            FileName = psExe,
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" +
                        command.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi);
        if (proc is null)
            return (-1, "", "process_start_failed");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        if (!proc.WaitForExit(120_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            return (-1, stdout, "timeout");
        }
        return (proc.ExitCode, stdout, stderr);
    }

    private static string EscapePs(string s) => s.Replace("'", "''", StringComparison.Ordinal);

    private static string Trim(string s)
    {
        s = s.Trim();
        return s.Length <= 240 ? s : s[..240];
    }
}
