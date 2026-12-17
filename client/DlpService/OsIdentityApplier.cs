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

        // Rename-Computer takes only letters, digits and hyphens. Any other name (e.g. "6N-01(D)")
        // is set straight through Windows as the NetBIOS name, which is what Windows shows as the
        // computer name. Also the fallback when Rename-Computer refuses a name.
        string? renameErr = null;
        if (IsStandardName(want))
        {
            var (exit, stdout, stderr) = RunPowerShell(
                $"Rename-Computer -NewName '{EscapePs(want)}' -Force -ErrorAction Stop");
            if (exit != 0)
                renameErr = $"rename failed (exit {exit}): {Trim(stderr + " " + stdout)}";
        }
        if (renameErr != null || !IsStandardName(want))
        {
            var directErr = SetNameDirect(want, log);
            if (directErr != null)
                return renameErr ?? directErr;
        }

        log.LogWarning("OS identity: renamed {Old} → {New}; rebooting in 45 s", current, want);
        // Name only sticks after reboot. Give the sync a moment to report "applied".
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shutdown.exe"),
                Arguments = "/r /t 45 /c \"Alpha: computer name changed to " +
                            want.Replace("\"", "", StringComparison.Ordinal) + "\"",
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

    /// <summary>Letters, digits and hyphens, not all digits: a name Rename-Computer accepts.</summary>
    internal static bool IsStandardName(string name)
    {
        if (name.Length is 0 or > 63 || name[0] == '-' || name[^1] == '-')
            return false;
        var allDigits = true;
        foreach (var ch in name)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch == '-'))
                return false;
            if (!char.IsAsciiDigit(ch))
                allDigits = false;
        }
        return !allDigits;
    }

    /// <summary>The name without the characters a network (DNS) host name cannot hold.</summary>
    internal static string DnsSafeName(string name)
    {
        var s = new string(name.Where(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-').ToArray()).Trim('-');
        return IsStandardName(s) ? s : "";
    }

    // COMPUTER_NAME_FORMAT
    private const int ComputerNamePhysicalNetBIOS = 4;
    private const int ComputerNamePhysicalDnsHostname = 5;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetComputerNameExW(int nameType, string lpBuffer);

    /// <summary>
    /// Sets a name with special characters. The network (DNS) host name gets the name without
    /// them (best effort; setting it also resets the NetBIOS name, so it goes first), then the
    /// NetBIOS name gets the exact name. Both show after the restart. Returns null on success.
    /// </summary>
    private static string? SetNameDirect(string want, ILogger log)
    {
        if (want.Length > 15)
            return "a computer name with special characters can be at most 15 characters (Windows limit)";

        var dns = DnsSafeName(want);
        if (dns.Length > 0 && !SetComputerNameExW(ComputerNamePhysicalDnsHostname, dns))
            log.LogWarning("OS identity: network host name {Dns} not set (Windows error {Err})",
                dns, System.Runtime.InteropServices.Marshal.GetLastWin32Error());

        if (!SetComputerNameExW(ComputerNamePhysicalNetBIOS, want))
        {
            var err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            return $"Windows refused the computer name '{want}' (error {err})";
        }
        log.LogInformation("OS identity: computer name {Name} set directly (network host name {Dns})",
            want, dns.Length > 0 ? dns : "unchanged");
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
