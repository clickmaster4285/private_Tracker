using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace AlphaAITracker.Service;

/// <summary>
/// "Remove tracker" from the web (machine command <c>uninstall</c>). Runs in this LocalSystem
/// service, so it needs nobody at the PC and no removal code typed on the keyboard:
///
///   1. stop enforcing (<see cref="Active"/>) and write teardown.ok — the Inno uninstaller's gate;
///   2. undo every blocker this service applied: AppLocker, WDAC, network lockdown + web block,
///      USB / port blocks, delete-block ACLs, browser file-transfer policies, startup apps,
///      Switch user, logon hours, Face Gate auto sign-in, protected admin, and the Defender
///      settings the antivirus guard turned on (ASR rules, network protection, PUA, cloud level);
///   3. start a detached SYSTEM helper that stops this service, runs unins000.exe silently,
///      removes the Defender exclusions the antivirus guard added and the ProgramData folder.
///
/// Log: %ProgramData%\&lt;AppMutex&gt;-uninstall\uninstall.log (kept after removal).
/// </summary>
internal static class RemoteUninstall
{
    /// <summary>True once removal started: enforce loops must not re-apply anything.</summary>
    internal static volatile bool Active;

    internal static string WorkDir
    {
        get
        {
            var pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            return Path.Combine(pd, ServiceIdentity.DataFolderName + "-uninstall");
        }
    }

    /// <summary>Clears everything and spawns the uninstall helper. Returns an error or null.</summary>
    internal static string? Run(DlpConfig cfg, ILogger log)
    {
        if (!OperatingSystem.IsWindows()) return "Remote uninstall is Windows-only";
        Active = true;
        Directory.CreateDirectory(WorkDir);
        var logPath = Path.Combine(WorkDir, "uninstall.log");
        void Note(string msg)
        {
            log.LogWarning("Remote uninstall: {Msg}", msg);
            try { File.AppendAllText(logPath, $"[{DateTime.Now:o}] {msg}{Environment.NewLine}"); } catch { /* ignore */ }
        }

        Note("started from the web — clearing every policy");
        TeardownGate.MarkAuthorized(cfg.DataDir, "uninstall");

        void Step(string name, Func<string> action)
        {
            try { Note($"{name}: {action()}"); }
            catch (Exception ex) { Note($"{name}: FAILED {ex.Message}"); }
        }
        // First: the guard task must not bring the service back while it is being removed.
        Step("service_guard", ServiceGuardTask.Remove);
        Step("applocker", () => { var r = AppAllowEnforcer.Clear(); return $"changed={r.Changed} {r.Detail}"; });
        Step("wdac", () => { var r = WdacEnforcer.Clear(); return r.ToString(); });
        Step("network_lockdown", () => { var r = LockdownNetworkEnforcer.Clear(); return r.ToString(); });
        Step("wfp", () => { var r = WfpAppAwareEnforcer.Clear(); return r.ToString(); });
        Step("web_block", () => { var r = DomainBlockEnforcer.Clear(); return $"changed={r.Changed} {r.Detail}"; });
        Step("usb", () => { var r = UsbStorEnforcer.Apply(block: false); return $"changed={r.Changed} {r.Detail}"; });
        Step("ports", () => { var r = PortDeviceEnforcer.Clear(); return r.ToString(); });
        Step("delete_block", () => { var r = DeleteBlockAclEnforcer.Clear(); return $"changed={r.Changed} {r.Detail}"; });
        Step("file_transfer", () => { var r = FileTransferEnforcer.Clear(); return $"changed={r.Changed} {r.Detail}"; });
        Step("startup_apps", () => { var r = StartupAppEnforcer.Clear(); return $"changed={r.Changed} {r.Detail}"; });
        Step("switch_user", () => { var r = SessionGuardEnforcer.Clear(); return $"changed={r.Changed} {r.Detail}"; });
        Step("logon_hours", () => { var r = LogonHoursEnforcer.RestoreAll(); return $"changed={r.Changed} {r.Detail}"; });
        Step("face_gate", () => { FaceGate.Apply(false, [], log); return FaceGate.Status; });
        Step("protected_admin", () => MachineInventory.UnprotectAll());
        Step("defender", DefenderGuard.RestoreBaseline);
        Step("service_acl", () => { ServiceAclHardener.TryApplyOpen(log); return "opened"; });

        var appDir = Directory.GetParent(AppContext.BaseDirectory.TrimEnd('\\'))?.FullName ?? "";
        var uninstaller = string.IsNullOrEmpty(appDir) ? null :
            Directory.EnumerateFiles(appDir, "unins*.exe")
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (uninstaller is null)
        {
            Note($"no unins*.exe in '{appDir}' — policies are cleared, but the files must be removed by hand");
            return "Uninstaller (unins000.exe) not found in " + appDir;
        }

        var script = BuildHelperScript(uninstaller, logPath);
        var scriptPath = Path.Combine(WorkDir, "uninstall.ps1");
        File.WriteAllText(scriptPath, script, new UTF8Encoding(true));
        Note($"spawning SYSTEM helper → {uninstaller}");
        try
        {
            // Detached: the helper stops this service, so it must not be our child.
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c start \"\" /MIN powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex)
        {
            Note("helper spawn failed: " + ex.Message);
            return "Could not start the uninstaller: " + ex.Message;
        }
        return null;
    }

    private static string BuildHelperScript(string uninstaller, string logPath)
    {
        static string Q(string v) => "'" + v.Replace("'", "''") + "'";
        var product = ProductAvExclusions.Build();
        var paths = product.Paths.Concat(product.Processes).ToList();
        var asr = product.Paths.Concat(product.InstallerAsr).ToList();
        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), ServiceIdentity.DataFolderName);

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Continue'");
        sb.AppendLine($"$log = {Q(logPath)}");
        sb.AppendLine("function L([string]$m) { try { Add-Content -LiteralPath $log -Value (\"[{0}] {1}\" -f (Get-Date -Format o), $m) } catch {} }");
        sb.AppendLine("L 'helper started'");
        sb.AppendLine("Start-Sleep -Seconds 3");
        // Stop the service first so no worker re-applies a policy while files are removed.
        sb.AppendLine($"$svc = {Q(ServiceIdentity.ServiceName)}");
        sb.AppendLine("try { Stop-Service -Name $svc -Force -ErrorAction Stop; L 'service stopped' } catch { L ('stop service: ' + $_.Exception.Message) }");
        sb.AppendLine($"Get-Process -Name {Q(ServiceIdentity.ServiceName)},{Q(ServiceIdentity.ExecutableName)} -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("Start-Sleep -Seconds 2");
        sb.AppendLine($"$unins = {Q(uninstaller)}");
        sb.AppendLine("L ('running ' + $unins)");
        sb.AppendLine("try { $p = Start-Process -FilePath $unins -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -PassThru -Wait; L ('uninstaller exit ' + $p.ExitCode) } catch { L ('uninstaller failed: ' + $_.Exception.Message) }");
        // The uninstaller relaunches itself from a temp copy and returns at once: wait for the app folder to go.
        sb.AppendLine($"$app = {Q(Path.GetDirectoryName(uninstaller)!)}");
        sb.AppendLine("for ($i = 0; $i -lt 120 -and (Test-Path -LiteralPath (Join-Path $app 'unins000.dat')); $i++) { Start-Sleep -Seconds 1 }");
        sb.AppendLine("L ('app folder after uninstall: ' + $(if (Test-Path -LiteralPath $app) { 'still present' } else { 'removed' }))");
        // Defender: drop only the exclusions our antivirus guard added (Defender itself stays on).
        sb.AppendLine("$paths = @(" + string.Join(",", paths.Select(Q)) + ")");
        sb.AppendLine("$asr = @(" + string.Join(",", asr.Select(Q)) + ")");
        sb.AppendLine("foreach ($x in $paths) { try { Remove-MpPreference -ExclusionPath $x -ErrorAction SilentlyContinue; Remove-MpPreference -ExclusionProcess $x -ErrorAction SilentlyContinue } catch {} }");
        sb.AppendLine("foreach ($x in $asr) { try { Remove-MpPreference -AttackSurfaceReductionOnlyExclusions $x -ErrorAction SilentlyContinue } catch {} }");
        sb.AppendLine("L 'defender exclusions removed'");
        sb.AppendLine($"$data = {Q(dataDir)}");
        sb.AppendLine("try { Remove-Item -LiteralPath $data -Recurse -Force -ErrorAction Stop; L 'ProgramData folder removed' } catch { L ('ProgramData: ' + $_.Exception.Message) }");
        sb.AppendLine("L 'done'");
        return sb.ToString();
    }
}
