namespace AlphaAITracker.Service;

/// <summary>
/// Env-driven config for the SYSTEM DLP service (plan.md §10).
/// Defaults keep workers parked until ALPHA_DLP_ENABLED=true.
/// DeviceToken/ServerUrl can refresh from device.auth after a late tracker login.
/// </summary>
public sealed class DlpConfig
{
    public bool Enabled { get; private set; }

    public string ServerUrl { get; private set; } = "";
    public string DeviceToken { get; private set; } = "";
    public string DataDir { get; init; } = "";
    /// <summary>
    /// Backup policy poll. New versions normally arrive within seconds (tracker socket push, or
    /// the machine long-poll seeing a new policyVersion); this only covers a missed push.
    /// </summary>
    public int PolicyPollSec { get; private set; } = 10;
    /// <summary>
    /// Idle EnforceWorker pass interval (seconds). Independent of <see cref="PolicyPollSec"/>.
    /// Policy publish still wakes immediately via <c>DlpSignals</c>. Clamped 5–120.
    /// Default 60 suits older office PCs (e.g. i5 3rd-gen / 8 GB); fast path still wakes on publish.
    /// </summary>
    public int EnforceTickSec { get; private set; } = 60;
    /// <summary>Quiet AppProcessGuard interval (seconds). After a kill, sweeps within 5s.</summary>
    public int AppSweepSec { get; private set; } = 10;
    /// <summary>Idle DnsBlockPinWorker poll (seconds). Fast 1.5s for ~30s after a new pin.</summary>
    public int DnsPinSec { get; private set; } = 10;
    /// <summary>Throttled full TCP kill while blocked hosts match (seconds). New pins kill immediately.</summary>
    public int TcpKillSec { get; private set; } = 30;
    /// <summary>Idle PortGuardWorker interval (seconds). Fast 2s for ~30s after a reblock.</summary>
    public int PortGuardSec { get; private set; } = 15;
    /// <summary>Delete-block ACL tamper recheck when volume set unchanged (seconds).</summary>
    public int DeleteRecheckSec { get; private set; } = 600;
    public int AlertSyncSec { get; private set; } = 60;
    /// <summary>
    /// Local kill-switches for each blocker (client .env -> service.env). When false the
    /// service never applies that blocker, even if the published server policy asks for
    /// it, and clears anything an earlier run left behind.
    /// </summary>
    public bool UsbBlock { get; private set; } = true;
    /// <summary>Web Blocker domains (<c>/web-blocker</c>): hosts sink + firewall + DNS pin.</summary>
    public bool WebBlock { get; private set; } = true;
    /// <summary>Network lockdown (<c>/allowlists/web</c>): default-deny outbound 80/443 firewall.</summary>
    public bool NetworkLockdown { get; private set; } = true;
    /// <summary>App lockdown (<c>/allowlists/apps</c>): AppLocker default-deny + running-app kill sweep.</summary>
    public bool AppBlock { get; private set; } = true;
    /// <summary>Hardware/port control (<c>/device-specs/ports</c>): disable blocked device classes/instances.</summary>
    public bool PortBlock { get; private set; } = true;
    /// <summary>
    /// NTFS Deny Delete on Fixed/Removable volume roots (create/edit allowed).
    /// Same lockdown gate as app/network; false clears leftover ACEs.
    /// </summary>
    public bool DeleteBlock { get; private set; } = true;
    /// <summary>
    /// DLP Rules <c>file_download</c> / <c>file_upload</c>: Chromium HKLM download/upload policies.
    /// false = never applied on this PC; leftovers we wrote are cleared.
    /// </summary>
    public bool FileTransferBlock { get; private set; } = true;
    /// <summary>Runtime Policies "Block file downloads (browser)". null = server did not send it → DLP Rules decide.</summary>
    public bool? DownloadBlock { get; private set; }
    /// <summary>Runtime Policies "Block file uploads (browser)". null = server did not send it → DLP Rules decide.</summary>
    public bool? UploadBlock { get; private set; }
    /// <summary>
    /// Startup apps (Run keys + Startup folders) default OFF; only product, Windows
    /// components and published allow.apps stay on. false = restore what we turned off.
    /// </summary>
    public bool StartupBlock { get; private set; } = true;
    /// <summary>
    /// Desktop wallpaper set on the web (Runtime Policies → Desktop wallpaper), forced on every
    /// account. Per-PC emergency switch only (ALPHA_DLP_WALLPAPER): false = this PC removes the web
    /// wallpaper. Not paused by anything else and not taken from the server's clientFlags.
    /// </summary>
    public bool WallpaperEnforce { get; private set; } = true;
    /// <summary>
    /// Shift-account PCs: hide "Switch user" and sign out another user's session left
    /// disconnected longer than <see cref="SingleSessionGraceSec"/> while someone works.
    /// </summary>
    public bool SingleSession { get; private set; } = true;
    public int SingleSessionGraceSec { get; private set; } = 120;
    /// <summary>
    /// Hide "Switch user" (HideFastUserSwitching=1). Default false: Switch user stays available and
    /// the guard signs the previous user out after the grace period instead.
    /// </summary>
    public bool HideSwitchUser { get; private set; }
    /// <summary>
    /// Sign the previous user out as soon as another user is active (checked every 2 s) and start
    /// the new user's tracker right away. false = wait SingleSessionGraceSec.
    /// </summary>
    public bool SwitchImmediate { get; private set; } = true;
    /// <summary>
    /// Windows logon hours per employee account = that employee's shift (ALPHA_DLP_LOGON_HOURS).
    /// Outside the shift Windows refuses the sign-in, face lock on or off.
    /// </summary>
    public bool LogonHours { get; private set; } = true;
    /// <summary>
    /// Camera attendance gate (ALPHA_DLP_CAMERA_GATE): internet limited to the server until a
    /// CCTV camera recognises the employee in the current shift (see CameraGateWorker).
    /// </summary>
    public bool CameraGate { get; private set; } = true;
    /// <summary>Re-check interval while the camera gate is open (seconds; closed = 15 s).</summary>
    public int CameraGatePollSec { get; private set; } = 60;
    /// <summary>Accounts never signed out by the single-session guard (IT / admin), <c>;</c>-separated.</summary>
    public IReadOnlyList<string> SingleSessionExemptUsers { get; private set; } = [];
    /// <summary>
    /// After tracker login (credentials appear mid-run): pre-kill non-allowlisted apps,
    /// force-apply blockers, then reboot once. Off = no reboot (still polls policy).
    /// </summary>
    public bool LoginReboot { get; private set; } = true;
    /// <summary>
    /// Seconds until forced reboot after post-login force-apply (<c>shutdown /t</c>).
    /// Clamped 5–120 when scheduling.
    /// </summary>
    public int LoginRebootDelaySec { get; init; } = 5;
    /// <summary>
    /// Parsed so an existing <c>ALPHA_DLP_MAX_LOCAL_ALERTS</c> still loads.
    /// Unsynced alerts are not deleted when this count is passed.
    /// </summary>
    public int MaxLocalAlerts { get; init; } = 50_000;
    public int DedupSec { get; init; } = 300;
    public string PipeName { get; init; } = "";
    /// <summary>Relaunch user-session tracker if Task Manager End Task kills it.</summary>
    public bool WatchdogEnabled { get; init; } = true;
    public int WatchdogPollSec { get; init; } = 8;

    /// <summary>
    /// 24/7 antivirus guard (<see cref="AntivirusGuardWorker"/>): keeps Microsoft Defender
    /// real-time scanning ON at maximum strength, reverts tampering, reports detections.
    /// Independent of <see cref="Enabled"/> and of any web policy — on whenever installed.
    /// </summary>
    public bool AvEnforce { get; private set; } = true;
    public int AvGuardSec { get; init; } = 30;
    public int AvStatusSec { get; init; } = 300;
    /// <summary>Run a Defender quick scan when none completed in this many hours (0 = off).</summary>
    public int AvQuickScanHours { get; init; } = 24;
    /// <summary>Run a Defender full scan when none completed in this many days (0 = off).</summary>
    public int AvFullScanDays { get; init; } = 7;
    /// <summary>Defender exclusions IT approved (<c>;</c>-separated). Every other exclusion is removed.</summary>
    public IReadOnlyList<string> AvAllowedExclusions { get; init; } = [];

    /// <summary>
    /// Advanced hardening: Attack Surface Reduction (ASR) rules, email scanning, catch-up
    /// scans, scan CPU cap, quarantine retention, signature-before-scan, and system
    /// exploit-protection mitigations. Enforced + drift-reported like the real-time settings.
    /// </summary>
    public bool AvHardening { get; init; } = true;
    /// <summary>ASR rules in Audit (report-only) instead of Block mode — safer initial rollout.</summary>
    public bool AvAsrAudit { get; init; } = false;
    /// <summary>Controlled Folder Access (anti-ransomware on user folders). Opt-in: can block legit writes.</summary>
    public bool AvControlledFolderAccess { get; init; } = false;
    /// <summary>When CFA is on, run it in Audit mode (report-only) instead of Block.</summary>
    public bool AvCfaAudit { get; init; } = true;
    /// <summary>Max average CPU load during a scan (1-100; 0 = leave Defender default).</summary>
    public int AvScanCpuLimit { get; init; } = 50;
    /// <summary>Days before quarantined items are auto-purged (0 = leave Defender default).</summary>
    public int AvQuarantinePurgeDays { get; init; } = 30;

    /// <summary>
    /// Offline Windows + Defender updates from the server's updates folder (<see cref="OsUpdateWorker"/>).
    /// Per-PC emergency switch only (ALPHA_OS_UPDATES); nothing happens while the server folder is empty.
    /// </summary>
    public bool OsUpdates { get; init; } = true;

    /// <summary>Chrome-like silent updater (LocalSystem). Independent of <see cref="Enabled"/>.</summary>
    public bool UpdateEnabled { get; init; } = true;
    public int UpdateCheckIntervalSec { get; init; } = 60;
    public bool UpdateAutoInstall { get; init; } = true;
    /// <summary>
    /// Spread silent downloads across this many seconds (stable per-machine hash) so a
    /// fleet does not stampede <c>/downloads</c>. GUI force uses a short window (≤30s).
    /// </summary>
    public int UpdateDownloadJitterSec { get; init; } = 3600;

    public string DbPath => Path.Combine(DataDir, "dlp.db");
    public string PolicyDir => Path.Combine(DataDir, "policy");
    /// <summary>Sibling of dlp/: <c>%ProgramData%\&lt;mutex&gt;\updates</c>.</summary>
    public string UpdatesDir => UpdatePaths.RootDir;

    public static DlpConfig FromEnvironment()
    {
        var defaultDir = DlpDataPaths.DlpRoot;
        var defaultPipe = ServiceIdentity.DlpPipeName;

        var cfg = new DlpConfig
        {
            // Fail-closed ship default: blockers arm unless explicitly disabled.
            Enabled = GetBool("ALPHA_DLP_ENABLED", true),
            ServerUrl = ServerUrlNormalizer.Normalize(
                Environment.GetEnvironmentVariable("ALPHA_SERVER_URL")),
            DeviceToken = Environment.GetEnvironmentVariable("ALPHA_DEVICE_TOKEN") ?? "",
            DataDir = Environment.GetEnvironmentVariable("ALPHA_DLP_DATA_DIR") is { Length: > 0 } d
                ? d
                : defaultDir,
            // Backup only (publish wakes the PC at once): 10 s so a policy is never > 10 s late.
            PolicyPollSec = GetInt("ALPHA_DLP_POLICY_POLL_SEC", 10),
            EnforceTickSec = Math.Clamp(GetInt("ALPHA_DLP_ENFORCE_TICK_SEC", 60), 5, 120),
            // Apps already running when app blocking turns on are closed within 10 s.
            AppSweepSec = Math.Max(5, GetInt("ALPHA_DLP_APP_SWEEP_SEC", 10)),
            DnsPinSec = Math.Max(1, GetInt("ALPHA_DLP_DNS_PIN_SEC", 10)),
            TcpKillSec = Math.Max(5, GetInt("ALPHA_DLP_TCP_KILL_SEC", 30)),
            PortGuardSec = Math.Max(2, GetInt("ALPHA_DLP_PORT_GUARD_SEC", 15)),
            DeleteRecheckSec = Math.Max(30, GetInt("ALPHA_DLP_DELETE_RECHECK_SEC", 600)),
            AlertSyncSec = GetInt("ALPHA_DLP_ALERT_SYNC_SEC", 60),
            UsbBlock = GetBool("ALPHA_DLP_USB_BLOCK", true),
            WebBlock = GetBool("ALPHA_DLP_WEB_BLOCK", true),
            NetworkLockdown = GetBool("ALPHA_DLP_NETWORK_LOCKDOWN", true),
            AppBlock = GetBool("ALPHA_DLP_APP_BLOCK", true),
            PortBlock = GetBool("ALPHA_DLP_PORT_BLOCK", true),
            DeleteBlock = GetBool("ALPHA_DLP_DELETE_BLOCK", true),
            FileTransferBlock = GetBool("ALPHA_DLP_FILE_TRANSFER_BLOCK", true),
            StartupBlock = GetBool("ALPHA_DLP_STARTUP_BLOCK", true),
            WallpaperEnforce = GetBool("ALPHA_DLP_WALLPAPER", true),
            SingleSession = GetBool("ALPHA_DLP_SINGLE_SESSION", true),
            SingleSessionGraceSec = Math.Clamp(GetInt("ALPHA_DLP_SINGLE_SESSION_GRACE_SEC", 120), 30, 3600),
            HideSwitchUser = GetBool("ALPHA_DLP_HIDE_SWITCH_USER", false),
            SwitchImmediate = GetBool("ALPHA_DLP_SWITCH_IMMEDIATE", true),
            LogonHours = GetBool("ALPHA_DLP_LOGON_HOURS", true),
            CameraGate = GetBool("ALPHA_DLP_CAMERA_GATE", true),
            CameraGatePollSec = Math.Clamp(GetInt("ALPHA_DLP_CAMERA_GATE_POLL_SEC", 60), 15, 3600),
            SingleSessionExemptUsers = (Environment.GetEnvironmentVariable("ALPHA_DLP_SINGLE_SESSION_EXEMPT_USERS") ?? "")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            LoginReboot = GetBool("ALPHA_DLP_LOGIN_REBOOT", true),
            LoginRebootDelaySec = Math.Clamp(GetInt("ALPHA_DLP_LOGIN_REBOOT_DELAY_SEC", 5), 5, 120),
            MaxLocalAlerts = GetInt("ALPHA_DLP_MAX_LOCAL_ALERTS", 50_000),
            DedupSec = GetInt("ALPHA_DLP_DEDUP_SEC", 300),
            PipeName = Environment.GetEnvironmentVariable("ALPHA_DLP_PIPE_NAME") is { Length: > 0 } p
                ? p
                : defaultPipe,
            WatchdogEnabled = GetBool("ALPHA_DLP_WATCHDOG", true),
            WatchdogPollSec = GetInt("ALPHA_DLP_WATCHDOG_POLL_SEC", 8),
            AvEnforce = GetBool("ALPHA_AV_ENFORCE", true),
            AvGuardSec = GetInt("ALPHA_AV_GUARD_SEC", 30),
            AvStatusSec = GetInt("ALPHA_AV_STATUS_SEC", 300),
            AvQuickScanHours = GetIntAllowZero("ALPHA_AV_QUICK_SCAN_HOURS", 24),
            AvFullScanDays = GetIntAllowZero("ALPHA_AV_FULL_SCAN_DAYS", 7),
            AvAllowedExclusions = (Environment.GetEnvironmentVariable("ALPHA_AV_ALLOWED_EXCLUSIONS") ?? "")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            AvHardening = GetBool("ALPHA_AV_HARDENING", true),
            AvAsrAudit = GetBool("ALPHA_AV_ASR_AUDIT", false),
            AvControlledFolderAccess = GetBool("ALPHA_AV_CFA", false),
            AvCfaAudit = GetBool("ALPHA_AV_CFA_AUDIT", true),
            AvScanCpuLimit = GetIntAllowZero("ALPHA_AV_SCAN_CPU_LIMIT", 50),
            AvQuarantinePurgeDays = GetIntAllowZero("ALPHA_AV_QUARANTINE_PURGE_DAYS", 30),
            // Mirror client defaults: on unless explicitly disabled.
            OsUpdates = GetBool("ALPHA_OS_UPDATES", true),
            UpdateEnabled = GetBool("ALPHA_UPDATE_ENABLED", true),
            UpdateCheckIntervalSec = Math.Max(15, GetInt("ALPHA_UPDATE_CHECK_INTERVAL_SEC", 60)),
            UpdateAutoInstall = GetBool("ALPHA_UPDATE_AUTO_INSTALL", true),
            UpdateDownloadJitterSec = Math.Max(0, GetIntAllowZero("ALPHA_UPDATE_DOWNLOAD_JITTER_SEC", 3600)),
        };
        cfg.RefreshCredentials();
        return cfg;
    }

    /// <summary>
    /// Re-read device.auth / tracker SQLite / env so workers pick up a post-boot login.
    /// Tracker SQLite is preferred when present — a stale <c>device.auth</c> after reinstall
    /// was causing 401 on policy pull and antivirus sync while the tracker itself synced OK.
    /// </summary>
    public void RefreshCredentials()
    {
        if (DeviceCredentialStore.TryLoad(out var fileUrl, out var fileTok))
        {
            var normalizedFile = ServerUrlNormalizer.Normalize(fileUrl);
            if (!string.IsNullOrWhiteSpace(normalizedFile))
                ServerUrl = normalizedFile;
            if (!string.IsNullOrWhiteSpace(fileTok))
                DeviceToken = fileTok;
        }

        // Prefer the live tracker DB token when it differs or file was empty.
        if (TrackerTokenProbe.TryReadNewest(out var dbTok, out _))
        {
            if (string.IsNullOrWhiteSpace(DeviceToken) ||
                !string.Equals(DeviceToken, dbTok, StringComparison.Ordinal))
                DeviceToken = dbTok;
        }

        var envUrl = ServerUrlNormalizer.Normalize(
            Environment.GetEnvironmentVariable("ALPHA_SERVER_URL"));
        var envTok = Environment.GetEnvironmentVariable("ALPHA_DEVICE_TOKEN") ?? "";
        // service.env (ALPHA_SERVER_URL) is rewritten by the installer on every install / update,
        // so it carries the server's CURRENT address. It wins over device.auth, which the tracker
        // app wrote earlier and may still hold an old address after the server moved (e.g.
        // 192.168.50.253 -> 10.60.30.40): otherwise the PC keeps calling a server that is gone.
        if (!string.IsNullOrWhiteSpace(envUrl))
            ServerUrl = envUrl;
        if (string.IsNullOrWhiteSpace(DeviceToken) && !string.IsNullOrWhiteSpace(envTok))
            DeviceToken = envTok;

        ServerUrl = ServerUrlNormalizer.Normalize(ServerUrl);
        if (!string.IsNullOrWhiteSpace(DeviceToken))
            Environment.SetEnvironmentVariable("ALPHA_DEVICE_TOKEN", DeviceToken);
    }

    /// <summary>
    /// Re-read local blocker kill-switches from the process environment (after
    /// <see cref="EnvBootstrap.SyncServiceEnvAfterPolicyApply"/> reloads <c>service.env</c>).
    /// </summary>
    public void RefreshLocalSwitches()
    {
        Enabled = GetBool("ALPHA_DLP_ENABLED", true);
        UsbBlock = GetBool("ALPHA_DLP_USB_BLOCK", true);
        WebBlock = GetBool("ALPHA_DLP_WEB_BLOCK", true);
        NetworkLockdown = GetBool("ALPHA_DLP_NETWORK_LOCKDOWN", true);
        AppBlock = GetBool("ALPHA_DLP_APP_BLOCK", true);
        PortBlock = GetBool("ALPHA_DLP_PORT_BLOCK", true);
        DeleteBlock = GetBool("ALPHA_DLP_DELETE_BLOCK", true);
        FileTransferBlock = GetBool("ALPHA_DLP_FILE_TRANSFER_BLOCK", true);
        StartupBlock = GetBool("ALPHA_DLP_STARTUP_BLOCK", true);
        WallpaperEnforce = GetBool("ALPHA_DLP_WALLPAPER", true);
        SingleSession = GetBool("ALPHA_DLP_SINGLE_SESSION", true);
        SingleSessionGraceSec = Math.Clamp(GetInt("ALPHA_DLP_SINGLE_SESSION_GRACE_SEC", 120), 30, 3600);
        HideSwitchUser = GetBool("ALPHA_DLP_HIDE_SWITCH_USER", false);
        SwitchImmediate = GetBool("ALPHA_DLP_SWITCH_IMMEDIATE", true);
        LogonHours = GetBool("ALPHA_DLP_LOGON_HOURS", true);
        CameraGate = GetBool("ALPHA_DLP_CAMERA_GATE", true);
        LoginReboot = GetBool("ALPHA_DLP_LOGIN_REBOOT", true);
        AvEnforce = GetBool("ALPHA_AV_ENFORCE", true);
        CameraGatePollSec = Math.Clamp(GetInt("ALPHA_DLP_CAMERA_GATE_POLL_SEC", CameraGatePollSec), 15, 3600);
        SingleSessionExemptUsers = (Environment.GetEnvironmentVariable("ALPHA_DLP_SINGLE_SESSION_EXEMPT_USERS") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var poll = GetInt("ALPHA_DLP_POLICY_POLL_SEC", PolicyPollSec);
        if (poll > 0) PolicyPollSec = poll;
        var enforce = GetInt("ALPHA_DLP_ENFORCE_TICK_SEC", EnforceTickSec);
        if (enforce > 0) EnforceTickSec = Math.Clamp(enforce, 5, 120);
        var appSweep = GetInt("ALPHA_DLP_APP_SWEEP_SEC", AppSweepSec);
        if (appSweep > 0) AppSweepSec = Math.Max(5, appSweep);
        var dnsPin = GetInt("ALPHA_DLP_DNS_PIN_SEC", DnsPinSec);
        if (dnsPin > 0) DnsPinSec = Math.Max(1, dnsPin);
        var tcpKill = GetInt("ALPHA_DLP_TCP_KILL_SEC", TcpKillSec);
        if (tcpKill > 0) TcpKillSec = Math.Max(5, tcpKill);
        var portGuard = GetInt("ALPHA_DLP_PORT_GUARD_SEC", PortGuardSec);
        if (portGuard > 0) PortGuardSec = Math.Max(2, portGuard);
        var deleteRecheck = GetInt("ALPHA_DLP_DELETE_RECHECK_SEC", DeleteRecheckSec);
        if (deleteRecheck > 0) DeleteRecheckSec = Math.Max(30, deleteRecheck);
        var alert = GetInt("ALPHA_DLP_ALERT_SYNC_SEC", AlertSyncSec);
        if (alert > 0) AlertSyncSec = alert;

        // Re-apply last published org flags after env reload (hybrid AND / frontend override).
        ApplyClientFlags(ClientFlagsStore.Current);
    }

    /// <summary>
    /// Merge org <c>clientFlags</c> from the published policy.
    /// Frontend policies: server value wins. Hybrid: <c>env AND server</c> (local kill-switch still works).
    /// </summary>
    internal void ApplyClientFlags(ClientFlags? flags)
    {
        if (flags is null) return;

        UsbBlock = flags.UsbBlock;
        FileTransferBlock = flags.FileTransferBlock;
        NetworkLockdown = flags.NetworkLockdown;
        AppBlock = flags.AppBlock;
        LoginReboot = flags.LoginReboot;
        LogonHours = flags.LogonHours;

        // Rule-set switches (server wins only when it sends them).
        if (flags.WebBlock is bool web) WebBlock = web;
        if (flags.PortBlock is bool port) PortBlock = port;
        if (flags.DeleteBlock is bool del) DeleteBlock = del;
        if (flags.StartupBlock is bool startup) StartupBlock = startup;
        if (flags.SingleSession is bool single) SingleSession = single;
        DownloadBlock = flags.DownloadBlock;
        UploadBlock = flags.UploadBlock;

        Enabled = Enabled && flags.DlpEnabled;
        AvEnforce = AvEnforce && flags.Antivirus;
        CameraGate = CameraGate && flags.CameraGate;
    }

    private static bool GetBool(string key, bool fallback)
    {
        var v = Environment.GetEnvironmentVariable(key);
        if (string.IsNullOrWhiteSpace(v)) return fallback;
        return v is "1" or "true" or "TRUE" or "yes" or "YES";
    }

    private static int GetIntAllowZero(string key, int fallback)
    {
        var v = Environment.GetEnvironmentVariable(key);
        return int.TryParse(v, out var n) && n >= 0 ? n : fallback;
    }

    private static int GetInt(string key, int fallback)
    {
        var v = Environment.GetEnvironmentVariable(key);
        return int.TryParse(v, out var n) && n > 0 ? n : fallback;
    }
}
