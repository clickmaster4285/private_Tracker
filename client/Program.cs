using System.Diagnostics;
using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using client;
using client.Configuration;
using client.Core;
using client.Core.Abstractions;
using client.Core.BrowserAccessibility;
using client.Core.DesktopEventBus;
using client.Services;
using client.Services.Watchers;
using client.Storage;
using client.ViewModels;

// ─── CLI modes (checked before anything else) ───
if (args.Contains("--encrypt-config"))
{
    // Build-time encryption: .env → config.enc using transport key
    // Usage: dotnet run --project client -- --encrypt-config [input] [output]
    var inputPath = args.ElementAtOrDefault(1) ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".env");
    var outputPath = args.ElementAtOrDefault(2) ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.enc");

    if (!File.Exists(inputPath))
    {
        Console.Error.WriteLine($"Error: .env not found at {inputPath}");
        return;
    }

    Console.WriteLine($"Encrypting {inputPath} → {outputPath} (AES-256-GCM)...");
    EnvLoader.EncryptToFile(inputPath, outputPath);
    Console.WriteLine($"Done: {new FileInfo(outputPath).Length} bytes written.");
    return;
}

// Headless diagnostic: load config exactly like a normal launch, then print the
// resolved values. Use this to verify which server URL / settings an INSTALLED
// build actually uses (plain `dotnet run` always reads .env, so it can't show
// what config.enc will load). EnvLoader prints the config source it picked, too.
if (args.Contains("--print-config"))
{
    EnvLoader.Load();
    var cfg = AppConfig.FromEnv();
    Console.WriteLine($"ServerUrl={cfg.ServerUrl}");
    Console.WriteLine($"BrowserTrackingEnabled={cfg.BrowserTrackingEnabled}");
    Console.WriteLine($"BrowserAccessibilityPollSec={cfg.BrowserAccessibilityPollSec}");
    Console.WriteLine($"BrowserJourneyIdleMinutes={cfg.BrowserJourneyIdleMinutes}");
    Console.WriteLine($"BrowserCaptureIncognito={cfg.BrowserCaptureIncognito}");
    Console.WriteLine($"BrowserHistoryEnabled={cfg.BrowserHistoryEnabled}");
    Console.WriteLine($"BrowserHistoryPollSec={cfg.BrowserHistoryPollSec}");
    Console.WriteLine($"FileJourneyEnabled={cfg.FileJourneyEnabled}");
    Console.WriteLine($"DbPath={cfg.DbPath}");
    Console.WriteLine($"ApiKeySet={!string.IsNullOrEmpty(cfg.ApiKey)}");
    Console.WriteLine($"SyncIntervalSec={cfg.SyncIntervalSec}");
    Console.WriteLine($"SyncMaxRows={cfg.SyncMaxRows}");
    Console.WriteLine($"SyncMaxBytes={cfg.SyncMaxBytes}");
    Console.WriteLine($"SyncCompression={cfg.SyncCompression}");
    Console.WriteLine($"SyncRetentionHours={cfg.SyncRetentionHours}");
    Console.WriteLine($"TaEnabled={cfg.TaEnabled}");
    Console.WriteLine($"IdleThresholdSeconds={cfg.IdleThresholdSeconds}");
    Console.WriteLine($"IdleAwayThresholdSeconds={cfg.IdleAwayThresholdSeconds}");
    Console.WriteLine($"IdlePollSeconds={cfg.IdlePollSeconds}");
    Console.WriteLine($"LockHysteresisSeconds={cfg.LockHysteresisSeconds}");
    Console.WriteLine($"EventAggregationWindowSec={cfg.EventAggregationWindowSec}");
    Console.WriteLine($"TaMaxLocalRows={cfg.TaMaxLocalRows}");
    Console.WriteLine($"TimeDateWarnEnabled={cfg.TimeDateWarnEnabled}");
    Console.WriteLine($"TimeDateCheckHours={cfg.TimeDateCheckHours}");
    Console.WriteLine($"TimeDateSkewSec={cfg.TimeDateSkewSec}");
    Console.WriteLine($"TimeDateCooldownHours={cfg.TimeDateCooldownHours}");
    Console.WriteLine($"FaceVerifyEnabled={cfg.FaceVerifyEnabled}");
    Console.WriteLine($"FaceMatchThreshold={cfg.FaceMatchThreshold}");
    Console.WriteLine($"FaceVerifyKillApps={cfg.FaceVerifyKillApps}");
    Console.WriteLine($"FaceOrtThreads={cfg.FaceOrtThreads}");
    Console.WriteLine($"FaceVerifyLoopMs={cfg.FaceVerifyLoopMs}");
    Console.WriteLine($"FacePreviewFps={cfg.FacePreviewFps}");
    Console.WriteLine($"LocationEnabled={cfg.LocationEnabled}");
    Console.WriteLine($"LocationIpFallback={cfg.LocationIpFallback}");
    Console.WriteLine($"LocationPollSec={cfg.LocationPollSec}");
    Console.WriteLine($"StreamEnabled={cfg.StreamEnabled}");
    Console.WriteLine($"StreamFps={cfg.StreamFps}");
    Console.WriteLine($"StreamMaxWidth={cfg.StreamMaxWidth}");
    Console.WriteLine($"StreamMaxBitrateKbps={cfg.StreamMaxBitrateKbps}");
    Console.WriteLine($"StreamKeyframeIntervalSec={cfg.StreamKeyframeIntervalSec}");
    Console.WriteLine($"StreamMinUplinkKbps={cfg.StreamMinUplinkKbps}");
    Console.WriteLine($"StreamVp8LagFrames={cfg.StreamVp8LagFrames}");
    Console.WriteLine($"StreamDebugSendDelayMs={cfg.StreamDebugSendDelayMs}");
    Console.WriteLine($"ScreenshotEnabled={cfg.ScreenshotEnabled}");
    Console.WriteLine($"ScreenshotIntervalSec={cfg.ScreenshotIntervalSec}");
    Console.WriteLine($"ScreenshotMaxWidth={cfg.ScreenshotMaxWidth}");
    Console.WriteLine($"ScreenshotWebpQuality={cfg.ScreenshotWebpQuality}");
    Console.WriteLine($"WsEnabled={cfg.WsEnabled}");
    Console.WriteLine($"WsPingSec={cfg.WsPingSec}");
    Console.WriteLine($"WsReconnectBaseSec={cfg.WsReconnectBaseSec}");
    return;
}

// Headless ScreenGuard check on still images (parity with the Python handover).
if (args.Contains("--screenguard-identity"))
{
    EnvLoader.Load();
    Environment.Exit(client.Services.ScreenGuard.ScreenGuardCli.RunIdentity(args));
}
if (args.Contains("--accel-probe"))
{
    Environment.Exit(client.Services.ScreenGuard.ScreenGuardCli.RunAccelProbe(args));
}
if (args.Contains("--screenguard-facebench"))
{
    Environment.Exit(client.Services.ScreenGuard.ScreenGuardCli.RunFaceBench(args));
}
if (args.Contains("--screenguard-analyze"))
{
    EnvLoader.Load();
    Environment.Exit(client.Services.ScreenGuard.ScreenGuardCli.Run(args));
}

// Headless Linux capture smoke: portal ScreenCast → framed BGRA. Exits 0 after
// N frames (default 15) or 1 on timeout/error. Wayland may show a Share dialog
// once; restore token is persisted under ~/.local/share/alpha-ai-tracker/.
if (args.Contains("--smoke-linux-capture"))
{
    if (!OperatingSystem.IsLinux())
    {
        Console.Error.WriteLine("smoke-linux-capture: Linux only");
        Environment.Exit(2);
    }
    EnvLoader.Load();
    var cfg = AppConfig.FromEnv();
    using var loggerFactory = LoggerFactory.Create(b => b.AddConsole().SetMinimumLevel(LogLevel.Information));
    var logger = loggerFactory.CreateLogger("smoke-linux-capture");
    var monitors = client.Services.Streaming.LinuxScreenCapturer.EnumerateMonitors(logger);
    Console.WriteLine($"monitors={monitors.Count}");
    foreach (var m in monitors)
        Console.WriteLine($"  [{m.Index}] {m.Name} {m.Width}x{m.Height} primary={m.IsPrimary}");

    using var capturer = new client.Services.Streaming.LinuxScreenCapturer(cfg, logger);
    capturer.SetSelectedMonitor(0);
    capturer.SetMaxWidth(Math.Min(640, cfg.StreamMaxWidth));
    capturer.Start();
    var want = 15;
    var got = 0;
    var deadline = DateTime.UtcNow.AddSeconds(45);
    while (got < want && DateTime.UtcNow < deadline)
    {
        if (capturer.TryDequeueLatest(out var frame) && frame is not null)
        {
            got++;
            Console.WriteLine($"frame#{got} {frame.Width}x{frame.Height} bytes={frame.Bgra.Length}");
        }
        else
            Thread.Sleep(50);
    }
    capturer.Stop();
    if (got < want)
    {
        Console.Error.WriteLine($"FAIL frames={got}/{want} err={capturer.LastError}");
        Environment.Exit(1);
    }
    Console.WriteLine($"OK frames={got}");
    Environment.Exit(0);
}

// Headless: verify uplink bitrate ladder math (no GUI / no network required).
if (args.Contains("--self-test-stream-ladder"))
{
    var failed = 0;
    void Expect(int uplink, int max, uint want, string label)
    {
        var got = NetProbeService.SelectBitrateKbps(uplink, max);
        if (got != want)
        {
            Console.Error.WriteLine($"FAIL {label}: uplink={uplink} max={max} → {got} (want {want})");
            failed++;
        }
        else
        {
            Console.WriteLine($"OK   {label}: uplink={uplink} → {got} kbps");
        }
    }

    // budget = uplink * 0.7; tiers 15k→12k, 8k→6k, 4k→3k, 2.5k→1.5k, 1.5k→1k, else 500
    Expect(25000, 12000, 12000, "fat-link capped at max");
    Expect(12000, 12000, 6000, "12 Mbps uplink → 6k tier");
    Expect(6000, 12000, 3000, "6 Mbps uplink → 3k tier");
    Expect(4000, 12000, 1500, "4 Mbps uplink → 1.5k tier");
    Expect(2000, 12000, 500, "2 Mbps uplink → 500 floor (thin)");
    Expect(1000, 12000, 500, "1 Mbps uplink → 500 floor");
    Expect(8000, 1000, 1000, "tier clamped by maxBitrate");

    if (failed > 0)
    {
        Console.Error.WriteLine($"stream ladder self-test: {failed} failure(s)");
        Environment.ExitCode = 1;
        return;
    }
    Console.WriteLine("stream ladder self-test: PASS");
    return;
}

// ─── CLI vs GUI console ownership (must be before EnvLoader noise) ───
// OutputType=Exe so PowerShell waits on `--protected-uninstall` / `--remove-account`.
// Every other launch frees the console so tracking/GUI has no black flash window.
var isRemoveAccount = args.Contains("--remove-account");
var isProtectedUninstall = args.Contains("--protected-uninstall");
var isTeardownCleanupElevated = args.Contains("--teardown-cleanup-elevated");
string? protectedUninstallCode = null;
// --code: required for protected-uninstall; optional/ignored for plain --remove-account.
if (isProtectedUninstall || isRemoveAccount)
{
    for (var i = 0; i < args.Length; i++)
    {
        if (string.Equals(args[i], "--code", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
        {
            protectedUninstallCode = ProtectedUninstallService.NormalizeCode(args[i + 1]);
            break;
        }
        if (args[i].StartsWith("--code=", StringComparison.OrdinalIgnoreCase))
        {
            protectedUninstallCode = ProtectedUninstallService.NormalizeCode(args[i]["--code=".Length..]);
            break;
        }
    }
}

// Control Panel uninstall (run by the Inno uninstaller): the DLP service checks that an
// administrator is uninstalling and clears every policy. Exit 0 = allowed.
// Before the VC++ / native checks: nothing here may block or prompt during uninstall.
if (args.Contains("--admin-uninstall"))
{
    Environment.ExitCode = await client.Services.AdminUninstallCli.RunAsync(checkOnly: args.Contains("--check-only"));
    return;
}

// Desktop wallpaper set on the web: started by the DLP service as the signed-in user right after it
// changed this account's wallpaper values — repaints the desktop now. Before the VC++ / native
// checks and the GUI: nothing here may block or prompt.
if (args.Contains("--wallpaper-apply"))
{
    Environment.ExitCode = client.Services.WallpaperApplyCli.Run();
    return;
}

var isCliConsoleMode = isProtectedUninstall || isRemoveAccount || isTeardownCleanupElevated
    || args.Contains("--print-config")
    || args.Contains("--encrypt-config");
if (OperatingSystem.IsWindows())
{
    if (isCliConsoleMode || isProtectedUninstall || isRemoveAccount || isTeardownCleanupElevated)
        client.Services.CliConsole.Ensure();
    else
        client.Services.CliConsole.DetachForGui();
}

EnvLoader.Load();

// Windows: require system VC++ 2015–2022 BEFORE any native CRT load (ORT / vpxmd).
// If missing, stop startup and force-install from {app}\redist\vc_redist.*.exe (UAC).
if (OperatingSystem.IsWindows())
{
    var allowVcUi = !isCliConsoleMode;
    if (!client.Services.VcRedistBootstrap.EnsureInstalledOrExit(allowVcUi))
    {
        Environment.ExitCode = 40;
        return;
    }
}

// Live-stream VP8 (Windows): resolve vpxmd.dll from the install dir and preload
// app-local VCRUNTIME140 before any encode path runs.
if (OperatingSystem.IsWindows())
    client.Services.Streaming.VpxNativeBootstrap.EnsureWindows();

// Elevated-only hosts/USB/DLP cleanup after unelevated protected-uninstall wrote teardown.ok.
// Spawned via UAC (runas) from WindowsTeardownCleanup.TryElevateCleanupViaUac.
if (isTeardownCleanupElevated)
{
    if (!OperatingSystem.IsWindows())
    {
        Console.Error.WriteLine("teardown-cleanup-elevated is Windows-only");
        Environment.ExitCode = 1;
        return;
    }

    if (!File.Exists(ProtectedUninstallService.TeardownOkPath))
    {
        Console.Error.WriteLine("teardown-cleanup-elevated refused — teardown.ok missing");
        Environment.ExitCode = 1;
        return;
    }

    Console.WriteLine("Elevated teardown cleanup (hosts + USBSTOR + DLP service)...");
    var cleanup = WindowsTeardownCleanup.RestoreUsbAndRemoveDlpService();
    foreach (var s in cleanup.Steps)
        Console.WriteLine("  · " + s);
    Console.WriteLine(
        $"usb={cleanup.UsbRestored} hostsCleared={cleanup.HostsCleared} " +
        $"dlpGone={cleanup.ServiceGone} summary={cleanup.Summary}");
    Environment.ExitCode = (cleanup.UsbRestored && cleanup.HostsCleared && cleanup.ServiceGone) ? 0 : 2;
    return;
}

// Legacy --celebrate-update: no UI — exit immediately (flag kept so old helpers no-op).
if (args.Contains("--celebrate-update") && !args.Contains("--background"))
    return;

// Dedicated clock/timezone warning UI (spawned by TimeDateWarningWorker).
// Sibling mutex; no tracker host / SQLite collectors.
if (args.Contains("--timedatewarning") && !args.Contains("--background"))
{
    client.Services.CliConsole.DetachForGui();
    if (SingleInstanceService.TryAcquire(
            client.Services.TimeDateWarning.TimeDateWarningState.MutexName, out var warnMutex)
        != SingleInstanceService.Acquire.Acquired || warnMutex == null)
    {
        try { warnMutex?.Dispose(); } catch { /* ignore */ }
        return;
    }

    try
    {
        EnvLoader.Load();
        App.TimeDateWarningMode = true;
        App.AllowShutdown = true;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }
    finally
    {
        try { warnMutex.ReleaseMutex(); } catch { /* ignore */ }
        try { warnMutex.Dispose(); } catch { /* ignore */ }
    }
    return;
}

// Managed launcher — branded loader for allowlisted shortcuts only.
// Direct EXE / CLI / scheduled launches stay under WDAC/AppLocker (native Windows denial).
if (args.Contains("--managed-launch") && !args.Contains("--background"))
{
    client.Services.CliConsole.DetachForGui();
    if (!OperatingSystem.IsWindows())
        return;
    string? launchId = null;
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] == "--managed-launch" && i + 1 < args.Length && !args[i + 1].StartsWith('-'))
        {
            launchId = args[i + 1];
            break;
        }
    }
    client.Services.ManagedLauncher.ManagedLauncherHost.Run(launchId);
    return;
}

// Windows face soft-locker (spawned after login / session restore).
// Sibling mutex; no tracker host; WinForms UI (not Avalonia). Soft-lock ≠ Winlogon.
// ScreenGuard capture lock window (launched by the tracker; closes only after an admin unlock).
if (args.Contains("--screenguard-lock"))
{
    client.Services.CliConsole.DetachForGui();
    if (!OperatingSystem.IsWindows())
        return;
    if (SingleInstanceService.TryAcquire(client.Services.ScreenGuard.ScreenGuardLock.MutexName, out var sgLockMutex)
        != SingleInstanceService.Acquire.Acquired || sgLockMutex == null)
    {
        try { sgLockMutex?.Dispose(); } catch { /* ignore */ }
        return;
    }
    try
    {
        // Standby: started by the tracker in advance, fully loaded and hidden. Waits for a lock and
        // shows the warning at once (a cold start of client.exe took seconds). Exits with the tracker.
        if (args.Contains("--standby"))
        {
#if FACE_WINFORMS_LOCKER
            client.Services.ScreenGuard.WinForms.ScreenGuardLockHost.Warmup();
#endif
            var parentArg = args.FirstOrDefault(a => a.StartsWith("--standby-parent=", StringComparison.Ordinal));
            System.Diagnostics.Process? parent = null;
            if (parentArg != null && int.TryParse(parentArg["--standby-parent=".Length..], out var ppid))
            {
                try { parent = System.Diagnostics.Process.GetProcessById(ppid); } catch { parent = null; }
            }
            while (!client.Services.ScreenGuard.ScreenGuardLock.IsLocked
                   && !client.Services.ScreenGuard.ScreenGuardLock.HasUnlockMessage)
            {
                if (parent is null || parent.HasExited) return; // tracker gone: it starts a new standby
                Thread.Sleep(100);
            }
        }
        if (client.Services.ScreenGuard.ScreenGuardLock.IsLocked || client.Services.ScreenGuard.ScreenGuardLock.HasUnlockMessage)
        {
#if FACE_WINFORMS_LOCKER
            client.Services.ScreenGuard.WinForms.ScreenGuardLockHost.Run();
#endif
        }
    }
    finally
    {
        try { sgLockMutex.Dispose(); } catch { /* ignore */ }
    }
    return;
}

// On-screen watermark: a faint, click-through overlay (officer / seat / time) across every
// monitor, so a photo of a screen identifies who leaked it. Spawned by the tracker while an
// officer is signed in; exits when the tracker (parent) exits.
if (args.Contains("--watermark"))
{
    client.Services.CliConsole.DetachForGui();
    if (!OperatingSystem.IsWindows())
        return;
    string ArgVal(string key) =>
        args.FirstOrDefault(a => a.StartsWith(key, StringComparison.Ordinal))?[key.Length..] ?? "";
    var wmOfficer = ArgVal("--officer=");
    var wmSeat = ArgVal("--seat=");
    var wmPc = ArgVal("--pc=");
    var wmParent = int.TryParse(ArgVal("--parent="), out var wpp) ? wpp : 0;
#if FACE_WINFORMS_LOCKER
    client.Services.Watermark.WatermarkOverlay.Run(wmOfficer, wmSeat, wmPc, wmParent);
#endif
    return;
}

// Review tool: paint every lock screen with its real texts into PNG files. Locks nothing.
//   client.exe --lock-preview <folder> [width height]
if (args.Contains("--lock-preview"))
{
#if FACE_WINFORMS_LOCKER
    if (OperatingSystem.IsWindows())
    {
        var pi = Array.IndexOf(args, "--lock-preview");
        var folder = pi + 1 < args.Length ? args[pi + 1] : "lock-preview";
        var pw = pi + 3 < args.Length && int.TryParse(args[pi + 2], out var w0) ? w0 : 1672;
        var ph = pi + 3 < args.Length && int.TryParse(args[pi + 3], out var h0) ? h0 : 941;
        var count = client.Services.FaceVerify.WinForms.LockScreenPreview.Run(folder, pw, ph);
        Console.WriteLine($"{count} lock screens written to {Path.GetFullPath(folder)}");
    }
#endif
    return;
}

// Vision host (LocalSystem, Session 0, started by the DLP service): owns the webcam from boot and
// shares its picture machine-wide (stage A of the 0-second sign-in redesign; pilot only).
if (args.Contains("--vision-host"))
{
    if (!OperatingSystem.IsWindows())
        return;
    EnvLoader.Load();
    var parentArg = args.FirstOrDefault(a => a.StartsWith("--parent=", StringComparison.Ordinal));
    var parentPid = int.TryParse(parentArg?["--parent=".Length..], out var pp) ? pp : 0;
    Environment.ExitCode = client.Services.VisionHost.VisionHostRunner.Run(parentPid);
    return;
}

// Face Gate screen: the only program of the hidden AlphaGate account (its Windows shell).
// Recognises the employee at the camera and asks the DLP service to open their profile.
if (args.Contains("--face-gate"))
{
    client.Services.CliConsole.DetachForGui();
    if (!OperatingSystem.IsWindows())
        return;
    EnvLoader.Load();
    // Models + faces.json are prepared by the service under ProgramData (the gate has no login).
    client.Services.FaceVerify.FacePaths.RootDirectoryOverride = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        AppInfo.AppMutex, "gate", "face");
    client.Services.FaceVerify.OrtNativeBootstrap.EnsureWindows();
#if FACE_WINFORMS_LOCKER
    client.Services.FaceVerify.WinForms.FaceGateHost.Run();
#endif
    return;
}

if (args.Contains("--face-verify") && !args.Contains("--background"))
{
    client.Services.CliConsole.DetachForGui();
    if (!OperatingSystem.IsWindows())
        return;
    if (SingleInstanceService.TryAcquire(client.Services.FaceVerify.FacePaths.MutexName, out var faceMutex)
        != SingleInstanceService.Acquire.Acquired || faceMutex == null)
    {
        try { faceMutex?.Dispose(); } catch { /* ignore */ }
        return;
    }

    try
    {
        EnvLoader.Load();
        // Restrictions removed on the web for this Windows account: no face lock (TrackingStop).
        if (client.Core.TrackingStop.Stopped)
            return;
        client.Core.FaceVerifyYield.Set("soft_lock");
        client.Core.FaceCameraHandoff.Clear(); // a crashed earlier check must not keep the camera away
        // Preload CPU onnxruntime.dll (+ CRT) before any ORT type touch.
        client.Services.FaceVerify.OrtNativeBootstrap.EnsureWindows();
        // Locks never close the employee's apps: everything keeps running behind the lock screen.
        // Soft-lock stays at Normal priority (High pegged weak office CPUs).
#if FACE_WINFORMS_LOCKER
        client.Services.FaceVerify.WinForms.FaceVerifyLockerHost.Run();
#else
        // Non-Windows TFM build: face-verify unsupported.
#endif
    }
    finally
    {
        client.Services.FaceVerify.FaceVerifyAppKiller.Stop();
        client.Core.FaceVerifyYield.Clear();
        client.Core.FaceCameraHandoff.Clear(); // tracker takes the camera back
        try { faceMutex.ReleaseMutex(); } catch { /* ignore */ }
        try { faceMutex.Dispose(); } catch { /* ignore */ }
    }
    return;
}

// The desktop window (login / dashboard / specs / installed apps pages + tray) was removed
// 2026-12-04: employees are signed in automatically for the Windows account assigned on the
// web (MachineAutoLoginService). `--gui` from an older shortcut / helper does nothing.
if (args.Contains("--gui"))
    return;
var isBackground = args.Contains("--background") || args.Contains("--minimized");
// Headless-only: the DLP watchdog, ONSTART task, and Run-key autostart start us with
// --background. No desktop / Start menu entry — a bare double-click or client.exe with no
// args exits silently (employee and administrator alike).
if (!isBackground && !isRemoveAccount && !isProtectedUninstall)
    return;

// L2: unsupervised `client --background` (autostart / menu / scripts) must hand
// off to the user systemd unit BEFORE taking the mutex. Restart=always only
// covers systemd's MainPID — Resources Kill of an app-scope process never reopens.
if (OperatingSystem.IsLinux()
    && isBackground
    && !isRemoveAccount
    && !isProtectedUninstall
    && LinuxUserSystemdUnit.TryHandoffIfUnsupervised())
{
    return;
}

var mutexName = SingleInstanceService.MutexName;
var acquire = SingleInstanceService.TryAcquire(mutexName, out var appMutexOrNull);
if (acquire == SingleInstanceService.Acquire.HeldByAnotherUser || appMutexOrNull == null)
{
    Console.Error.WriteLine("Another user's tracker holds the machine-wide lock; exiting.");
    return;
}
var appMutex = appMutexOrNull;
var mutexCreated = acquire == SingleInstanceService.Acquire.Acquired;
// When the CLI kills a stuck tracker and takes over, skip re-approve (code already used).
var coldCodeAlreadyApproved = false;
if (!mutexCreated)
{
    // ── --protected-uninstall while a tracker is already running ──
    // CLI verifies FIRST (instant 401). Then hands off stop→sync→wipe→DLP to the
    // running instance. If it does not heartbeat within 5s, kill it and take over.
    if (isProtectedUninstall)
    {
        if (string.IsNullOrWhiteSpace(protectedUninstallCode))
        {
            Console.Error.WriteLine("Usage: client --protected-uninstall --code <removal-code>");
            Console.Error.WriteLine("protected-uninstall failed");
            Environment.ExitCode = 1;
            client.Services.CliConsole.PauseBeforeExit(args);
            return;
        }

        ProtectedUninstallService.HandoffResult handoff = ProtectedUninstallService.HandoffResult.Failed;
        _ = client.Services.CliConsole.RunWithSpinnerAsync(
                "Protected uninstall",
                async (setPhase, ct) =>
                {
                    handoff = await ProtectedUninstallService.ApproveAndHandoffAsync(
                        protectedUninstallCode.Trim(), setPhase, ct);
                    // Always TakeOver or Failed — never wait on the other process.
                    return handoff != ProtectedUninstallService.HandoffResult.Failed;
                },
                successMessage: "Approved — finishing removal in this process...",
                failureMessage: "protected-uninstall failed")
            .GetAwaiter().GetResult();

        if (handoff == ProtectedUninstallService.HandoffResult.Failed)
        {
            Environment.ExitCode = 1;
            client.Services.CliConsole.PauseBeforeExit(args);
            return;
        }

        // TakeOver: siblings killed — their mutex is abandoned; WaitOne throws
        // AbandonedMutexException which still means WE now own it.
        coldCodeAlreadyApproved = true;
        if (!TryAcquireAbandonedMutex(appMutex, TimeSpan.FromSeconds(8)))
        {
            Console.Error.WriteLine("protected-uninstall failed — could not acquire tracker lock after stop");
            Environment.ExitCode = 1;
            client.Services.CliConsole.PauseBeforeExit(args);
            return;
        }
        mutexCreated = true;
        // fall through to host start + pipeline with codeAlreadyVerified
    }
    else if (isRemoveAccount)
    {
        var finished = false;
        var ok = client.Services.CliConsole.RunWithSpinnerAsync(
                "Removing account",
                async (setPhase, ct) =>
                {
                    finished = await ProtectedUninstallService.WaitForRemoveAccountAsync(setPhase, ct);
                    return finished;
                },
                successMessage: "remove-account successfully",
                failureMessage: "remove-account — taking over locally")
            .GetAwaiter().GetResult();

        if (finished && ok)
        {
            Environment.ExitCode = 0;
            client.Services.CliConsole.PauseBeforeExit(args);
            return;
        }

        // Take over after kill (WaitForRemoveAccountAsync kills on stuck / no peer work).
        // Retry briefly — Windows can hold the abandoned mutex a beat after Kill.
        if (!TryAcquireAbandonedMutex(appMutex, TimeSpan.FromSeconds(15)))
        {
            ProtectedUninstallService.KillOtherClientProcesses();
            if (!TryAcquireAbandonedMutex(appMutex, TimeSpan.FromSeconds(8)))
            {
                Console.Error.WriteLine("remove-account failed — could not acquire tracker lock");
                Environment.ExitCode = 1;
                client.Services.CliConsole.PauseBeforeExit(args);
                return;
            }
        }
        mutexCreated = true;
        // fall through — isRemoveAccount cold path
    }
    else
    {
        // ── --restart (post-update relaunch) ──
        // The updater launches us with --restart and then shuts the OLD process down
        // so the newly-installed binary can take over. The old process may still own
        // the mutex for a moment, so instead of treating this like a normal second
        // launch (signal-and-exit), wait up to 8s for it to release ownership.
        if (args.Contains("--restart"))
        {
            if (!TryAcquireAbandonedMutex(appMutex, TimeSpan.FromSeconds(8)))
                return;
            mutexCreated = true;
        }
        else
        {
            // Another instance already owns the mutex — the persistent background
            // instance launched by auto-start / systemd, or a previously-opened GUI
            // that is hidden in the tray. Instead of exiting silently (which was
            // making the GUI "open and instantly close"), ask that instance to show
            // its window, then exit. This lets the user open the GUI as many times
            // as they want without ever stopping the running background tracker.
            // The tracker is already running in the background — nothing to show.
            Console.Error.WriteLine("Another instance is already running.");
            return;
        }
    }
}

// We are the primary (mutex-owning) instance: start listening for SHOW
// requests from any future second launch so it can bring our window forward.
SingleInstanceService.StartServer();

// A lock screen that died (crash / killed together with an older tracker) may have left the
// taskbar hidden: bring it back. Locks that are still running keep it hidden.
if (OperatingSystem.IsWindows())
    client.Services.FaceVerify.TaskbarControl.RestoreIfOrphaned();

// Cold-start protected-uninstall: APPROVE only before DI host (instant fail),
// unless we already approved during handoff takeover (code is one-time).
if (isProtectedUninstall && !coldCodeAlreadyApproved)
{
    CliConsole.Ensure();
    if (string.IsNullOrWhiteSpace(protectedUninstallCode))
    {
        Console.Error.WriteLine("Usage: client --protected-uninstall --code <removal-code>");
        Console.Error.WriteLine("protected-uninstall failed");
        Environment.ExitCode = 1;
        CliConsole.PauseBeforeExit(args);
        return;
    }

    var approved = CliConsole.RunWithSpinnerAsync(
            "Approving with server",
            (setPhase, ct) => ProtectedUninstallService.ApproveAsync(
                protectedUninstallCode.Trim(), "both", ct, setPhase),
            successMessage: "Approved.",
            failureMessage: "protected-uninstall failed — issue a fresh removal code on the web and retry.")
        .GetAwaiter().GetResult();
    if (!approved)
    {
        Environment.ExitCode = 1;
        CliConsole.PauseBeforeExit(args);
        return;
    }

    coldCodeAlreadyApproved = true;
}

var config = AppConfig.FromEnv();

// Face-verify early launch (Windows): open local modal before Host.Build so reboot
// cold-start can show the camera in ~2s when models+templates are already cached.
if (OperatingSystem.IsWindows()
    && isBackground
    && !isRemoveAccount
    && !isProtectedUninstall
    && client.Services.RuntimeFeatureFlags.FaceVerify(config))
{
    try
    {
        client.Services.FaceVerify.FaceVerifyLauncher.TryLaunchEarly(config, trigger: "boot");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[client] Early face-verify launch skipped: {ex.Message}");
    }
}

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConsole();

// CLI removal must stay readable: suppress hosted-service chatter that drowned
// the spinner and looked like a hang ("IdleDetector starting…") during uninstall.
var logLevel = (isProtectedUninstall || isRemoveAccount)
    ? LogLevel.Warning
    : config.LogLevel?.ToLowerInvariant() switch
    {
        "verbose" => LogLevel.Trace,
        "debug"   => LogLevel.Debug,
        "info"    => LogLevel.Information,
        "warn"    => LogLevel.Warning,
        "error"   => LogLevel.Error,
        _         => LogLevel.Information
    };
builder.Logging.SetMinimumLevel(logLevel);

// Log file location. In dev (`dotnet run`) the app dir (bin/...) is writable,
// so the log lands next to the build output as before. When installed via the
// .deb, the app dir is /usr/share/alpha-ai-tracker — root-owned and READ-ONLY
// for a normal user. Writing dotnetrunlog.txt there throws
// UnauthorizedAccessException from the FileLoggerProvider ctor, which aborts
// startup before the GUI opens (the "open and instantly close" symptom).
// Probe writability and fall back to the user-writable data dir (the same
// place the SQLite db lives) when the install dir is not writable.
var logFilePath = ResolveLogPath();
builder.Logging.AddFile(logFilePath);

builder.Services.AddSingleton(config);

// SQLite Log Store
builder.Services.AddSingleton<ILogStore>(sp =>
{
    // Lazy provider: after `--remove-account` resets ClientId, a re-login in this same
    // process must persist the NEW machine id, not the retired one (R2/R7).
    return new SqliteLogStore(ResolveDbPath(config.DbPath), config.DbEncryptionKey, null, () => config.ClientId);
});

// ────────────────────────────────────────────────────────────────────────────
// Time & Attendance (Phase 1, finalplan section 3 / R7): the ShutdownSentinel
// is registered FIRST so it is StartAsync'd first and StopAsync'd last by the
// .NET host. That ordering guarantees the sentinel's ApplicationStopping hook
// fires before any other hosted service is torn down (including the SQLite
// store). The IEventRecorder that the sentinel writes through is registered
// immediately after so the dependency is satisfied.
// ────────────────────────────────────────────────────────────────────────────
builder.Services.AddSingleton<client.Services.Watchers.ShutdownSentinel>();
builder.Services.AddSingleton<IEventRecorder, SessionEventRecorder>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.Watchers.ShutdownSentinel>());

// ────────────────────────────────────────────────────────────────────────────
// Time & Attendance (Phase 1, A.3): SystemEventWatcher subscribes to OS power /
// lock / sleep / login signals and writes them through the IEventRecorder. It
// runs as a hosted service so the host's lifecycle (StartAsync/StopAsync) governs
// its D-Bus / SystemEvents subscriptions.
// ────────────────────────────────────────────────────────────────────────────
builder.Services.AddSingleton<client.Services.Watchers.SystemEventWatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.Watchers.SystemEventWatcher>());
// Away lock: no face at the camera for 60 s (Face Gate PCs) → face lock screen, back by face.
if (OperatingSystem.IsWindows())
    builder.Services.AddHostedService<client.Services.FaceVerify.AwayLockWatcher>();
// On-screen watermark (officer / seat / time) while an officer is signed in.
if (OperatingSystem.IsWindows())
    builder.Services.AddHostedService<client.Services.Watermark.WatermarkService>();
#if FACE_WINFORMS_LOCKER
// Secret Ctrl+Shift+F11 on the desktop while the tamper siren sounds: stop it (administrator password).
if (OperatingSystem.IsWindows())
    builder.Services.AddHostedService<client.Services.FaceVerify.WinForms.SirenStopService>();
#endif
// Every blocked browser download attempt → one alert (reads the browsers' own History).
if (OperatingSystem.IsWindows())
    builder.Services.AddHostedService<client.Services.Security.DownloadBlockAlertWatcher>();
// Print Screen / Win+Shift+S / Win+G / Win+Alt+R swallowed (Runtime Policies "Block screenshots & screen recording").
if (OperatingSystem.IsWindows())
    builder.Services.AddHostedService<client.Services.Security.ScreenCaptureKeyBlocker>();
// Sign-in face lock waits for this: tracker signed in, camera running, ScreenGuard models present.
if (OperatingSystem.IsWindows())
    builder.Services.AddHostedService<client.Services.FaceVerify.TrackerReadySignal>();

// ────────────────────────────────────────────────────────────────────────────
// Time & Attendance (Phase 1, A.4): IdleDetector polls the OS idle source
// (Mutter.IdleMonitor / XScreenSaver / GetLastInputInfo) and emits idle_start /
// idle_end threshold crossings through the IEventRecorder.
// ────────────────────────────────────────────────────────────────────────────
builder.Services.AddSingleton<client.Services.IdleDetector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.IdleDetector>());

// ────────────────────────────────────────────────────────────────────────────
// Time & Attendance (Phase 1, A.7): LocalTimeSkewService measures the client
// clock's skew against the server's HTTP Date header every 15 min and stores
// it per server URL (BUG-7 + BUG-12 fix). No-op when ALPHA_TA_ENABLED=false.
// ────────────────────────────────────────────────────────────────────────────
builder.Services.AddSingleton<client.Services.LocalTimeSkewService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.LocalTimeSkewService>());

// Clock/timezone health: startup + hourly check → spawn --timedatewarning when wrong.
builder.Services.AddSingleton<client.Services.TimeDateWarning.TimeDateWarningWorker>();
builder.Services.AddHostedService(sp =>
    sp.GetRequiredService<client.Services.TimeDateWarning.TimeDateWarningWorker>());

// ────────────────────────────────────────────────────────────────────────────
// Time & Attendance (Phase 1, A.6): ScheduleCacheService mirrors the employee's
// shift + holidays from GET /api/v1/schedules/me every 6h (BUG-6 fix). No-op
// when ALPHA_TA_ENABLED=false or the Phase 2 endpoint is absent (404).
// ────────────────────────────────────────────────────────────────────────────
builder.Services.AddSingleton<client.Services.ScheduleCacheService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.ScheduleCacheService>());

// Shift PCs: sign the employee out of Windows the moment their shift ends. See ShiftEndEnforcer.
builder.Services.AddHostedService<client.Services.ShiftEndEnforcer>();
// Shift cards on the desktop: ends in 15/5/1 min, extra time given, new shift assigned. See ShiftNoticeService.
builder.Services.AddHostedService<client.Services.ShiftNoticeService>();

// ────────────────────────────────────────────────────────────────────────────
// Time & Attendance (Phase 1, A.8): AttendanceAggregator rolls up today's
// session-idle activity into daily_attendance_cache every 5 min. Reads use the
// read-only connection (R8). No-op when ALPHA_TA_ENABLED=false.
// ────────────────────────────────────────────────────────────────────────────
builder.Services.AddSingleton<client.Services.AttendanceAggregator>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.AttendanceAggregator>());

// ────────────────────────────────────────────────────────────────────────────
// Phase 3 GPS (finalplan §16 B.1): LocationSamplerService polls OS location /
// IP geolocation on ALPHA_LOCATION_POLL_SEC. Default OFF (ALPHA_LOCATION_ENABLED).
// ────────────────────────────────────────────────────────────────────────────
builder.Services.AddSingleton<client.Services.LocationSamplerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.LocationSamplerService>());

// ────────────────────────────────────────────────────────────────────────────
// Live stream (Phase 1): WebcamCaptureService + ScreenCaptureService + LiveStreamClient push socket.
// Parked when ALPHA_STREAM_ENABLED=false. Frames only after server "start".
// ────────────────────────────────────────────────────────────────────────────
builder.Services.AddSingleton<client.Services.WebcamCaptureService>();
builder.Services.AddSingleton<client.Services.ScreenCaptureService>();
builder.Services.AddSingleton<client.Services.NetProbeService>();
builder.Services.AddSingleton<client.Services.LiveStreamClient>();
// Skip live stream / capture loops during CLI removal — they only fight teardown.
if (!isProtectedUninstall && !isRemoveAccount)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.WebcamCaptureService>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.ScreenCaptureService>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.LiveStreamClient>());
}

// ScreenGuard: phone-capture detection + P01 face session on the shift webcam frames
// (reads WebcamCaptureService in-process; models downloaded from the API; events synced).
builder.Services.AddSingleton<client.Services.ScreenGuard.ScreenGuardService>();
builder.Services.AddSingleton<client.Services.ScreenGuard.ScreenGuardSyncWorker>();
if (!isProtectedUninstall && !isRemoveAccount)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.ScreenGuard.ScreenGuardService>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.ScreenGuard.ScreenGuardSyncWorker>());
}

// Offline-first screenshots: capture (local WebP) + sync (upload then delete).
builder.Services.AddSingleton<client.Services.Screenshots.ScreenshotCaptureWorker>();
builder.Services.AddSingleton<client.Services.Screenshots.ScreenshotSyncWorker>();
if (!isProtectedUninstall && !isRemoveAccount)
{
    builder.Services.AddHostedService(sp =>
        sp.GetRequiredService<client.Services.Screenshots.ScreenshotCaptureWorker>());
    builder.Services.AddHostedService(sp =>
        sp.GetRequiredService<client.Services.Screenshots.ScreenshotSyncWorker>());
}

// HTTP Client — plain HTTP to the API (no custom TLS trust).
builder.Services.AddSingleton<HttpClient>(_ =>
{
    var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
    return http;
});

// Installed App Detector (cross-platform)
builder.Services.AddSingleton<IInstalledAppDetector, InstalledAppDetector>();

// Package Detector (cross-platform — npm, pip, apt, brew, etc.)
builder.Services.AddSingleton<IPackageDetector, PackageDetector>();

// Platform-specific services
if (OperatingSystem.IsWindows())
{
    builder.Services.AddSingleton<IActivityCollector>(
        _ => new client.Platform.Windows.ProcessCollector(config.ClientId));
}
else if (OperatingSystem.IsLinux())
{
    builder.Services.AddSingleton<IActivityCollector>(
        _ => new client.Platform.Linux.ProcessCollector(config.ClientId));
}
else if (OperatingSystem.IsMacOS())
{
    builder.Services.AddSingleton<IActivityCollector>(
        _ => new client.Platform.MacOS.ProcessCollector(config.ClientId));
}
else
{
    throw new PlatformNotSupportedException($"Unsupported OS: {Environment.OSVersion}");
}

// Background services (order matters: guard first for most resilience).
// Protected-uninstall / remove-account must NOT start the watchdog — it reinstalls
// the Run key while we are trying to tear the product down (root cause of
// auto-start surviving a "successful" uninstall).
builder.Services.AddSingleton<AutoStartService>();
if (!isProtectedUninstall && !isRemoveAccount)
    builder.Services.AddHostedService<BackgroundGuardService>();
builder.Services.AddSingleton<LogCollectorService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LogCollectorService>());

// Dedicated sync engine — runs on its OWN loop so collection never blocks on the network.
// Drains unsent rows in adaptive byte-bounded chunks (gzip, polite pauses, backoff); a
// 50k+ row backlog drains in minutes without spiking CPU or adding collection latency.
// Registered as a singleton + hosted so the login flow can inject it and trigger an
// IMMEDIATE drain the moment credentials are persisted (RequestImmediateSync).
builder.Services.AddSingleton<SyncService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SyncService>());

// Account removal (R4/R5/R6, 2026-10-19): single routine shared by the `--remove-account`
// CLI flow, the running-instance signal handler and the server-initiated wipe
// ({"action":"wipe_local"}). It drains, calls /devices/self-remove, then wipes.
builder.Services.AddSingleton<AccountRemovalService>();
builder.Services.AddSingleton<ProtectedUninstallService>();

// Control WebSocket (presence / keep-alive). Parked when ALPHA_WS_ENABLED=false.
// Connects only after SyncService proves a 2xx (idle timeout fallback + reconnect).
// Registered after SyncService so the sync loop is running before we wait on it.
builder.Services.AddSingleton<client.Services.WsClient>();
builder.Services.AddSingleton<AppUpdateService>();
if (!isProtectedUninstall && !isRemoveAccount)
{
    builder.Services.AddHostedService(sp => sp.GetRequiredService<client.Services.WsClient>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<AppUpdateService>());
}

// Near-real-time install/uninstall detection: watches .desktop/dpkg/Start Menu//Applications
// and triggers an immediate inventory rescan on change — no GUI interaction needed.
if (config.InventoryWatchEnabled && !isProtectedUninstall && !isRemoveAccount)
{
    builder.Services.AddHostedService<InstalledSoftwareWatcher>();
}

// Browser Journey (Option B — accessibility-based: reads the OS accessibility tree.
// No debugger, no extension, no browser catalog dependency; works on every browser
// and every Chrome version, including install→use→uninstall-in-5-min scenarios.)
//
// IBrowserRegistry is registered unconditionally because LogCollectorService and
// SessionLabelResolver consume it regardless of the browser-tracking master switch.
builder.Services.AddSingleton<IBrowserRegistry, BrowserRegistry>();

if (config.BrowserTrackingEnabled)
{
    builder.Services.AddSingleton<IAccessibilityBrowserReader>(sp =>
        AccessibilityBrowserReaderFactory.Create(
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<IBrowserRegistry>()));
    // Hybrid URL fallback: reads the browser's own profile history DB when the a11y
    // tree cannot expose the omnibox (Linux Chrome 136+ / snap Firefox). No restart,
    // no flag, no extension; works on all platforms and browsers incl. brand-new ones.
    builder.Services.AddSingleton<BrowserHistoryReader>();
    if (!isProtectedUninstall && !isRemoveAccount)
    {
        builder.Services.AddHostedService<AccessibilityBrowserTracker>();
    }
}

// Desktop Event Bus (File Explorer tracking via AT-SPI on Linux, Shell COM on Windows,
// plus FileSystemWatcher + recent-files sources on every platform). Master switch:
// ALPHA_FILE_JOURNEY_ENABLED — when false, no file-journey data is collected at all.
if (config.FileJourneyEnabled)
{
    builder.Services.AddSingleton<EventCoordinator>();
    builder.Services.AddSingleton<JourneyEngine>();
    builder.Services.AddSingleton<ATSPIEventWatcher>();
    builder.Services.AddSingleton<WindowsExplorerWatcher>();
    builder.Services.AddSingleton<IExplorerWindowProvider>(
        sp => sp.GetRequiredService<WindowsExplorerWatcher>());
    builder.Services.AddSingleton<FileSystemEventWatcher>();
    builder.Services.AddSingleton<RecentFilesWatcher>();
    if (!isProtectedUninstall && !isRemoveAccount)
        builder.Services.AddHostedService<DesktopEventService>();
}

// USB / peripheral hotplug tracker (local SQLite only; no server sync yet)
if (config.HardwareDevicesEnabled && !isProtectedUninstall && !isRemoveAccount)
{
    builder.Services.AddHostedService<HardwareDeviceWatcherService>();
}

// Hardware & Port Control — full port/interface inventory scan (synced to server)
if (config.PortScanEnabled && !isProtectedUninstall && !isRemoveAccount)
{
    builder.Services.AddHostedService<client.Services.PortDeviceCollector>();
}

// Sign-in without a window: the Windows account assigned to an employee on the web.
if (OperatingSystem.IsWindows() && !isProtectedUninstall && !isRemoveAccount)
    builder.Services.AddHostedService<MachineAutoLoginService>();

// Web "Remove restrictions" for this Windows account: drop live view / show the policy screen and the
// face check again the moment it changes (collectors pause in their own loops).
if (OperatingSystem.IsWindows() && !isProtectedUninstall && !isRemoveAccount)
    builder.Services.AddHostedService<client.Services.TrackingStopWatcher>();

var host = builder.Build();

// ────────────────────────────────────────────────────────────────────────────
// Time & Attendance (Phase 1, finalplan section 2.6 / R7): wire the sentinel to
// the IHostApplicationLifetime AFTER the host is built (the lifetime is
// created during host.StartAsync, so we have to reach into Services now).
// The Console.CancelKeyPress hook is also installed here so a Ctrl+C in a
// terminal emits the power_off event before the host's normal stop path.
// ────────────────────────────────────────────────────────────────────────────
var shutdownSentinel = host.Services.GetRequiredService<client.Services.Watchers.ShutdownSentinel>();
shutdownSentinel.HookConsoleCancelKeyPress();

try
{
    // Initialize SQLite before any hosted service starts. SystemEventWatcher is
    // intentionally first in DI and emits power_on immediately; starting the
    // host before the store was ready made that write a silent no-op, while its
    // dedup bucket then suppressed LogCollectorService's valid retry.
    await host.Services.GetRequiredService<ILogStore>()
        .InitializeAsync(CancellationToken.None);

    // ─── Account removal wiring (R4/R5/R6, 2026-10-19) ───────────────────────
    // Wire BEFORE the host starts so a server-initiated wipe can never be missed
    // (SyncService raises OnServerRequestedWipe at most once per process).
    var syncService = host.Services.GetRequiredService<SyncService>();
    var accountRemoval = host.Services.GetRequiredService<AccountRemovalService>();

    // R6: an admin removed this device; the server answered a sync with
    // {"action":"wipe_local"} AFTER persisting that batch. Run the canonical removal
    // routine in the background — it must not block the sync loop it was raised from.
    syncService.OnServerRequestedWipe += () =>
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // Admin remove already accepted on the server — Fixed gate does not apply.
                await accountRemoval.RunAsync(
                    CancellationToken.None, allowServerInitiated: true);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[client] Server-requested wipe failed: {ex.Message}");
            }
        });
    };


    await host.StartAsync(CancellationToken.None);

    // The lifetime is now available - wire the ApplicationStopping hook.
    shutdownSentinel.HookLifetime(host.Services.GetRequiredService<IHostApplicationLifetime>());

    // Set service provider for App to resolve ViewModels from DI
    App.ServiceProvider = host.Services;

    // ─── Cold-start / background `client --remove-account` (R4/R5) ────────────
    // The host is running now, so the sync engine is alive and the final drain is
    // real (previously this fired at a host that had not been started — the drain
    // never ran and the server was never told). AccountRemovalService stops
    // collection, waits for the drain, POSTs /devices/self-remove, then wipes the
    // local DB + machine id. Killed siblings and a clean shutdown follow.
    if (isProtectedUninstall || isRemoveAccount)
    {
        CliConsole.Ensure();
        if (isProtectedUninstall)
        {
            var protectedSvc = host.Services.GetRequiredService<ProtectedUninstallService>();
            TeardownReport? report = null;
            var ok = await CliConsole.RunWithSpinnerAsync(
                "Protected uninstall",
                async (setPhase, ct) =>
                {
                    report = await protectedSvc.RunPipelineDetailedAsync(
                        protectedUninstallCode!,
                        "both",
                        ct,
                        setPhase,
                        codeAlreadyVerified: coldCodeAlreadyApproved);
                    // Spinner "ok" line only for full verified success; partial uses exit 2.
                    return report.FullLocalSuccess;
                },
                successMessage: "protected-uninstall successfully",
                failureMessage: "protected-uninstall incomplete or failed");

            report ??= protectedSvc.LastReport;
            if (report is not null)
            {
                Console.WriteLine(report.SummaryLine);
                Console.WriteLine(
                    $"account={report.AccountRemoved} serverNotified={report.ServerNotified} " +
                    $"gate={report.GateWritten} pipeUnlock={report.PipeUnlockOk} " +
                    $"usb={report.UsbRestored} hostsCleared={report.HostsCleared} " +
                    $"dlpGone={report.DlpServiceGone} autoStartCleared={report.AutoStartCleared}");
                if (report.GateWritten)
                    Console.WriteLine($"Gate: {ProtectedUninstallService.TeardownOkPath}");
                if (report.FullLocalSuccess)
                    Console.WriteLine("You can now uninstall from Apps & features.");
                else if (report.AccountRemoved && report.CleanupPendingElevation)
                    Console.Error.WriteLine(
                        "Re-run this command from an elevated (Administrator) prompt, " +
                        "or finish removal via Apps & features (gate already written).");
                Environment.ExitCode = report.ExitCode;
            }
            else
            {
                Environment.ExitCode = ok ? 0 : 1;
            }
        }
        else
        {
            // Plain --remove-account: bounded drain (if online) → self-remove → wipe.
            // Offline / unreachable server: wipe anyway. Fixed mode does not block this;
            // product uninstall still needs --protected-uninstall --code.
            var notified = false;
            var ok = await CliConsole.RunWithSpinnerAsync(
                "Removing account (drain + notify server + wipe)",
                async ct =>
                {
                    notified = await accountRemoval.RunAsync(ct);
                    return true;
                },
                successMessage: "remove-account successfully",
                failureMessage: "remove-account failed");
            if (ok)
            {
                Console.WriteLine(notified
                    ? "Server notified — this machine is marked old and the employee is untracked."
                    : "Server could not be reached — local account wiped (unsynced rows may be lost).");
                Environment.ExitCode = 0;
            }
            else
            {
                Environment.ExitCode = 1;
            }
        }

        // Cold start must not leave a sibling tracker behind (the mutex branch above
        // handles the already-running case by signalling instead).
        try
        {
            var currentId = Environment.ProcessId;
            foreach (var proc in System.Diagnostics.Process.GetProcessesByName("client"))
            {
                if (proc.Id != currentId)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
            }
            foreach (var proc in System.Diagnostics.Process.GetProcessesByName("AlphaAI"))
            {
                if (proc.Id != currentId)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[remove-account] Failed to kill sibling processes: {ex.Message}");
        }

        // Bounded stop — a hung hosted service must not leave the CLI spinner forever.
        try
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await host.StopAsync(stopCts.Token);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[uninstall] Host stop: {ex.Message}");
        }
        shutdownSentinel.PowerOffWritten.Wait(TimeSpan.FromSeconds(2));
        try { host.Dispose(); } catch { /* ignore */ }

        // After a successful local wipe, relaunch the tracker (it signs in again by itself).
        // Detached handoff waits for this PID so the Global\ mutex is free first.
        if (isRemoveAccount && Environment.ExitCode == 0)
            ScheduleRemoveAccountRelaunch();

        CliConsole.PauseBeforeExit(args);
        return;
    }

    {
        // Headless tracker: there is no window (removed 2026-12-04). Lock / warning screens
        // are their own processes.

        // ─── Account removal while running HEADLESS (client --remove-account) ───
        // This process owns the SQLite connection, so the routine runs HERE, in place:
        // stop collecting → bounded drain → POST /devices/self-remove → wipe + new
        // machine id on next login (AccountRemovalService). MachineAutoLoginService signs the
        // assigned employee in again afterwards.
        SingleInstanceService.OnRemoveAccountRequested = () =>
        {
            _ = Task.Run(() =>
            {
                try
                {
                    accountRemoval.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                    RemovalProgress.Write("done", "remove-account successfully");
                    Console.WriteLine("remove-account successfully");
                }
                catch (Exception ex)
                {
                    RemovalProgress.Write("failed", ex.Message);
                    Console.Error.WriteLine($"remove-account failed — {ex.Message}");
                }
            });
        };

        var protectedUninstall = host.Services.GetRequiredService<ProtectedUninstallService>();
        SingleInstanceService.OnProtectedUninstallRequested = code =>
        {
            // Background thread — must not block the pipe listener; CLI polls RemovalProgress.
            _ = Task.Run(async () =>
            {
                try
                {
                    // Empty code / approved marker ⇒ CLI already verified (GO command).
                    var already = string.IsNullOrEmpty(code) ||
                                  ProtectedUninstallService.HasApprovedMarker();
                    var ok = await protectedUninstall.RunPipelineAsync(
                        code ?? "", "both", CancellationToken.None,
                        codeAlreadyVerified: already);
                    Console.WriteLine(ok
                        ? "protected-uninstall successfully"
                        : "protected-uninstall failed — check the removal code.");
                }
                catch (Exception ex)
                {
                    RemovalProgress.Write("failed", ex.Message);
                    Console.Error.WriteLine($"protected-uninstall failed — {ex.Message}");
                }
            });
        };
        // WaitForShutdownAsync is tied to IHostApplicationLifetime. The previous
        // uncancellable Task.Delay kept the process alive after SIGTERM even though
        // ConsoleLifetime had fired ApplicationStopping; systemd eventually had to
        // SIGKILL it and the code below never ran.
        await host.WaitForShutdownAsync();
    }

    // ────────────────────────────────────────────────────────────────────────────
    // Time & Attendance (Phase 1, R7): the ShutdownSentinel writes the power_off
    // event inside its ApplicationStopping handler. host.StopAsync() returns
    // AFTER the sentinel's StopAsync runs (reverse DI order), but the SQL write
    // inside the sentinel is async; the SQLite store's Dispose() may run on
    // a parallel path. Wait on the sentinel's MRE with a hard 3-second ceiling
    // (slightly above the recorder's 2s internal timeout) to guarantee the
    // write finishes before we move into the finally block that disposes the
    // single-instance service and the mutex.
    // ────────────────────────────────────────────────────────────────────────────
    shutdownSentinel.PowerOffWritten.Wait(TimeSpan.FromSeconds(3));
    host.Dispose();
}
finally
{
    SingleInstanceService.StopServer();
    appMutex.Dispose();
}

/// <summary>
/// After we kill the process that owned the single-instance mutex, WaitOne throws
/// <see cref="AbandonedMutexException"/> — that still means this process acquired it.
/// Never let that exception escape as an unhandled crash (and never dump source paths).
/// </summary>
static bool TryAcquireAbandonedMutex(Mutex mutex, TimeSpan timeout)
{
    try
    {
        return mutex.WaitOne(timeout);
    }
    catch (AbandonedMutexException)
    {
        return true;
    }
}

static AppBuilder BuildAvaloniaApp()
    => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .WithInterFont()
        .LogToTrace();

// ─── Log path resolution ───
static string ResolveDbPath(string dbPath)
{
    if (Path.IsPathRooted(dbPath)) return dbPath;
    var baseDir = OperatingSystem.IsWindows()
        ? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AlphaAITracker")
        : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "share", "alpha-ai-tracker");
    return Path.Combine(baseDir, dbPath);
}

// ─── Log path resolution ───
// Prefer the app dir (bin/... in dev, so the log sits next to the build
// output). When that dir is not writable (installed .deb → root-owned
// /usr/share/alpha-ai-tracker), use the user-writable data dir instead so
// the FileLoggerProvider never fails to open its file. The FileLoggerProvider
// itself is also defensive — this just picks a good path up front.
static string ResolveLogPath()
{
    var appDir = AppDomain.CurrentDomain.BaseDirectory;
    if (IsDirWritable(appDir))
        return Path.Combine(appDir, "dotnetrunlog.txt");

    var userDataDir = OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlphaAITracker")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "alpha-ai-tracker");
    return Path.Combine(userDataDir, "dotnetrunlog.txt");
}

static bool IsDirWritable(string dir)
{
    try
    {
        if (string.IsNullOrEmpty(dir)) return false;
        // Create + delete a throwaway marker file. This is the only reliable
        // cross-platform writability test (ACLs / root ownership / read-only
        // mounts all surface here without actually touching the real log file).
        var marker = Path.Combine(dir, ".aat_write_probe_" + Guid.NewGuid().ToString("N"));
        using (new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { }
        try { File.Delete(marker); } catch { }
        return true;
    }
    catch
    {
        return false;
    }
}

/// <summary>
/// After <c>--remove-account</c> wipes local state, start a fresh tracker once this
/// process exits (mutex released). Linux: tiny shell wait-loop. Windows: powershell.
/// </summary>
static void ScheduleRemoveAccountRelaunch()
{
    try
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            exe = OperatingSystem.IsLinux() ? "/usr/bin/alpha-ai-tracker" : exe;
        if (string.IsNullOrWhiteSpace(exe)) return;

        var pid = Environment.ProcessId;
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var scriptPath = Path.Combine(Path.GetTempPath(), $"aat_relaunch_{Guid.NewGuid():N}.sh");
            var script = $@"#!/bin/sh
PID={pid}
EXE=""{exe}""
COUNT=0
while kill -0 ""$PID"" 2>/dev/null; do
  sleep 0.25
  COUNT=$((COUNT+1))
  if [ ""$COUNT"" -ge 80 ]; then break; fi
done
sleep 0.5
if [ -x ""$EXE"" ]; then
  ""$EXE"" --background --restart &
elif [ -x /usr/bin/alpha-ai-tracker ]; then
  /usr/bin/alpha-ai-tracker --background --restart &
fi
rm -f ""$0"" 2>/dev/null
";
            File.WriteAllText(scriptPath, script.Replace("\r\n", "\n"));
            try
            {
                File.SetUnixFileMode(
                    scriptPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch { /* best-effort chmod */ }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "/bin/sh",
                Arguments = $"\"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            Console.WriteLine("Tracker will relaunch signed-out after this window closes.");
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            var ps = $"while (Get-Process -Id {pid} -ErrorAction SilentlyContinue) {{ Start-Sleep -Milliseconds 250 }}; Start-Sleep -Milliseconds 500; Start-Process -FilePath '{exe.Replace("'", "''")}' -ArgumentList '--background','--restart'";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -WindowStyle Hidden -Command \"{ps.Replace("\"", "\\\"")}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            Console.WriteLine("Tracker will relaunch signed-out after this window closes.");
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[remove-account] Relaunch schedule failed: {ex.Message}");
    }
}
