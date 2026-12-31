using AlphaAITracker.Service;
using Microsoft.Extensions.Hosting.WindowsServices;

// AlphaAITracker.Service — privileged DLP spine (Windows LocalSystem / Linux root systemd).
// Parked unless ALPHA_DLP_ENABLED=true. Does not host Avalonia UI.

// Idle probe (started by AccountHygieneWorker inside a user's session): exit code = seconds
// since that session's last keyboard / mouse input. Must stay before anything heavy.
if (args.Length > 0 && args[0] == AccountHygieneWorker.IdleProbeArg)
    return AccountHygieneWorker.RunIdleProbe();

EnvBootstrap.Apply();

var builder = Host.CreateApplicationBuilder(args);

if (OperatingSystem.IsWindows())
{
    builder.Services.AddWindowsService(options =>
    {
        options.ServiceName = ServiceIdentity.ServiceName;
    });

    if (WindowsServiceHelpers.IsWindowsService())
    {
        // SCM starts us with System32 as cwd — pin to the exe folder so relative
        // assets and logs stay next to the binary under Program Files.
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        builder.Environment.ContentRootPath = AppContext.BaseDirectory;
    }
}
else if (OperatingSystem.IsLinux())
{
    // systemd Type=simple — pin cwd to the installed share directory.
    Directory.SetCurrentDirectory(AppContext.BaseDirectory);
    builder.Environment.ContentRootPath = AppContext.BaseDirectory;
}

var cfg = DlpConfig.FromEnvironment();
ClientFlagsStore.LoadFromDisk();
// After an update the file may have been written by an older build that did not know a newer switch
// (it would stay unknown until the next publish): rebuild it from the stored, already-applied policy.
ClientFlagsStore.RebuildFromStoredPolicy(cfg.PolicyDir);
cfg.ApplyClientFlags(ClientFlagsStore.Current);
// Web "Remove restrictions" list saved by this service (SYSTEM-owned file only): holds from the
// first enforce pass after a restart / reboot, even before the server is reachable.
TrackingStop.LoadFromDisk();
builder.Services.AddSingleton(cfg);
builder.Services.AddSingleton<PolicyStore>();
builder.Services.AddSingleton<WebBlockState>();
builder.Services.AddSingleton<RemovableDriveMonitor>();
builder.Services.AddHttpClient("dlp", c =>
{
    // Long-poll /self/wait is capped client-side at 40s; keep headroom over the server's ~25s hold.
    c.Timeout = TimeSpan.FromSeconds(60);
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    // After an API restart, dead keep-alives must not sit for the full 60s before failing.
    ConnectTimeout = TimeSpan.FromSeconds(5),
    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
});
builder.Services.AddHttpClient("update-download", c =>
{
    // Multi-hundred-MB installers — same ceiling as the Avalonia AppUpdateService.
    c.Timeout = TimeSpan.FromMinutes(15);
});
// Per-PC certificate: every machine-token call from any client is signed with this PC's key.
builder.Services.ConfigureHttpClientDefaults(b => b.AddHttpMessageHandler(() => new MachineRequestSigningHandler()));
builder.Services.AddHostedService<DeviceCertWorker>(); // enrols / renews the PC's certificate

builder.Services.AddSingleton<SilentUpdateState>();
builder.Services.AddSingleton<SilentUpdateWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SilentUpdateWorker>());

builder.Services.AddHostedService<ServiceAclWorker>();
// Pipe before EnforceWorker so GetEnforceStatus answers while AppLocker/firewall Apply runs.
builder.Services.AddHostedService<NamedPipeHost>();
builder.Services.AddSingleton<EnforceWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EnforceWorker>());
builder.Services.AddHostedService<PolicyPullWorker>();
builder.Services.AddHostedService<AlertSyncWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RemovableDriveMonitor>());
builder.Services.AddHostedService<PortGuardWorker>();
builder.Services.AddHostedService<AdminConsoleWatcher>();
builder.Services.AddHostedService<AntivirusGuardWorker>();
builder.Services.AddHostedService<DnsBlockPinWorker>();
builder.Services.AddHostedService<AppLaunchWatcher>();
builder.Services.AddHostedService<UsbPlugAlertWorker>();   // every USB plug in / out = 1 alert
builder.Services.AddHostedService<WifiGuardWorker>(); // Wi-Fi connection alerts + Wi-Fi block
builder.Services.AddHostedService<FixedDriveAlertWorker>(); // fixed disk remove / add / change = 1 alert
builder.Services.AddHostedService<OfflineTamperGuard>();   // offline siren + power-button alerts
builder.Services.AddHostedService<AppBlockAlertWorker>();  // every AppLocker-refused launch = 1 alert
builder.Services.AddHostedService<TrackerWatchdogWorker>();
builder.Services.AddHostedService<SessionSwitchWorker>();
builder.Services.AddHostedService<LogonHoursWorker>();
builder.Services.AddHostedService<LogonEventWatcher>();
builder.Services.AddHostedService<CameraGateWorker>();
builder.Services.AddHostedService<ScreenCaptureBlockWorker>(); // no screenshots / screen recording (Runtime Policies, migration 111)
builder.Services.AddHostedService<LockShellHardeningWorker>(); // Start / Search / toasts / gestures cannot open over the lock screens
builder.Services.AddHostedService<ClockSyncWorker>();   // clock + time zone from the API server (install, then every 15 min)
builder.Services.AddHostedService<DriverInstallWorker>(); // OS Deployment PCs: vendor drivers via pnputil from the server share
// PC-first registration + per-employee Windows accounts (server /api/v1/machines).
builder.Services.AddHostedService<MachineAccountWorker>();
builder.Services.AddHostedService<NetworkWatchdogWorker>(); // why the server is unreachable + safe repairs + offline unlock reports
builder.Services.AddHostedService<AccountHygieneWorker>(); // idle admin sign-out, defaultuser0, extra admins
builder.Services.AddHostedService<VisionHostWorker>();     // camera owned from boot (pilot: ALPHA_VISION_HOST / _PCS)
builder.Services.AddHostedService<OsUpdateWorker>(); // offline Windows + Defender updates from the server (migration 127)
builder.Services.AddHostedService<BackupWorker>();   // PC Backup: restic + VSS every X days (migration 108)
// One desktop wallpaper for every account, set on the web (never paused; only Remove / uninstall clear it).
builder.Services.AddHostedService<WallpaperWorker>();

var host = builder.Build();
var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("DlpService");
var asService = OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService();
logger.LogInformation(
    "{Service} starting (enabled={Enabled}, dataDir={DataDir}, asService={AsService}, os={Os})",
    ServiceIdentity.ServiceName, cfg.Enabled, cfg.DataDir, asService,
    OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsWindows() ? "windows" : "other");

// Safety net outside this process: re-creates / restarts the service if it is ever gone.
if (asService)
    _ = Task.Run(() => ServiceGuardTask.Ensure(cfg, logger));

await host.RunAsync();
return 0;
