using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace AlphaAITracker.Service;

/// <summary>
/// Safety net that does not depend on this service: a Windows scheduled task (SYSTEM, every
/// 1 minute) that brings the service back when it is missing or stopped.
///
/// Why: on 2026-12-03 a PC was left with no running service after an update (the installer
/// deletes the service before copying files). With Face Gate on, the camera screen then could
/// not open any profile and the admin key did nothing — the PC was unusable until someone knew
/// the Shift trick. The guard re-creates / restarts the service within ~3 minutes instead.
///
/// It stays out of the way while: an update / install / uninstall runs (update_in_progress flag
/// younger than 30 min, or an Alpha setup / uninstaller process is running), and after an
/// authorised removal (teardown.ok). The script lives next to the service exe under Program
/// Files (only Administrators / SYSTEM can change it).
/// </summary>
internal static class ServiceGuardTask
{
    internal static string TaskName => ServiceIdentity.ServiceName + "-Guard";
    private static string ScriptPath => Path.Combine(AppContext.BaseDirectory, "service-guard.ps1");
    private static string SchTasks => Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    /// <summary>Write the script and register the task (once per service start; cheap when unchanged).</summary>
    internal static void Ensure(DlpConfig cfg, ILogger log)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var exe = Path.Combine(AppContext.BaseDirectory, ServiceIdentity.ServiceName + ".exe");
            if (!File.Exists(exe)) return; // dotnet run / dev: nothing to guard
            var script = BuildScript(exe, TeardownGate.PathIn(cfg.DataDir));
            var changed = !File.Exists(ScriptPath) || File.ReadAllText(ScriptPath) != script;
            if (changed) File.WriteAllText(ScriptPath, script, new UTF8Encoding(true));

            if (!changed && Run($"/Query /TN \"{TaskName}\"") == 0) return;
            var tr = $"powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \\\"{ScriptPath}\\\"";
            var rc = Run($"/Create /TN \"{TaskName}\" /TR \"{tr}\" /SC MINUTE /MO 1 /RU SYSTEM /RL HIGHEST /F");
            if (rc == 0) log.LogInformation("Service guard task ready ({Task}, every 1 min)", TaskName);
            else log.LogWarning("Service guard task could not be created (schtasks exit {Rc})", rc);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Service guard task setup failed");
        }
    }

    /// <summary>Remote uninstall / teardown: the guard must not bring the service back.</summary>
    internal static string Remove()
    {
        if (!OperatingSystem.IsWindows()) return "n/a";
        var rc = Run($"/Delete /TN \"{TaskName}\" /F");
        try { File.Delete(ScriptPath); } catch { /* ignore */ }
        return rc == 0 ? "removed" : $"schtasks exit {rc}";
    }

    private static int Run(string args)
    {
        using var p = Process.Start(new ProcessStartInfo(SchTasks, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch { /* ignore */ } return -1; }
        return p.ExitCode;
    }

    private static string BuildScript(string exe, string teardownPath)
    {
        static string Q(string v) => "'" + v.Replace("'", "''") + "'";
        var installer = ServiceIdentity.Get("WINDOWS_INSTALLER_NAME", "AlphaAITracker");
        var sb = new StringBuilder();
        sb.AppendLine("# Alpha AI Tracker service guard (written by the service; runs as SYSTEM every 1 min).");
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine($"$svc = {Q(ServiceIdentity.ServiceName)}");
        sb.AppendLine($"$display = {Q(ServiceIdentity.ServiceDisplayName)}");
        sb.AppendLine($"$exe = {Q(exe)}");
        sb.AppendLine($"$teardown = {Q(teardownPath)}");
        sb.AppendLine($"$inProgress = {Q(UpdatePaths.InProgressFlag)}");
        sb.AppendLine($"$log = {Q(Path.Combine(DlpDataPaths.UpdatesRoot, "service-guard.log"))}");
        sb.AppendLine($"$setupPattern = {Q(installer + "-Setup*")}");
        sb.AppendLine("function L([string]$m) { try { Add-Content -LiteralPath $log -Value (\"[{0}] {1}\" -f (Get-Date -Format o), $m) } catch {} }");
        // Never fight an authorised removal, a running update / install / uninstall.
        // Only a teardown.ok written by SYSTEM / Administrators counts (users can create files there).
        sb.AppendLine("function Authorized { if (-not (Test-Path -LiteralPath $teardown)) { return $false }; try { $o = (Get-Acl -LiteralPath $teardown).GetOwner([System.Security.Principal.SecurityIdentifier]).Value; return ($o -eq 'S-1-5-18' -or $o -eq 'S-1-5-32-544') } catch { return $false } }");
        sb.AppendLine("if (Authorized) { exit 0 }");
        sb.AppendLine("if (-not (Test-Path -LiteralPath $exe)) { exit 0 }");
        // An update counts as running only while its installer or apply script really runs: a helper that
        // died half-way (service stopped, flag left behind) used to keep the service down for 30 min.
        sb.AppendLine("function Busy { [bool](Get-Process -Name $setupPattern, 'unins*' -ErrorAction SilentlyContinue) -or [bool](Get-CimInstance Win32_Process -Filter \"Name='powershell.exe'\" | Where-Object { $_.CommandLine -like '*aat_update_apply*' }) }");
        sb.AppendLine("$flagAge = if (Test-Path -LiteralPath $inProgress) { ((Get-Date) - (Get-Item -LiteralPath $inProgress).LastWriteTime).TotalMinutes } else { 999 }");
        sb.AppendLine("if ($flagAge -lt 3) { exit 0 }");
        sb.AppendLine("if (Busy) { exit 0 }");
        sb.AppendLine("function State { $q = & sc.exe query $svc 2>$null | Out-String; if ($q -match '1060' -or $q -match 'does not exist') { 'MISSING' } elseif ($q -match 'RUNNING') { 'RUNNING' } elseif ($q -match 'PENDING') { 'PENDING' } else { 'STOPPED' } }");
        sb.AppendLine("$s = State");
        sb.AppendLine("if ($s -eq 'RUNNING' -or $s -eq 'PENDING') { exit 0 }");
        // Look again after 20 s: a stop/start in progress (restart, recovery action) is not an outage.
        sb.AppendLine("Start-Sleep -Seconds 20");
        sb.AppendLine("if (Busy) { exit 0 }");
        sb.AppendLine("if (Authorized) { exit 0 }");
        sb.AppendLine("$s = State");
        sb.AppendLine("if ($s -eq 'RUNNING' -or $s -eq 'PENDING') { exit 0 }");
        sb.AppendLine("if ($s -eq 'MISSING') {");
        sb.AppendLine("  L 'service missing - re-creating it'");
        sb.AppendLine("  New-Service -Name $svc -BinaryPathName ('\"' + $exe + '\"') -DisplayName $display -StartupType Automatic -ErrorAction SilentlyContinue | Out-Null");
        sb.AppendLine("  & sc.exe failure $svc reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null");
        sb.AppendLine("} else { L 'service stopped - starting it' }");
        sb.AppendLine("& sc.exe config $svc start= auto | Out-Null");
        sb.AppendLine("& sc.exe start $svc | Out-Null");
        sb.AppendLine("Start-Sleep -Seconds 10");
        sb.AppendLine("L ('service state now: ' + (State))");
        return sb.ToString();
    }
}
