using System.Reflection;

namespace client.Configuration;

public class AppConfig
{
    private string _clientId = string.Empty;
    public string ClientId
    {
        get => string.IsNullOrWhiteSpace(_clientId) ? (_clientId = GenerateMachineId()) : _clientId;
        set => _clientId = value;
    }
    public string DbPath { get; init; } = "data/alpha_tracker.db";
    public string? DbEncryptionKey { get; init; }
    public int CollectIntervalSec { get; init; } = 30;
    public string LogLevel { get; init; } = "Info";
    public string? ServerUrl { get; init; }
    public string? ApiKey { get; init; }

    // Browser journey (Option B — accessibility-based; see Core/BrowserAccessibility)
    public bool BrowserTrackingEnabled { get; init; } = true;
    public int BrowserAccessibilityPollSec { get; init; } = 3;   // how often the OS accessibility tree is polled
    public int BrowserJourneyIdleMinutes { get; init; } = 15;    // close journeys after this many idle minutes
    public bool BrowserCaptureIncognito { get; init; } = false;  // store incognito URLs (legal review required; default off)

    // Browser journey URL fallback — reads the browser's OWN profile history DB when the
    // a11y tree cannot expose the omnibox URL (Linux Chrome 136+ / snap Firefox). Works
    // while the browser runs; no restart, no flag, no extension.
    public bool BrowserHistoryEnabled { get; init; } = true;
    public int BrowserHistoryPollSec { get; init; } = 10;        // how often history DBs are re-scanned/re-read

    // File Explorer journey tracking (Desktop Event Bus — AT-SPI on Linux, Shell COM
    // on Windows, FileSystemWatcher + recent-files on every platform). Captures file
    // manager navigations + file create/rename/delete into app_items journeys.
    public bool FileJourneyEnabled { get; init; } = true;

    // USB / peripheral hotplug tracking (synced to the server since 2026-08-11;
    // never deleted client-side)
    public bool HardwareDevicesEnabled { get; init; } = true;
    /// <summary>Full port/interface inventory scan (Hardware & Port Control).</summary>
    public bool PortScanEnabled { get; init; } = true;

    // Software inventory — 100% EVENT-DRIVEN detection via InstalledSoftwareWatcher: it watches
    // the OS install locations (.desktop dirs, dpkg state, Start Menu, /Applications, package-
    // manager dirs) and triggers an instant rescan when software is installed/uninstalled through
    // terminal / software center / control panel / cmd / powershell / manual file delete. NO
    // minute-based periodic scan (user rule 2026-08-10).
    public bool InventoryWatchEnabled { get; init; } = true;

    // ─── Sync engine (dedicated SyncService background loop) ───
    // Collection NEVER blocks on the network anymore: SyncService drains unsent SQLite rows on
    // its own loop, in chunks bounded by BOTH row count and serialized payload bytes, with a
    // politeness pause between chunks and exponential backoff on failure. A 50k+ row backlog
    // drains in minutes without spiking CPU or adding latency to collection.
    public int SyncIntervalSec { get; init; } = 60;          // min wait between drain passes when idle
    public int SyncMaxRows { get; init; } = 1000;            // max rows per chunk
    public int SyncMaxBytes { get; init; } = 1_000_000;      // max serialized payload bytes per chunk (~1MB)
    public int SyncChunkDelayMs { get; init; } = 150;        // politeness pause between chunks
    public int SyncMaxDurationSec { get; init; } = 300;      // per-pass time budget — a huge backlog never monopolizes CPU
    public int SyncBackoffMaxSec { get; init; } = 300;       // exponential-backoff ceiling on failure (5 min)
    public bool SyncCompression { get; init; } = true;       // gzip request bodies (server: middleware.Decompress)
    public int SyncRetentionHours { get; init; } = 24;       // retention: synced app_items/app_sessions older than this are deleted client-side
    /// <summary>
    /// Max random delay (seconds) before the first post-login sync drain.
    /// Spreads 09:00 login storms across ~N seconds so 1000 agents do not hit the API in the same second.
    /// 0 = immediate (legacy behaviour).
    /// </summary>
    public int SyncLoginJitterSec { get; init; } = 120;
    // Account removal (R4, 2026-10-19): how long `client --remove-account` waits for the
    // final drain before wiping anyway. Bounded so a huge backlog / offline machine can
    // never block removal forever (Removal always proceeds; the unsent rows are the
    // operator's explicit trade-off and are reported).
    public int RemoveAccountSyncTimeoutSec { get; init; } = 120;

    // ─── Time & Attendance (Phase 1, finalplan §3) ───
    // Idle thresholds (A.4): when does "idle" start, and how often to poll the OS
    // idle source. The away threshold is reserved for A.8's status computation.
    public bool TaEnabled { get; init; } = true;
    /// <summary>
    /// How often the tracker re-pulls the employee's shift (ALPHA_TA_SCHEDULE_SYNC_SEC, 60–21600).
    /// Short by default: the face lock and end-of-shift sign-out act on this cache, so a shift edit
    /// on the web must reach the PC within minutes, not hours. The request is one small GET.
    /// </summary>
    public int ScheduleSyncSec { get; init; } = 300;
    public int IdleThresholdSeconds { get; init; } = 120;   // when does "idle" start
    public int IdleAwayThresholdSeconds { get; init; } = 600; // when does "away" start (A.8)
    public int IdlePollSeconds { get; init; } = 30;         // poll cadence
    public int LockHysteresisSeconds { get; init; } = 30;   // screen_lock dedup window
    public int EventAggregationWindowSec { get; init; } = 300; // 5-min sync buckets (S1)
    public int TaMaxLocalRows { get; init; } = 50_000;       // unsynced row ceiling (S6)
    /// <summary>Spawn <c>--timedatewarning</c> when clock/timezone is wrong (default on with T&amp;A).</summary>
    public bool TimeDateWarnEnabled { get; init; } = true;
    /// <summary>Hours between clock/timezone health checks (default 1). First check runs at start.</summary>
    public int TimeDateCheckHours { get; init; } = 1;
    /// <summary>Absolute skew vs server UTC (seconds) that triggers the warning (default 60).</summary>
    public int TimeDateSkewSec { get; init; } = 60;
    /// <summary>After Dismiss, do not re-spawn the warning window for this many hours (default 4).</summary>
    public int TimeDateCooldownHours { get; init; } = 4;

    // ─── Face verify (Windows --face-verify soft gate) ───
    /// <summary>Spawn face verify on every Windows session start (boot restore / login).</summary>
    public bool FaceVerifyEnabled { get; init; } = true;
    /// <summary>Cosine threshold vs L2 embeddings (calibrate per office webcams).</summary>
    /// <summary>Strict cosine floor ≥ 0.8 vs L2 buffalo_l embeddings (first + simple).</summary>
    public double FaceMatchThreshold { get; init; } = 0.8;
    /// <summary>
    /// While soft-lock is open, kill non-critical user-session apps so CPU/GPU go to verify.
    /// Never kills shell / DLP / tracker. Default true.
    /// </summary>
    public bool FaceVerifyKillApps { get; init; } = false;
    /// <summary>Face soft-lock only unlocks inside the employee's shift (ALPHA_FACE_SHIFT_GATE).</summary>
    public bool FaceShiftGate { get; init; } = true;
    /// <summary>Minutes before shift start that unlock is allowed (ALPHA_FACE_SHIFT_EARLY_MIN, 0–240).</summary>
    public int FaceShiftEarlyMinutes { get; init; }
    /// <summary>Sign the employee out of Windows when their shift ends (ALPHA_SHIFT_END_SIGNOUT).</summary>
    public bool ShiftEndSignOut { get; init; } = true;
    /// <summary>
    /// ONNX IntraOp threads for soft-lock (default 2). InterOp is always 1.
    /// Caps CPU peg on weak dual/quad-core office PCs.
    /// </summary>
    public int FaceOrtThreads { get; init; } = 2;
    /// <summary>
    /// Milliseconds between soft-lock camera match attempts (default 500 ≈ 2/sec).
    /// </summary>
    public int FaceVerifyLoopMs { get; init; } = 500;
    /// <summary>Soft-lock live preview FPS (default 15; independent of match loop).</summary>
    public int FacePreviewFps { get; init; } = 15;
    /// <summary>
    /// Optional HTTP URL override for buffalo_l recognition ONNX. Default: DeviceAuth download
    /// of det_10g + w600k_r50 from GET /face-models/packages/{buffalo-l-det|buffalo-l-rec}.
    /// </summary>
    public string? FaceBuffaloRecUrl { get; init; }

    // ─── GPS & Location (Phase 3, finalplan §16) ───
    // Default OFF — requires OS location permission + employee consent.
    public bool LocationEnabled { get; init; } = false;
    public int LocationPollSec { get; init; } = 300;         // 5 min — not continuous GPS
    /// <summary>When false, only OS GPS/WiFi fixes are stored — no coarse IP geolocation.</summary>
    public bool LocationIpFallback { get; init; } = false;

    // ─── Live stream (WebRTC SFU screen preview) ───
    // Outbound signaling WS to /live-stream/push + WebRTC publish. Media flows
    // only after the server sends start (an admin is watching). Default OFF.
    public bool StreamEnabled { get; init; } = false;
    public int StreamFps { get; init; } = 12;
    /// <summary>Capture scale cap. Hard-capped at 1920 — 4K burns bits without looking sharper on VP8.</summary>
    public int StreamMaxWidth { get; init; } = 1920;
    /// <summary>
    /// VP8 target bitrate. With ~1s keyframes (P-frames between), 6–8 Mbps
    /// is enough for sharp Full-HD screen text. Cap 15000.
    /// </summary>
    public int StreamMaxBitrateKbps { get; init; } = 12000;
    /// <summary>
    /// Seconds between forced VP8 keyframes. Default 1. Do NOT set to 0 —
    /// all-I-frame encode starves the bitrate budget and looks blocky.
    /// </summary>
    public int StreamKeyframeIntervalSec { get; init; } = 3;
    /// <summary>VP8 encoder threads; 0 = auto (cores - 1, max 4).</summary>
    public int StreamEncodeThreads { get; init; } = 0;
    /// <summary>
    /// Minimum measured uplink (kbps) required before publishing. Below this
    /// the client skips publish and logs — avoids silent slideshow on thin links.
    /// </summary>
    public int StreamMinUplinkKbps { get; init; } = 300;
    /// <summary>
    /// libvpx GLagInFrames (altref). Default 0 = lowest latency for live preview;
    /// set ALPHA_STREAM_VP8_LAG_FRAMES=1 after A/B on a real stream if compression wins.
    /// </summary>
    public int StreamVp8LagFrames { get; init; } = 0;
    /// <summary>
    /// Dev/QA only: artificial delay (ms) after each SendVideo so ABR degrade can be
    /// exercised without NIC throttling. 0 = off. Never leave non-zero in fleet config.enc.
    /// </summary>
    public int StreamDebugSendDelayMs { get; init; } = 0;
    /// <summary>Default stream capture target: "split" (half screen + half cam), "webcam", or "screen".</summary>
    public string StreamDefaultSource { get; init; } = "split";

    // ─── Shift Webcam Monitor ───
    /// <summary>
    /// When enabled, the employee's webcam stays on during their shift and feeds live view.
    /// Default ON on Windows; off when ALPHA_WEBCAM_ENABLED=false.
    /// </summary>
    public bool WebcamEnabled { get; init; } = true;
    public int WebcamFps { get; init; } = 15;
    /// <summary>Webcam picture size asked from the camera (ScreenGuard v3.1 handover: 1280x720). <c>ALPHA_WEBCAM_WIDTH</c> / <c>_HEIGHT</c>.</summary>
    public int WebcamWidth { get; init; } = 1280;
    public int WebcamHeight { get; init; } = 720;
    /// <summary>false (default) = webcam on for the whole shift, off outside it; true = on 24/7 while logged in.</summary>
    public bool WebcamAlwaysOn { get; init; } = false;
    /// <summary>Split view: webcam inset width as % of the frame (screen fills the rest).</summary>
    public int StreamSplitCamPercent { get; init; } = 25;

    // ─── ScreenGuard: phone-capture detection + P01 face session on the shift webcam ───
    public bool ScreenGuardEnabled { get; init; } = true;
    /// <summary>Frames analysed per second (CPU budget; the webcam itself runs at ALPHA_WEBCAM_FPS).</summary>
    public double ScreenGuardFps { get; init; } = 2.0;
    public double ScreenGuardThreshold { get; init; } = 0.50;
    // v3.1 4-class detector (face, phone, wristwatch, earbuds): base floor, then one threshold per class.
    public double ScreenGuardStage1MinConf { get; init; } = 0.10;
    public double ScreenGuardFaceConf { get; init; } = 0.28;
    /// <summary>Phone box confidence (v3.1 class_conf.phone).</summary>
    public double ScreenGuardPhoneConf { get; init; } = 0.28;
    public double ScreenGuardWatchConf { get; init; } = 0.20;
    public double ScreenGuardEarbudsConf { get; init; } = 0.25;
    /// <summary>A "phone" that the COCO model says is a computer mouse is SAFE (runs only when a phone is seen).</summary>
    public bool ScreenGuardMouseVeto { get; init; } = true;
    public double ScreenGuardMouseVetoConf { get; init; } = 0.25;
    /// <summary>Zoom on the employee's wrists (pose) when the full picture finds no watch.</summary>
    public bool ScreenGuardWristZoom { get; init; } = true;
    public double ScreenGuardWristZoomConf { get; init; } = 0.25;
    public int ScreenGuardWatchStreakOn { get; init; } = 2;
    public int ScreenGuardWatchStreakOff { get; init; } = 5;
    public int ScreenGuardEarbudsStreakOn { get; init; } = 3;
    public int ScreenGuardEarbudsStreakOff { get; init; } = 3;
    /// <summary>Phones further than this from the webcam are ignored (cm, from the face size like the face lock). 0 = off.</summary>
    public double ScreenGuardMaxDistanceCm { get; init; } = 70;
    /// <summary>People / phones closer than this (cm) are ignored too. 0 = no near limit.</summary>
    public double ScreenGuardMinDistanceCm { get; init; } = 50;
    /// <summary>Lock when 2+ faces are within the detection distance at once.</summary>
    public bool ScreenGuardLockOnMultipleFaces { get; init; } = true;
    /// <summary>Lock when the face in front is not the logged-in employee (needs the login face templates).</summary>
    public bool ScreenGuardLockOnUnknownPerson { get; init; } = true;
    /// <summary>Camera covered (hand / tape / paper on the lens) -> admin-unlock ScreenGuard lock + alert.</summary>
    public bool ScreenGuardLockOnCameraBlocked { get; init; } = true;
    /// <summary>Picture must stay covered this long (seconds) - skips one dark frame while the camera adjusts.</summary>
    public double ScreenGuardCameraBlockedSec { get; init; } = 1.0;
    /// <summary>Average brightness (0-255) below this = covered / black picture.</summary>
    public double ScreenGuardCameraDarkMean { get; init; } = 35;
    /// <summary>Picture detail (edge strength) below this = covered (a hand on the lens is one smooth blur).</summary>
    public double ScreenGuardCameraBlurMax { get; init; } = 6;
    public int ScreenGuardStreakOn { get; init; } = 3;
    public int ScreenGuardStreakOff { get; init; } = 3;
    /// <summary>Seconds the phone must stay in capture position before alerting (converted to frames by real speed).</summary>
    public double ScreenGuardAlertHoldSec { get; init; } = 0;
    /// <summary>Phone pipeline runs only when the picture changes (16×12 grey cell diff ≥ this) — 0 = every frame.</summary>
    public double ScreenGuardMotionThreshold { get; init; } = 0;
    /// <summary>Run the phone pipeline at least this often even when nothing moves.</summary>
    public double ScreenGuardIdleCaptureSec { get; init; } = 5.0;
    /// <summary>Max share of time ScreenGuard computes (rest = idle) — keeps CPU for live stream + apps.</summary>
    public double ScreenGuardMaxCpuDuty { get; init; } = 0.5;
    public int ScreenGuardOpenCvThreads { get; init; } = 1;
    /// <summary>Keep ScreenGuard detecting (24/7) while the face lock / Face Gate is on screen, instead
    /// of pausing for it. The CPU-duty budget still protects the face check. <c>ALPHA_SCREENGUARD_DURING_FACELOCK</c>.</summary>
    public bool ScreenGuardDuringFaceLock { get; init; } = true;
    /// <summary>On a capture alert lock the screen with a warning; only an admin can unlock (web).</summary>
    public bool ScreenGuardLockOnAlert { get; init; } = true;
    /// <summary>
    /// Any phone seen by the webcam (within the detection area) is an alert on the FIRST check —
    /// no "is it pointed at the screen" score, no streak. <c>ALPHA_SCREENGUARD_LOCK_ON_ANY_PHONE</c>.
    /// </summary>
    public bool ScreenGuardLockOnAnyPhone { get; init; } = true;
    /// <summary>v3.1 handover phone rule: every phone that is not a mouse is a PHONE hit (no desk / ear rules, no
    /// capture score); the alert fires after STREAK_ON hits in a row. <c>ALPHA_SCREENGUARD_MERGED_PHONE</c> (default true).</summary>
    public bool ScreenGuardMergedPhone { get; init; } = true;
    public double ScreenGuardSnapshotCooldownSec { get; init; } = 3.0;
    public double ScreenGuardPrimaryMinHFrac { get; init; } = 0.14;
    public double ScreenGuardAbsentGraceSec { get; init; } = 1.5;
    public double ScreenGuardReidThreshold { get; init; } = 0.38;
    public bool ScreenGuardRecordSession { get; init; }
    public bool ScreenGuardSaveClips { get; init; } = true;
    public bool ScreenGuardPoseOverlay { get; init; } = true;
    /// <summary>
    /// Phone worker CPU threads. 0 = auto: half of this PC's logical processors
    /// (<c>ALPHA_SCREENGUARD_ORT_THREADS=auto</c>, the default). A number = exactly that many.
    /// </summary>
    public int ScreenGuardOrtThreads { get; init; }
    /// <summary>
    /// SCRFD det_10g input size for ScreenGuard's face check (<c>ALPHA_SCREENGUARD_FACE_DET_SIZE</c>,
    /// multiple of 32, 160..640). 640 = same as the face lock; smaller is faster on weak CPUs.
    /// </summary>
    public int ScreenGuardFaceDetSize { get; init; } = 640;
    /// <summary>No webcam frame for this long (shift ended / camera off) closes the session.</summary>
    public int ScreenGuardSessionIdleSec { get; init; } = 60;
    public int ScreenGuardLocalRetentionDays { get; init; } = 7;
    public int ScreenGuardSyncPollSec { get; init; } = 15;
    /// <summary>P01 = the logged-in employee's enrolled login face (face lock templates), not the first face seen.</summary>
    public bool ScreenGuardUseLoginFace { get; init; } = true;
    /// <summary>Cosine (buffalo_l 512-D) a webcam face needs vs the login templates to count as P01.</summary>
    public double ScreenGuardLoginFaceThreshold { get; init; } = 0.45;

    // ─── Offline-first screenshots (capture local → sync upload) ───
    public bool ScreenshotEnabled { get; init; } = true;
    public int ScreenshotIntervalSec { get; init; } = 30;
    public int ScreenshotMaxWidth { get; init; } = 1280;
    public int ScreenshotWebpQuality { get; init; } = 75;
    public int ScreenshotMaxPending { get; init; } = 5000;
    public int ScreenshotMaxPendingMb { get; init; } = 2048;
    public int ScreenshotSyncBatch { get; init; } = 5;
    public int ScreenshotSyncPollSec { get; init; } = 15;

    // ─── Control WebSocket (presence / keep-alive channel) ───
    // Long-lived outbound WS to GET /api/v1/ws (DeviceAuth). Independent of
    // LiveStreamClient. Default OFF — fleet opt-in + config.enc bake required.
    public bool WsEnabled { get; init; } = false;
    public int WsPingSec { get; init; } = 30;
    public int WsReconnectBaseSec { get; init; } = 2;

    // ─── Self-update (public releases bridge on ALPHA_SERVER_URL) ───
    // GET {ServerUrl}/api/v1/releases + GET /api/v1/downloads/:assetId.
    // Installers come from the API host's setup/ folder (RELEASES_DIR).
    public bool UpdateEnabled { get; init; } = true;          // master switch for all update behaviour
    public int UpdateCheckIntervalSec { get; init; } = 60;    // seconds between background checks against the server
    public bool UpdateAutoInstall { get; init; } = true;      // auto-download+install when a check finds a newer version

    public static AppConfig FromEnv()
    {
        return new AppConfig
        {
            ClientId = GetEnv("ALPHA_CLIENT_ID") ?? GenerateMachineId(),
            DbPath = GetEnv("ALPHA_DB_PATH") ?? "data/alpha_tracker.db",
            DbEncryptionKey = GetEnv("ALPHA_DB_ENCRYPTION_KEY"),
            CollectIntervalSec = int.TryParse(GetEnv("ALPHA_COLLECT_INTERVAL_SEC"), out var sec) ? sec : 30,
            LogLevel = GetEnv("ALPHA_LOG_LEVEL") ?? "Info",
            ServerUrl = GetEnv("ALPHA_SERVER_URL") ?? GetDefaultServerUrl(),
            ApiKey = GetEnv("ALPHA_API_KEY"),
            BrowserTrackingEnabled = GetEnv("ALPHA_BROWSER_TRACKING_ENABLED") is not ("0" or "false" or "False"),
            BrowserAccessibilityPollSec = int.TryParse(GetEnv("ALPHA_BROWSER_ACCESSIBILITY_POLL_SECONDS"), out var poll) ? poll : 3,
            BrowserJourneyIdleMinutes = int.TryParse(GetEnv("ALPHA_BROWSER_JOURNEY_IDLE_MINUTES"), out var idle) ? idle : 15,
            BrowserCaptureIncognito = GetEnv("ALPHA_BROWSER_CAPTURE_INCOGNITO") is ("1" or "true" or "True"),
            BrowserHistoryEnabled = GetEnv("ALPHA_BROWSER_HISTORY_ENABLED") is not ("0" or "false" or "False"),
            BrowserHistoryPollSec = int.TryParse(GetEnv("ALPHA_BROWSER_HISTORY_POLL_SECONDS"), out var histPoll) ? histPoll : 10,
            FileJourneyEnabled = GetEnv("ALPHA_FILE_JOURNEY_ENABLED") is not ("0" or "false" or "False"),
            HardwareDevicesEnabled = GetEnv("ALPHA_HARDWARE_DEVICES_ENABLED") is not ("0" or "false" or "False"),
            PortScanEnabled = GetEnv("ALPHA_PORT_SCAN_ENABLED") is not ("0" or "false" or "False"),
            InventoryWatchEnabled = GetEnv("ALPHA_INVENTORY_WATCH_ENABLED") is not ("0" or "false" or "False"),
            SyncIntervalSec = Math.Max(1, int.TryParse(GetEnv("ALPHA_SYNC_INTERVAL_SEC"), out var syncInt) ? syncInt : 60),
            SyncMaxRows = Math.Max(1, int.TryParse(GetEnv("ALPHA_SYNC_MAX_ROWS"), out var syncRows) ? syncRows : 1000),
            SyncMaxBytes = Math.Max(16 * 1024, int.TryParse(GetEnv("ALPHA_SYNC_MAX_BYTES"), out var syncBytes) ? syncBytes : 1_000_000),
            SyncChunkDelayMs = Math.Max(0, int.TryParse(GetEnv("ALPHA_SYNC_CHUNK_DELAY_MS"), out var syncDelay) ? syncDelay : 150),
            SyncMaxDurationSec = Math.Max(10, int.TryParse(GetEnv("ALPHA_SYNC_MAX_DURATION_SEC"), out var syncDur) ? syncDur : 300),
            SyncBackoffMaxSec = Math.Max(5, int.TryParse(GetEnv("ALPHA_SYNC_BACKOFF_MAX_SEC"), out var syncBack) ? syncBack : 300),
            SyncCompression = GetEnv("ALPHA_SYNC_COMPRESSION") is not ("0" or "false" or "False"),
            SyncRetentionHours = Math.Max(1, int.TryParse(GetEnv("ALPHA_SYNC_RETENTION_HOURS"), out var syncRet) ? syncRet : 24),
            SyncLoginJitterSec = Math.Max(0, int.TryParse(GetEnv("ALPHA_SYNC_LOGIN_JITTER_SEC"), out var syncJitter) ? syncJitter : 120),
            RemoveAccountSyncTimeoutSec = Math.Max(5, int.TryParse(GetEnv("ALPHA_REMOVE_ACCOUNT_SYNC_TIMEOUT_SEC"), out var remTmo) ? remTmo : 120),
            UpdateEnabled = GetEnv("ALPHA_UPDATE_ENABLED") is not ("0" or "false" or "False"),
            UpdateCheckIntervalSec = Math.Max(15, int.TryParse(GetEnv("ALPHA_UPDATE_CHECK_INTERVAL_SEC"), out var updSec) ? updSec : 60),
            UpdateAutoInstall = GetEnv("ALPHA_UPDATE_AUTO_INSTALL") is not ("0" or "false" or "False"),
            TaEnabled = GetEnv("ALPHA_TA_ENABLED") is not ("0" or "false" or "False"),
            ScheduleSyncSec = int.TryParse(GetEnv("ALPHA_TA_SCHEDULE_SYNC_SEC"), out var schedSec)
                ? Math.Clamp(schedSec, 60, 21600) : 300,
            IdleThresholdSeconds = Math.Max(10, int.TryParse(GetEnv("ALPHA_IDLE_THRESHOLD_SEC"), out var idleTh) ? idleTh : 120),
            IdleAwayThresholdSeconds = Math.Max(30, int.TryParse(GetEnv("ALPHA_IDLE_AWAY_THRESHOLD_SEC"), out var idleAway) ? idleAway : 600),
            IdlePollSeconds = Math.Max(5, int.TryParse(GetEnv("ALPHA_IDLE_POLL_SEC"), out var idlePoll) ? idlePoll : 30),
            LockHysteresisSeconds = Math.Max(5, int.TryParse(GetEnv("ALPHA_TA_LOCK_HYSTERESIS_SEC"), out var lockHys) ? lockHys : 30),
            EventAggregationWindowSec = Math.Max(60, int.TryParse(GetEnv("ALPHA_EVENT_AGGREGATION_WINDOW_SEC"), out var aggWin) ? aggWin : 300),
            TaMaxLocalRows = Math.Max(1000, int.TryParse(GetEnv("ALPHA_TA_MAX_LOCAL_ROWS"), out var taMax) ? taMax : 50_000),
            TimeDateWarnEnabled = GetEnv("ALPHA_TA_TIMEDATE_WARN_ENABLED") is not ("0" or "false" or "False"),
            TimeDateCheckHours = Math.Max(1, int.TryParse(GetEnv("ALPHA_TA_TIMEDATE_CHECK_HOURS"), out var tdCheck) ? tdCheck : 1),
            TimeDateSkewSec = Math.Max(5, int.TryParse(GetEnv("ALPHA_TA_TIMEDATE_SKEW_SEC"), out var tdSkew) ? tdSkew : 60),
            TimeDateCooldownHours = Math.Max(1, int.TryParse(GetEnv("ALPHA_TA_TIMEDATE_COOLDOWN_HOURS"), out var tdCool) ? tdCool : 4),
            FaceVerifyEnabled = GetEnv("ALPHA_FACE_VERIFY_ENABLED") is not ("0" or "false" or "False"),
            FaceMatchThreshold = Math.Max(0.8, Math.Clamp(
                double.TryParse(GetEnv("ALPHA_FACE_MATCH_THRESHOLD"), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var faceTh) ? faceTh : 0.8,
                0.05, 0.99)),
            FaceVerifyKillApps = GetEnv("ALPHA_FACE_VERIFY_KILL_APPS") is "1" or "true" or "True",
            FaceShiftGate = GetEnv("ALPHA_FACE_SHIFT_GATE") is not ("0" or "false" or "False"),
            ShiftEndSignOut = GetEnv("ALPHA_SHIFT_END_SIGNOUT") is not ("0" or "false" or "False"),
            FaceShiftEarlyMinutes = int.TryParse(GetEnv("ALPHA_FACE_SHIFT_EARLY_MIN"), out var earlyMin)
                ? Math.Clamp(earlyMin, 0, 240) : 0,
            FaceOrtThreads = Math.Clamp(
                int.TryParse(GetEnv("ALPHA_FACE_ORT_THREADS"), out var faceOrtTh) ? faceOrtTh : 2,
                1, Math.Max(1, Environment.ProcessorCount)),
            FaceVerifyLoopMs = Math.Clamp(
                int.TryParse(GetEnv("ALPHA_FACE_VERIFY_LOOP_MS"), out var faceLoop) ? faceLoop : 500,
                250, 2000),
            FacePreviewFps = Math.Clamp(
                int.TryParse(GetEnv("ALPHA_FACE_PREVIEW_FPS"), out var facePrevFps) ? facePrevFps : 15,
                5, 30),
            FaceBuffaloRecUrl = FirstNonEmpty(
                GetEnv("ALPHA_FACE_BUFFALO_REC_URL"),
                GetEnv("ALPHA_FACE_ADAFACE_URL")),
            LocationEnabled = GetEnv("ALPHA_LOCATION_ENABLED") is ("1" or "true" or "True"),
            LocationPollSec = Math.Max(60, int.TryParse(GetEnv("ALPHA_LOCATION_POLL_SEC"), out var locPoll) ? locPoll : 300),
            LocationIpFallback = GetEnv("ALPHA_LOCATION_IP_FALLBACK") is ("1" or "true" or "True"),
            StreamEnabled = IsEnvTruthy(GetEnv("ALPHA_STREAM_ENABLED")),
            StreamFps = Math.Clamp(int.TryParse(GetEnv("ALPHA_STREAM_FPS"), out var streamFps) ? streamFps : 12, 1, 30),
            StreamMaxWidth = Math.Clamp(int.TryParse(GetEnv("ALPHA_STREAM_MAX_WIDTH"), out var streamW) ? streamW : 1920, 320, 1920),
            StreamMaxBitrateKbps = Math.Clamp(int.TryParse(GetEnv("ALPHA_STREAM_MAX_BITRATE_KBPS"), out var streamBr) ? streamBr : 12000, 500, 15000),
            StreamKeyframeIntervalSec = Math.Clamp(int.TryParse(GetEnv("ALPHA_STREAM_KEYFRAME_INTERVAL_SEC"), out var streamKf) ? streamKf : 3, 1, 10),
            StreamEncodeThreads = Math.Clamp(int.TryParse(GetEnv("ALPHA_STREAM_ENCODE_THREADS"), out var encThreads) ? encThreads : 0, 0, 8),
            StreamMinUplinkKbps = Math.Clamp(int.TryParse(GetEnv("ALPHA_STREAM_MIN_UPLINK_KBPS"), out var streamMinUp) ? streamMinUp : 300, 100, 15000),
            StreamVp8LagFrames = Math.Clamp(int.TryParse(GetEnv("ALPHA_STREAM_VP8_LAG_FRAMES"), out var streamLag) ? streamLag : 0, 0, 5),
            StreamDebugSendDelayMs = Math.Clamp(int.TryParse(GetEnv("ALPHA_STREAM_DEBUG_SEND_DELAY_MS"), out var streamDbgDelay) ? streamDbgDelay : 0, 0, 500),
            StreamDefaultSource = (GetEnv("ALPHA_STREAM_DEFAULT_SOURCE") ?? "split").Trim().ToLowerInvariant(),
            WebcamEnabled = GetEnv("ALPHA_WEBCAM_ENABLED") is not ("0" or "false" or "False"),
            WebcamFps = Math.Clamp(int.TryParse(GetEnv("ALPHA_WEBCAM_FPS"), out var camFps) ? camFps : 15, 5, 30),
            // 0 = the largest size the camera gives, up to 1920x1080.
            WebcamWidth = int.TryParse(GetEnv("ALPHA_WEBCAM_WIDTH"), out var camW) && camW <= 0 ? 0 : Math.Clamp(camW == 0 ? 1280 : camW, 320, 1920),
            WebcamHeight = int.TryParse(GetEnv("ALPHA_WEBCAM_HEIGHT"), out var camH) && camH <= 0 ? 0 : Math.Clamp(camH == 0 ? 720 : camH, 240, 1080),
            WebcamAlwaysOn = GetEnv("ALPHA_WEBCAM_ALWAYS_ON") is "1" or "true" or "True",
            StreamSplitCamPercent = Math.Clamp(int.TryParse(GetEnv("ALPHA_STREAM_SPLIT_CAM_PERCENT"), out var camPct) ? camPct : 25, 10, 50),
            ScreenGuardEnabled = GetEnv("ALPHA_SCREENGUARD_ENABLED") is not ("0" or "false" or "False"),
            ScreenGuardFps = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_FPS"), 2.0), 0.2, 10.0),
            // v3.1 (screenguard_v3_handover config.yaml). ALPHA_SCREENGUARD_COCO_FALLBACK / _COCO_PHONE_CONF are
            // no longer read (the yolo11x fallback is gone; mouse_model.onnx only vetoes mice).
            ScreenGuardThreshold = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_THRESHOLD"), 0.50), 0.05, 0.95),
            ScreenGuardStage1MinConf = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_STAGE1_MIN_CONF"), 0.10), 0.01, 0.95),
            ScreenGuardFaceConf = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_FACE_CONF"), 0.28), 0.01, 0.95),
            ScreenGuardPhoneConf = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_PHONE_CONF"), 0.28), 0.01, 0.95),
            ScreenGuardWatchConf = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_WATCH_CONF"), 0.20), 0.01, 0.95),
            ScreenGuardEarbudsConf = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_EARBUDS_CONF"), 0.25), 0.01, 0.95),
            ScreenGuardMouseVeto = GetEnv("ALPHA_SCREENGUARD_MOUSE_VETO") is not ("0" or "false" or "False"),
            ScreenGuardMouseVetoConf = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_MOUSE_VETO_CONF"), 0.25), 0.01, 0.95),
            ScreenGuardWristZoom = GetEnv("ALPHA_SCREENGUARD_WRIST_ZOOM") is not ("0" or "false" or "False"),
            ScreenGuardWristZoomConf = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_WRIST_ZOOM_CONF"), 0.25), 0.01, 0.95),
            ScreenGuardWatchStreakOn = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENGUARD_WATCH_STREAK_ON"), out var sgWOn) ? sgWOn : 2, 1, 20),
            ScreenGuardWatchStreakOff = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENGUARD_WATCH_STREAK_OFF"), out var sgWOff) ? sgWOff : 5, 1, 20),
            ScreenGuardEarbudsStreakOn = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENGUARD_EARBUDS_STREAK_ON"), out var sgEOn) ? sgEOn : 3, 1, 20),
            ScreenGuardEarbudsStreakOff = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENGUARD_EARBUDS_STREAK_OFF"), out var sgEOff) ? sgEOff : 3, 1, 20),
            ScreenGuardMaxDistanceCm = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_MAX_DISTANCE_CM"), 70), 0, 500),
            ScreenGuardMinDistanceCm = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_MIN_DISTANCE_CM"), 50), 0, 500),
            ScreenGuardLockOnMultipleFaces = GetEnv("ALPHA_SCREENGUARD_LOCK_ON_MULTIPLE_FACES") is not ("0" or "false" or "False"),
            ScreenGuardLockOnUnknownPerson = GetEnv("ALPHA_SCREENGUARD_LOCK_ON_UNKNOWN_PERSON") is not ("0" or "false" or "False"),
            ScreenGuardLockOnCameraBlocked = GetEnv("ALPHA_SCREENGUARD_LOCK_ON_CAMERA_BLOCKED") is not ("0" or "false" or "False"),
            ScreenGuardCameraBlockedSec = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_CAMERA_BLOCKED_SEC"), 1.0), 0, 30),
            ScreenGuardCameraDarkMean = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_CAMERA_DARK_MEAN"), 35), 0, 255),
            ScreenGuardCameraBlurMax = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_CAMERA_BLUR_MAX"), 6), 0, 1000),
            ScreenGuardStreakOn = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENGUARD_STREAK_ON"), out var sgOn) ? sgOn : 3, 1, 20),
            ScreenGuardMotionThreshold = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_MOTION_THRESHOLD"), 0), 0, 255),
            ScreenGuardIdleCaptureSec = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_IDLE_CAPTURE_SEC"), 5.0), 0.5, 600),
            ScreenGuardMaxCpuDuty = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_MAX_CPU_DUTY"), 0.5), 0.1, 1.0),
            ScreenGuardDuringFaceLock = GetEnv("ALPHA_SCREENGUARD_DURING_FACELOCK") is not ("0" or "false" or "False"),
            ScreenGuardLockOnAlert = GetEnv("ALPHA_SCREENGUARD_LOCK_ON_ALERT") is not ("0" or "false" or "False"),
            ScreenGuardLockOnAnyPhone = GetEnv("ALPHA_SCREENGUARD_LOCK_ON_ANY_PHONE") is not ("0" or "false" or "False"),
            ScreenGuardMergedPhone = GetEnv("ALPHA_SCREENGUARD_MERGED_PHONE") is not ("0" or "false" or "False"),
            ScreenGuardOpenCvThreads = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENGUARD_OPENCV_THREADS"), out var sgCv) ? sgCv : 1, 1, 8),
            ScreenGuardAlertHoldSec = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_ALERT_HOLD_SEC"), 0), 0, 30),
            ScreenGuardStreakOff = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENGUARD_STREAK_OFF"), out var sgOff) ? sgOff : 3, 1, 20),
            ScreenGuardSnapshotCooldownSec = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_SNAPSHOT_COOLDOWN_SEC"), 3.0), 0.5, 600),
            ScreenGuardPrimaryMinHFrac = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_PRIMARY_MIN_H_FRAC"), 0.14), 0.02, 0.9),
            ScreenGuardAbsentGraceSec = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_ABSENT_GRACE_SEC"), 1.5), 0.2, 120),
            ScreenGuardReidThreshold = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_REID_THRESHOLD"), 0.38), 0.1, 0.9),
            ScreenGuardRecordSession = GetEnv("ALPHA_SCREENGUARD_RECORD_SESSION") is "1" or "true" or "True",
            ScreenGuardSaveClips = GetEnv("ALPHA_SCREENGUARD_SAVE_CLIPS") is not ("0" or "false" or "False"),
            ScreenGuardPoseOverlay = GetEnv("ALPHA_SCREENGUARD_POSE_OVERLAY") is not ("0" or "false" or "False"),
            ScreenGuardOrtThreads = int.TryParse(GetEnv("ALPHA_SCREENGUARD_ORT_THREADS"), out var sgThr) && sgThr > 0
                ? Math.Clamp(sgThr, 1, 64)
                : 0, // "auto" / unset → half of the PC's threads
            ScreenGuardFaceDetSize = int.TryParse(GetEnv("ALPHA_SCREENGUARD_FACE_DET_SIZE"), out var sgDet)
                ? Math.Clamp(sgDet / 32 * 32, 160, 640)
                : 640,
            ScreenGuardSessionIdleSec = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENGUARD_SESSION_IDLE_SEC"), out var sgIdle) ? sgIdle : 60, 10, 3600),
            ScreenGuardLocalRetentionDays = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENGUARD_LOCAL_RETENTION_DAYS"), out var sgRet) ? sgRet : 7, 1, 365),
            ScreenGuardSyncPollSec = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENGUARD_SYNC_POLL_SEC"), out var sgPoll) ? sgPoll : 15, 5, 300),
            ScreenGuardUseLoginFace = GetEnv("ALPHA_SCREENGUARD_USE_LOGIN_FACE") is not ("0" or "false" or "False"),
            ScreenGuardLoginFaceThreshold = Math.Clamp(ParseDouble(GetEnv("ALPHA_SCREENGUARD_LOGIN_FACE_THRESHOLD"), 0.45), 0.2, 0.9),
            ScreenshotEnabled = GetEnv("ALPHA_SCREENSHOT_ENABLED") is not ("0" or "false" or "False"),
            ScreenshotIntervalSec = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENSHOT_INTERVAL_SEC"), out var ssInt) ? ssInt : 30, 10, 600),
            ScreenshotMaxWidth = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENSHOT_MAX_WIDTH"), out var ssW) ? ssW : 1280, 320, 1920),
            ScreenshotWebpQuality = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENSHOT_WEBP_QUALITY"), out var ssQ) ? ssQ : 75, 1, 100),
            ScreenshotMaxPending = Math.Max(100, int.TryParse(GetEnv("ALPHA_SCREENSHOT_MAX_PENDING"), out var ssPend) ? ssPend : 5000),
            ScreenshotMaxPendingMb = Math.Max(64, int.TryParse(GetEnv("ALPHA_SCREENSHOT_MAX_PENDING_MB"), out var ssMb) ? ssMb : 2048),
            ScreenshotSyncBatch = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENSHOT_SYNC_BATCH"), out var ssBatch) ? ssBatch : 5, 1, 20),
            ScreenshotSyncPollSec = Math.Clamp(int.TryParse(GetEnv("ALPHA_SCREENSHOT_SYNC_POLL_SEC"), out var ssPoll) ? ssPoll : 15, 5, 120),
            WsEnabled = IsEnvTruthy(GetEnv("ALPHA_WS_ENABLED")),
            WsPingSec = Math.Clamp(int.TryParse(GetEnv("ALPHA_WS_PING_SEC"), out var wsPing) ? wsPing : 30, 5, 300),
            WsReconnectBaseSec = Math.Clamp(int.TryParse(GetEnv("ALPHA_WS_RECONNECT_BASE_SEC"), out var wsRecon) ? wsRecon : 2, 1, 60),
        };
    }

    private static double ParseDouble(string? value, double fallback) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : fallback;

    private static bool IsEnvTruthy(string? value) =>
        value is not null &&
        (value.Equals("1", StringComparison.OrdinalIgnoreCase)
         || value.Equals("true", StringComparison.OrdinalIgnoreCase)
         || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
         || value.Equals("on", StringComparison.OrdinalIgnoreCase));

    private static string? GetDefaultServerUrl()
    {
        var attrs = typeof(AppConfig).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
        return attrs.FirstOrDefault(a => a.Key == "DefaultServerUrl")?.Value;
    }

    private static string? GetEnv(string key)
    {
        var val = Environment.GetEnvironmentVariable(key);
        return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        }
        return null;
    }

    private static string GenerateMachineId()
    {
        var id = Environment.GetEnvironmentVariable("ALPHA_CLIENT_ID");
        if (!string.IsNullOrWhiteSpace(id)) return id.Trim();

        // Write to the user-writable data dir (Installer-Parity Rule §6): the install
        // dir is root-owned and unwritable. Using the app dir caused .machine-id to
        // never persist, generating a NEW machine_id on every restart — breaking auth
        // and producing orphaned sessions.
        var dataDir = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlphaAITracker")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "alpha-ai-tracker");
        try { Directory.CreateDirectory(dataDir); } catch { }
        var existing = Path.Combine(dataDir, ".machine-id");
        if (File.Exists(existing))
        {
            return File.ReadAllText(existing).Trim();
        }

        var newId = Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(existing, newId);
        }
        catch { }
        return newId;
    }

    /// <summary>
    /// Resets the in-memory ClientId so that subsequent accesses generate a fresh identifier
    /// after account removal.
    /// </summary>
    public void ResetMachineId()
    {
        _clientId = string.Empty;
    }

    /// <summary>
    /// Removes the .machine-id and device_id files from all known runtime directories
    /// (data directory, user config directory, and application directory).
    /// Used by --remove-account to cleanly disassociate the machine from its prior registration
    /// without breaking fleet configuration (config.enc), database files, or logging.
    /// </summary>
    public static void RemoveMachineAndDeviceIdentifiers()
    {
        var candidateDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. User-writable data directory (%LOCALAPPDATA%\AlphaAITracker or ~/.local/share/alpha-ai-tracker)
        try
        {
            var dataDir = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlphaAITracker")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "alpha-ai-tracker");
            if (Directory.Exists(dataDir))
            {
                candidateDirs.Add(dataDir);
                var subData = Path.Combine(dataDir, "data");
                if (Directory.Exists(subData)) candidateDirs.Add(subData);
            }
        }
        catch { }

        // 2. User config directory (%APPDATA%\AlphaAITracker or ~/.config/alpha-ai-tracker)
        try
        {
            var configDir = EnvLoader.UserConfigDir;
            if (!string.IsNullOrEmpty(configDir) && Directory.Exists(configDir))
            {
                candidateDirs.Add(configDir);
            }
        }
        catch { }

        // 3. Application base directory (next to executable)
        try
        {
            var appDir = AppDomain.CurrentDomain.BaseDirectory;
            if (!string.IsNullOrEmpty(appDir) && Directory.Exists(appDir))
            {
                candidateDirs.Add(appDir);
            }
        }
        catch { }

        var targetFileNames = new[]
        {
            ".machine-id",
            "machine-id",
            "device_id",
            ".device_id",
            "device-id",
            ".device-id",
            "deviceId",
            ".deviceId"
        };

        foreach (var dir in candidateDirs)
        {
            foreach (var name in targetFileNames)
            {
                try
                {
                    var filePath = Path.Combine(dir, name);
                    if (File.Exists(filePath))
                    {
                        File.Delete(filePath);
                        Console.WriteLine($"[remove-account] Removed identifier file: {filePath}");
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[remove-account] Could not delete {name} in {dir}: {ex.Message}");
                }
            }
        }
    }
}
