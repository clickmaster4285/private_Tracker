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
        var (Note, logPath) = Begin(cfg, log, "started from the web — clearing every policy", "uninstall");
        ClearPolicies(log, Note, includeWallpaper: true);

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

    /// <summary>
    /// Uninstall started on the PC by a Windows administrator (Control Panel → the Inno
    /// uninstaller → client.exe --admin-uninstall → pipe "AdminUninstall"; the caller was checked
    /// by <see cref="AdminUninstall.CheckCaller"/>). Clears every policy and writes teardown.ok;
    /// the uninstaller then stops / deletes the service and removes the files itself.
    /// </summary>
    internal static void RunForLocalAdmin(DlpConfig cfg, ILogger log, string who)
    {
        if (!OperatingSystem.IsWindows()) return;
        var (note, _) = Begin(cfg, log, $"started on the PC by administrator {who} — clearing every policy", "admin_uninstall");
        ClearPolicies(log, note, includeWallpaper: true);
        // No helper runs afterwards on this path: drop the guard's Defender exclusions now
        // (the antivirus guard is idle while Active, so it cannot add them back).
        try { note("defender_exclusions: " + RemoveProductExclusions()); }
        catch (Exception ex) { note("defender_exclusions: FAILED " + ex.Message); }
        note("all policies cleared");
    }

    /// <summary>
    /// Removal code typed on the PC (pipe AuthorizeTeardown / ApplyTeardownGate → NamedPipeHost).
    /// Runs the SAME full step list as the web "Remove tracker" and admin uninstall — the pipe path
    /// used to keep its own shorter copy and skipped network lockdown (left "block all outgoing" on),
    /// WDAC, ports, Face Gate, the guard task, admin protection, auto sign-in and browser keys.
    /// The caller has already written teardown.ok.
    /// </summary>
    internal static void ClearForAuthorizedTeardown(ILogger log, string purpose)
    {
        if (!OperatingSystem.IsWindows()) return;
        Active = true; // workers stop re-applying while the policies are cleared
        void Note(string msg) => log.LogWarning("Teardown ({Purpose}): {Msg}", purpose, msg);
        ClearPolicies(log, Note, includeWallpaper: true);
        Note("all policies cleared");
    }

    private static (Action<string> Note, string LogPath) Begin(DlpConfig cfg, ILogger log, string first, string purpose)
    {
        Active = true;
        Directory.CreateDirectory(WorkDir);
        var logPath = Path.Combine(WorkDir, "uninstall.log");
        void Note(string msg)
        {
            log.LogWarning("Uninstall: {Msg}", msg);
            try { File.AppendAllText(logPath, $"[{DateTime.Now:o}] {msg}{Environment.NewLine}"); } catch { /* ignore */ }
        }
        Note(first);
        TeardownGate.MarkAuthorized(cfg.DataDir, purpose);
        return (Note, logPath);
    }

    /// <summary>Undo every blocker this service applied (both uninstall paths).</summary>
    /// <param name="includeWallpaper">true only for uninstall (the web wallpaper ends with the tracker).
    /// Deliberately no default: anything that reuses this for a pause must pass false — the wallpaper is
    /// never paused, and clearing it for uninstall stops it for the rest of this process.</param>
    private static void ClearPolicies(ILogger log, Action<string> Note, bool includeWallpaper)
    {
        void Step(string name, Func<string> action)
        {
            try { Note($"{name}: {action()}"); }
            catch (Exception ex) { Note($"{name}: FAILED {ex.Message}"); }
        }
        // First: the guard task must not bring the service back while it is being removed.
        Step("service_guard", ServiceGuardTask.Remove);
        // Network first: it is the slowest step and the one that matters most if anything is cut off.
        Step("network_lockdown", () => { var r = LockdownNetworkEnforcer.Clear(); return r.ToString(); });
        Step("applocker", () => { var r = AppAllowEnforcer.Clear(); return $"changed={r.Changed} {r.Detail}"; });
        Step("wdac", () => { var r = WdacEnforcer.Clear(); return r.ToString(); });
        Step("wfp", () => { var r = WfpAppAwareEnforcer.Clear(); return r.ToString(); });
        Step("web_block", () => { var r = DomainBlockEnforcer.Clear(); return $"changed={r.Changed} {r.Detail}"; });
        Step("usb", () => { var r = UsbStorEnforcer.Apply(block: false); return $"changed={r.Changed} {r.Detail}"; });
        Step("ports", () => { var r = PortDeviceEnforcer.Clear(); return r.ToString(); });
        Step("wifi", WifiGuard.Clear);
        Step("delete_block", () => { var r = DeleteBlockAclEnforcer.Clear(); return $"changed={r.Changed} {r.Detail}"; });
        Step("file_transfer", () => { var r = FileTransferEnforcer.Clear(); return $"changed={r.Changed} {r.Detail}"; });
        Step("startup_apps", () => { var r = StartupAppEnforcer.Clear(); return $"changed={r.Changed} {r.Detail}"; });
        Step("lock_shell", () => LockShellHardening.ClearAll(log));
        if (includeWallpaper)
            Step("wallpaper", () =>
            {
                var r = WallpaperEnforcer.Clear("uninstall", log);
                WallpaperEnforcer.LaunchSessionRefresh(log); // the signed-in desktop gets its own wallpaper back now
                return $"changed={r.Changed} {r.Detail}";
            });
        Step("switch_user", () => { var r = SessionGuardEnforcer.Clear(); return $"changed={r.Changed} {r.Detail}"; });
        Step("logon_hours", () => { var r = LogonHoursEnforcer.RestoreAll(); return $"changed={r.Changed} {r.Detail}"; });
        Step("face_gate", () => { FaceGate.Apply(false, [], log); return FaceGate.Status; });
        Step("protected_admin", () => MachineInventory.UnprotectAll());
        Step("defender", DefenderGuard.RestoreBaseline);
        Step("auto_signin", MachineInventory.RestoreAutoSignIn);
        Step("browser_policy_keys", MachineInventory.RemoveEmptyBrowserPolicyKeys);
        Step("service_acl", () => { ServiceAclHardener.TryApplyOpen(log); return "opened"; });
    }

    private static string RemoveProductExclusions()
    {
        if (!OperatingSystem.IsWindows()) return "n/a";
        var product = ProductAvExclusions.Build();
        var n = 0;
        void Try(string param, string value)
        {
            try { DefenderWmi.Remove(param, new[] { value }); n++; } catch { /* not present */ }
        }
        foreach (var x in product.Paths) { Try("ExclusionPath", x); Try("AttackSurfaceReductionOnlyExclusions", x); }
        foreach (var x in product.Processes) Try("ExclusionProcess", x);
        foreach (var x in product.InstallerAsr) Try("AttackSurfaceReductionOnlyExclusions", x);
        return $"{n} removal call(s)";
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
        // Safety net: Windows' default is "allow outbound". Alpha's lockdown set Block; make sure it
        // is not left behind (a cut-off clear once left a PC with no internet at all).
        sb.AppendLine("try { Set-NetFirewallProfile -Profile Domain,Private,Public -DefaultOutboundAction Allow -ErrorAction Stop; L 'firewall outbound: allow' } catch { L ('firewall outbound: ' + $_.Exception.Message) }");
        sb.AppendLine("try { Get-NetFirewallRule -DisplayName 'AlphaAI*','Block QUIC' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue; L 'leftover AlphaAI firewall rules removed' } catch {}");
        // PowerButtonGuard set "power button = turn display off" and "display never sleeps" on every
        // power plan; give the PC back Windows' desktop defaults (button shuts down, display 10/5 min).
        sb.AppendLine("try { foreach ($g in ((powercfg /list) | Select-String -Pattern '[0-9a-fA-F-]{36}' -AllMatches | ForEach-Object { $_.Matches[0].Value })) { powercfg /setacvalueindex $g SUB_BUTTONS PBUTTONACTION 3 | Out-Null; powercfg /setdcvalueindex $g SUB_BUTTONS PBUTTONACTION 3 | Out-Null; powercfg /setacvalueindex $g SUB_VIDEO VIDEOIDLE 600 | Out-Null; powercfg /setdcvalueindex $g SUB_VIDEO VIDEOIDLE 300 | Out-Null }; powercfg /setactive SCHEME_CURRENT | Out-Null; L 'power button and display sleep restored' } catch { L ('power settings: ' + $_.Exception.Message) }");
        // Safety net (signed-in accounts only): web wallpaper policy values left behind if the service
        // could not finish — Windows' own wallpaper settings come back for that account.
        sb.AppendLine($"$wp = {Q(DlpDataPaths.WallpaperRoot.TrimEnd('\\') + "\\")}");
        sb.AppendLine("try {");
        sb.AppendLine(@"  $def = Join-Path $env:WINDIR 'Web\Wallpaper\Windows\img0.jpg'; if (-not (Test-Path -LiteralPath $def)) { $def = '' }");
        sb.AppendLine(@"  Get-ChildItem -LiteralPath 'Registry::HKEY_USERS' -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -match '^S-1-(5-21|12-1)(-\d+){4}$' } | ForEach-Object {");
        sb.AppendLine(@"    $h = 'Registry::HKEY_USERS\' + $_.PSChildName");
        sb.AppendLine(@"    $p = (Get-ItemProperty -LiteralPath ($h + '\Software\Microsoft\Windows\CurrentVersion\Policies\System') -Name Wallpaper -ErrorAction SilentlyContinue).Wallpaper");
        sb.AppendLine(@"    if ($p -and $p.StartsWith($wp, [StringComparison]::OrdinalIgnoreCase)) {");
        sb.AppendLine(@"      Remove-ItemProperty -LiteralPath ($h + '\Software\Microsoft\Windows\CurrentVersion\Policies\System') -Name Wallpaper,WallpaperStyle -ErrorAction SilentlyContinue");
        sb.AppendLine(@"      Remove-ItemProperty -LiteralPath ($h + '\Software\Microsoft\Windows\CurrentVersion\Policies\ActiveDesktop') -Name NoChangingWallPaper -ErrorAction SilentlyContinue");
        sb.AppendLine(@"      L ('wallpaper policy removed for ' + $_.PSChildName)");
        sb.AppendLine(@"    }");
        sb.AppendLine(@"    $c = (Get-ItemProperty -LiteralPath ($h + '\Control Panel\Desktop') -Name Wallpaper -ErrorAction SilentlyContinue).Wallpaper");
        sb.AppendLine(@"    if ($c -and $c.StartsWith($wp, [StringComparison]::OrdinalIgnoreCase)) {");
        sb.AppendLine(@"      Set-ItemProperty -LiteralPath ($h + '\Control Panel\Desktop') -Name Wallpaper -Value $def -ErrorAction SilentlyContinue");
        sb.AppendLine(@"      L ('desktop wallpaper reset for ' + $_.PSChildName)");
        sb.AppendLine(@"    }");
        sb.AppendLine(@"  }");
        sb.AppendLine(@"} catch { L ('wallpaper safety net: ' + $_.Exception.Message) }");
        sb.AppendLine($"$data = {Q(dataDir)}");
        sb.AppendLine("try { Remove-Item -LiteralPath $data -Recurse -Force -ErrorAction Stop; L 'ProgramData folder removed' } catch { L ('ProgramData: ' + $_.Exception.Message) }");
        sb.AppendLine("L 'done'");
        return sb.ToString();
    }
}
