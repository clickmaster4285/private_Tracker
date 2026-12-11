using System.Diagnostics;
using System.Text;
using System.Xml.Linq;

namespace AlphaAITracker.Service;

/// <summary>
/// Loads the AppLocker rule collections through Windows' MDM channel (the AppLocker CSP via
/// the WMI bridge, <c>root\cimv2\mdm\dmmap</c>), as LocalSystem.
///
/// Why: on Windows 11 Pro the policy written by <c>Set-AppLockerPolicy</c> (local / Group
/// Policy store) is accepted — event 8001, Get-AppLockerPolicy -Effective shows the rules,
/// Test-AppLockerPolicy says "DeniedByDefault" — but the kernel cache
/// (<c>System32\AppLocker\EXE.AppLocker</c>) stays empty and nothing is ever refused. Proven
/// on lab PC .240 (Win11 Pro 25H2): with the same rules loaded through this bridge Windows
/// wrote <c>System32\AppLocker\MDM\…\*.Policy</c> and refused starts at once (event 8004,
/// "blocked by your organization"); removing the instance removed the file and blocking
/// stopped at once.
///
/// One grouping (<see cref="Grouping"/>) holds EXE, MSI and StoreApps. Script stays local
/// only: Script enforcement through MDM would also cover Defender / driver helper scripts.
/// </summary>
internal static class AppLockerMdmBridge
{
    internal const string Grouping = "AlphaAI";
    private const string Namespace = @"root\cimv2\mdm\dmmap";
    private static readonly string ParentId =
        "./Vendor/MSFT/AppLocker/ApplicationLaunchRestrictions/" + Grouping;

    /// <summary>(WMI class, CSP node / InstanceID, RuleCollection Type in our XML).</summary>
    private static readonly (string Class, string InstanceId, string CollectionType)[] Collections =
    [
        ("MDM_AppLocker_ApplicationLaunchRestrictions01_EXE03", "EXE", "Exe"),
        ("MDM_AppLocker_MSI03", "MSI", "Msi"),
        ("MDM_AppLocker_ApplicationLaunchRestrictions01_StoreApps03", "StoreApps", "Appx"),
    ];

    /// <summary>Folder Windows writes MDM-delivered AppLocker policy files into.</summary>
    internal static string MdmPolicyDir =>
        Path.Combine(Environment.SystemDirectory, "AppLocker", "MDM");

    /// <summary>
    /// Push (create or update) every collection from the full AppLocker policy XML built by
    /// <see cref="AppAllowEnforcer"/>. Same rules, same SIDs — only the delivery differs.
    /// </summary>
    public static (bool Ok, string Detail) Push(string fullPolicyXml)
    {
        if (!OperatingSystem.IsWindows())
            return (false, "mdm_unsupported_os");
        XDocument doc;
        try
        {
            doc = XDocument.Parse(fullPolicyXml);
        }
        catch (Exception ex)
        {
            return (false, "mdm_bad_xml:" + ex.Message);
        }

        var dir = WorkDir();
        var lines = new StringBuilder();
        lines.Append("$ErrorActionPreference='Stop'; $ns='").Append(Namespace).Append("'; ")
             .Append("$pid0='").Append(ParentId).Append("'; $out=@(); ");
        foreach (var (cls, inst, type) in Collections)
        {
            var col = doc.Root?.Elements("RuleCollection")
                .FirstOrDefault(e => string.Equals((string?)e.Attribute("Type"), type, StringComparison.OrdinalIgnoreCase));
            var file = Path.Combine(dir, "mdm." + inst + ".xml");
            if (col is null || !col.HasElements
                || string.Equals((string?)col.Attribute("EnforcementMode"), "NotConfigured", StringComparison.OrdinalIgnoreCase))
            {
                // Nothing to enforce in this collection → make sure no stale instance stays.
                lines.Append(RemoveOne(cls, inst));
                continue;
            }
            try
            {
                // Write-through + flush: a hard power-off must not leave a zero-filled copy.
                var bytes = new UTF8Encoding(false).GetBytes(col.ToString(SaveOptions.DisableFormatting));
                using (var fs = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }
            }
            catch (Exception ex)
            {
                return (false, "mdm_write_failed:" + ex.Message);
            }
            var f = file.Replace("'", "''");
            lines.Append("try { ")
                 .Append("$p=[System.Net.WebUtility]::HtmlEncode([IO.File]::ReadAllText('").Append(f).Append("')); ")
                 .Append("$i=Get-CimInstance -Namespace $ns -ClassName ").Append(cls)
                 .Append(" -Filter \"ParentID='$pid0' and InstanceID='").Append(inst).Append("'\" -ErrorAction SilentlyContinue; ")
                 .Append("if ($i) { Set-CimInstance -CimInstance $i -Property @{Policy=$p} | Out-Null; $out+='").Append(inst).Append("=updated' } ")
                 .Append("else { New-CimInstance -Namespace $ns -ClassName ").Append(cls)
                 .Append(" -Property @{ParentID=$pid0;InstanceID='").Append(inst).Append("';Policy=$p} | Out-Null; $out+='")
                 .Append(inst).Append("=created' } ")
                 .Append("} catch { $out+='").Append(inst).Append("=failed:' + $_.Exception.Message } ");
        }
        lines.Append("$out -join ';'");

        var (exit, stdout, stderr) = RunPowerShell(lines.ToString());
        var detail = (stdout + " " + stderr).Trim();
        var ok = exit == 0
                 && detail.Contains("EXE=", StringComparison.Ordinal)
                 && !detail.Contains("EXE=failed", StringComparison.Ordinal);
        return (ok, "mdm:" + Truncate(detail.Replace("\r", "").Replace("\n", " "), 300));
    }

    /// <summary>Remove every collection this product put in the MDM channel.</summary>
    public static (bool Ok, string Detail) Remove()
    {
        if (!OperatingSystem.IsWindows())
            return (true, "mdm_unsupported_os");
        var sb = new StringBuilder();
        sb.Append("$ErrorActionPreference='Continue'; $ns='").Append(Namespace).Append("'; ")
          .Append("$pid0='").Append(ParentId).Append("'; $out=@(); ");
        foreach (var (cls, inst, _) in Collections)
            sb.Append(RemoveOne(cls, inst));
        // Script was never pushed by this build, but clear it in case an older test left one.
        sb.Append(RemoveOne("MDM_AppLocker_Script03", "Script"));
        sb.Append("$out -join ';'");
        var (exit, stdout, stderr) = RunPowerShell(sb.ToString());
        var detail = (stdout + " " + stderr).Trim();
        return (exit == 0 && !detail.Contains("=failed", StringComparison.Ordinal),
            "mdm_remove:" + Truncate(detail.Replace("\r", "").Replace("\n", " "), 200));
    }

    private static string RemoveOne(string cls, string inst) =>
        "try { $i=Get-CimInstance -Namespace $ns -ClassName " + cls +
        " -Filter \"ParentID='$pid0' and InstanceID='" + inst + "'\" -ErrorAction SilentlyContinue; " +
        "if ($i) { Remove-CimInstance -CimInstance $i; $out+='" + inst + "=removed' } } " +
        "catch { $out+='" + inst + "=failed:' + $_.Exception.Message } ";

    /// <summary>
    /// True when Windows has really taken an EXE policy from the MDM channel: a non-empty
    /// <c>*.Policy</c> file under System32\AppLocker\MDM. This is what the kernel enforces;
    /// the registry / Get-AppLockerPolicy view is not proof on Windows Pro.
    /// </summary>
    public static bool PolicyFilePresent()
    {
        try
        {
            var root = MdmPolicyDir;
            if (!Directory.Exists(root))
                return false;
            // Every push includes EXE, so any non-empty policy file there means the channel
            // took it (the folder layout under MDM\ is Windows' own and not relied on).
            // Windows names these files just "Policy" (…\AlphaAI\EXE\Policy), no extension.
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (HasContent(f))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// True when Windows holds an MDM AppLocker file that is all zero bytes. Seen on lab PC
    /// .240 after a hard power-off (Kernel-Power 41): the file Windows had just written was
    /// zero-filled, and AppLocker then refused everything — even LocalSystem services.
    /// The fix is to remove the instances and push them again (Windows rewrites the file).
    /// </summary>
    public static bool PolicyFilesCorrupt()
    {
        try
        {
            var root = MdmPolicyDir;
            if (!Directory.Exists(root))
                return false;
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                if (new FileInfo(f).Length > 0 && !HasContent(f))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Non-empty and not zero-filled (first 4 KB checked).</summary>
    private static bool HasContent(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[4096];
            var n = fs.Read(buf, 0, buf.Length);
            for (var i = 0; i < n; i++)
                if (buf[i] != 0) return true;
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Kernel evidence that the LOCAL / GP channel is enforced: the compiled cache
    /// <c>System32\AppLocker\EXE.AppLocker</c> holds rules (an empty cache is ~240 bytes).
    /// </summary>
    public static bool LocalExeCacheHasRules()
    {
        try
        {
            var f = new FileInfo(Path.Combine(Environment.SystemDirectory, "AppLocker", "EXE.AppLocker"));
            return f.Exists && f.Length > 1024;
        }
        catch
        {
            return false;
        }
    }

    private static string WorkDir()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ServiceIdentity.AppMutex,
            "dlp");
        try { Directory.CreateDirectory(dir); } catch { /* write reports the failure */ }
        return dir;
    }

    private static (int Exit, string StdOut, string StdErr) RunPowerShell(string command)
    {
        var psExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(psExe))
            psExe = "powershell.exe";
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = psExe,
                // -EncodedCommand: the script has quotes and $ in it; no quoting surprises.
                Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand "
                            + Convert.ToBase64String(Encoding.Unicode.GetBytes(command)),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            });
            if (proc is null)
                return (-1, "", "process_start_failed");
            var so = proc.StandardOutput.ReadToEndAsync();
            var se = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(120_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return (-1, so.IsCompleted ? so.Result : "", "timeout");
            }
            return (proc.ExitCode, so.Result, se.Result);
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
