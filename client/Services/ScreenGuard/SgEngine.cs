using System.Diagnostics;
using System.Text.Json.Nodes;
using client.Configuration;
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;

namespace client.Services.ScreenGuard;

/// <summary>All ScreenGuard tunables (config.yaml equivalents), read from ALPHA_SCREENGUARD_*.</summary>
public sealed record ScreenGuardOptions
{
    // ── v3.1 detection (screenguard_v3_handover config.yaml) ──
    /// <summary>Stage 1 base floor; each class then has its own threshold.</summary>
    public double Stage1MinConf { get; init; } = 0.10;
    public double FaceConf { get; init; } = 0.28;
    public double PhoneConf { get; init; } = 0.28;
    public double WatchConf { get; init; } = 0.20;
    public double EarbudsConf { get; init; } = 0.25;
    public double PoseKptConf { get; init; } = 0.25;
    /// <summary>A phone box the COCO model sees as a computer mouse is SAFE (runs only when a phone is seen).</summary>
    public bool MouseVeto { get; init; } = true;
    public double MouseVetoConf { get; init; } = 0.25;
    /// <summary>224×224 zoom on the primary person's wrists when the full frame finds no watch.</summary>
    public bool WristZoom { get; init; } = true;
    public double WristZoomConf { get; init; } = 0.25;
    public double CropExpandRatio { get; init; } = 0.35;
    public int CropSize { get; init; } = 224;
    public double Threshold { get; init; } = 0.50;
    /// <summary>Wristwatch / earbuds alerts (alert only, no lock). Changed at runtime from the web switches.</summary>
    public bool WatchEnabled { get; init; } = true;
    public bool EarbudsEnabled { get; init; } = true;
    public int WatchStreakOn { get; init; } = 2;
    public int WatchStreakOff { get; init; } = 5;
    public int EarbudsStreakOn { get; init; } = 3;
    public int EarbudsStreakOff { get; init; } = 3;
    /// <summary>Detection area (cm from the webcam). Outside it nothing is tracked or drawn. 0 = unlimited.</summary>
    public double MaxDistanceCm { get; init; }
    public double MinDistanceCm { get; init; }
    public bool LockOnMultipleFaces { get; init; }
    public bool LockOnUnknownPerson { get; init; }
    public int StreakOn { get; init; } = 3;
    /// <summary>
    /// Seconds the phone must stay in capture position before the alert fires. Converted to frames
    /// from the real analysis speed (Python: 3 frames ≈ 0.5 s on GPU; a CPU PC analyses every 1–2 s,
    /// where 3 fixed frames meant holding the phone ~6 s). Never more than StreakOn frames.
    /// </summary>
    public double AlertHoldSec { get; init; } = 0;   // 0 = exact handover rule: StreakOn frames in a row
    /// <summary>
    /// Run the heavy phone pipeline (Stage 1–3) only when the picture changed since the last run
    /// (largest 16×12-cell grey difference ≥ this, 0–255), while a phone is in view, or at least every
    /// IdleCaptureSec. 0 = run on every frame (Python behaviour).
    /// </summary>
    public double MotionThreshold { get; init; } = 0; // 0 = phone pipeline on every frame (handover)
    public double IdleCaptureSec { get; init; } = 5.0;
    public int StreakOff { get; init; } = 3;
    public double SnapshotCooldownSec { get; init; } = 3.0;
    public bool SaveSnapshots { get; init; } = true;
    public int SnapshotJpegQuality { get; init; } = 92; // evidence pictures: was 80 / 85
    /// <summary>SCRFD det_10g square input size (640 = the face lock's setting).</summary>
    public int FaceDetInputSize { get; init; } = 640;
    /// <summary>SCRFD score floor (the face lock uses 0.5).</summary>
    public float FaceDetScoreThresh { get; init; } = 0.50f;
    public double PrimaryMinHFrac { get; init; } = 0.14;
    public double AbsentGraceSec { get; init; } = 1.5;
    public double ReidSimThresh { get; init; } = 0.38;
    public int EmbedEveryNFrames { get; init; } = 3;
    public int MaxTrackMiss { get; init; } = 3;
    public bool RecordSession { get; init; }
    public bool SaveClips { get; init; } = true;
    public double RecordFps { get; init; } = 10.0;
    public int PreRollFrames { get; init; } = 15;
    public int PostRollFrames { get; init; } = 15;
    public bool ShowPoseOverlay { get; init; } = true;
    /// <summary>Phone worker threads in total; 0 = auto (half of the PC's logical processors).</summary>
    public int OrtThreads { get; init; }
    /// <summary>Employee's enrolled login face templates (buffalo_l 512-D). Empty = first-face P01.</summary>
    public IReadOnlyList<float[]> LoginTemplates { get; init; } = Array.Empty<float[]>();
    public string LoginPersonId { get; init; } = "P01";
    /// <summary>Only the enrolled employee's face is tracked (no first-face fallback).</summary>
    public bool RequireLoginFace { get; init; }
    /// <summary>
    /// Run the phone models on a background thread so the face / person checks run on every frame instead of
    /// waiting ~2 s for them. Same rules: one capture streak step per phone result. Off in the CLI (parity).
    /// </summary>
    public bool AsyncCapture { get; init; }
    /// <summary>Background phone check rests capMs × (1/duty − 1) after each run (same CPU budget as before).</summary>
    public double CaptureDuty { get; init; } = 0.5;
    public double LoginFaceThreshold { get; init; } = 0.45;
    /// <summary>Any detected phone = alert on the first phone check (no capture score, no streak).</summary>
    public bool LockOnAnyPhone { get; init; }
    /// <summary>v3.1 handover phone rule: any non-mouse phone is a PHONE hit, alert after StreakOn hits.</summary>
    public bool MergedPhone { get; init; }

    public static ScreenGuardOptions FromConfig(AppConfig c) => new()
    {
        Threshold = c.ScreenGuardThreshold,
        Stage1MinConf = c.ScreenGuardStage1MinConf,
        FaceConf = c.ScreenGuardFaceConf,
        PhoneConf = c.ScreenGuardPhoneConf,
        WatchConf = c.ScreenGuardWatchConf,
        EarbudsConf = c.ScreenGuardEarbudsConf,
        MouseVeto = c.ScreenGuardMouseVeto,
        MouseVetoConf = c.ScreenGuardMouseVetoConf,
        WristZoom = c.ScreenGuardWristZoom,
        WristZoomConf = c.ScreenGuardWristZoomConf,
        WatchStreakOn = c.ScreenGuardWatchStreakOn,
        WatchStreakOff = c.ScreenGuardWatchStreakOff,
        EarbudsStreakOn = c.ScreenGuardEarbudsStreakOn,
        EarbudsStreakOff = c.ScreenGuardEarbudsStreakOff,
        MaxDistanceCm = c.ScreenGuardMaxDistanceCm,
        MinDistanceCm = c.ScreenGuardMinDistanceCm,
        LockOnMultipleFaces = c.ScreenGuardLockOnMultipleFaces,
        LockOnUnknownPerson = c.ScreenGuardLockOnUnknownPerson,
        StreakOn = c.ScreenGuardStreakOn,
        AlertHoldSec = c.ScreenGuardAlertHoldSec,
        MotionThreshold = c.ScreenGuardMotionThreshold,
        IdleCaptureSec = c.ScreenGuardIdleCaptureSec,
        StreakOff = c.ScreenGuardStreakOff,
        SnapshotCooldownSec = c.ScreenGuardSnapshotCooldownSec,
        PrimaryMinHFrac = c.ScreenGuardPrimaryMinHFrac,
        AbsentGraceSec = c.ScreenGuardAbsentGraceSec,
        ReidSimThresh = c.ScreenGuardReidThreshold,
        RecordSession = c.ScreenGuardRecordSession,
        SaveClips = c.ScreenGuardSaveClips,
        RecordFps = c.ScreenGuardFps,
        ShowPoseOverlay = c.ScreenGuardPoseOverlay,
        OrtThreads = c.ScreenGuardOrtThreads,
        FaceDetInputSize = c.ScreenGuardFaceDetSize,
        LoginFaceThreshold = c.ScreenGuardLoginFaceThreshold,
        RequireLoginFace = c.ScreenGuardUseLoginFace,
        CaptureDuty = c.ScreenGuardMaxCpuDuty,
        LockOnAnyPhone = c.ScreenGuardLockOnAnyPhone,
        MergedPhone = c.ScreenGuardMergedPhone,
    };
}

/// <summary>Local paths of the ONNX models (downloaded from the API into LocalAppData).</summary>
public sealed class SgModelSet
{
    /// <summary>SCRFD det_10g — the face lock's detector (LocalAppData …\face\models).</summary>
    public string FaceDet { get; init; } = client.Services.FaceVerify.FacePaths.DetPath;
    /// <summary>w600k_r50 — the face lock's recognition model.</summary>
    public string FaceRec { get; init; } = client.Services.FaceVerify.FacePaths.RecPath;
    public string Stage1 { get; init; } = "";
    public string Pose { get; init; } = "";
    /// <summary>COCO model used only to veto phone boxes that are a computer mouse.</summary>
    public string? Mouse { get; init; }
    public string Stage3 { get; init; } = "";
    public string Stage3Config { get; init; } = "";

    /// <summary>File names served by the API (server/models, flat) and cached on the PC.</summary>
    public static readonly string[] FileNames =
    {
        "detector_model.onnx", "fusion_model.onnx", "fusion_config.json", "pose_model.onnx",
        "mouse_model.onnx",
    };

    /// <summary>v2 model names: deleted from the PC cache when found (replaced by <see cref="FileNames"/>).</summary>
    public static readonly string[] StaleFileNames =
    {
        "face_detection_yunet_2023mar.onnx", "face_recognition_sface_2021dec.onnx", "stage1_yolo_best.onnx",
        "yolo11n-pose.onnx", "yolo11x.onnx", "stage3_fusion.onnx", "stage3_config.json",
        // Replaced by the face lock's SCRFD det_10g + w600k_r50 (2026-12-10).
        "yunet.onnx", "sface_model.onnx",
    };

    /// <summary>Flat folder (the client cache / server/models) or the handover layout (models\onnx\ subfolder).</summary>
    public static SgModelSet FromDir(string dir)
    {
        string F(string name)
        {
            var flat = Path.Combine(dir, name);
            var sub = Path.Combine(dir, "onnx", name);
            return File.Exists(flat) || !File.Exists(sub) ? flat : sub;
        }
        // Face models: a copy beside the ScreenGuard models (CLI / tests), else the face lock's cache.
        var det = F("det_10g.onnx");
        var rec = F("w600k_r50.onnx");
        return new SgModelSet
        {
            FaceDet = File.Exists(det) ? det : client.Services.FaceVerify.FacePaths.DetPath,
            FaceRec = File.Exists(rec) ? rec : client.Services.FaceVerify.FacePaths.RecPath,
            Stage1 = F("detector_model.onnx"),
            Pose = F("pose_model.onnx"),
            Mouse = F("mouse_model.onnx"),
            Stage3 = F("fusion_model.onnx"),
            Stage3Config = F("fusion_config.json"),
        };
    }
}

/// <summary>
/// Port of ScreenGuardEngine.process_frame: face/session branch + capture branch, 3-frame
/// hysteresis, overlay, recording and the per-frame status object.
/// </summary>
public sealed class SgEngine : IDisposable
{
    private readonly ScreenGuardOptions _opt;
    private readonly SgFaceIdentity _id;
    private readonly SgPrimaryFaceTracker _tracker;
    private readonly SgCaptureDetector _capture;
    private SgRecorder _recorder;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _prevMono;
    private double _fpsEma = 12.0;
    private int _safeStreak;
    private double _frameIntervalEma;      // real seconds between analysed frames
    // Detection diagnostics (ride in every uploaded event's payload as "stats").
    private long _statFrames, _statFramesWithPhone, _statSafeDesk, _statSafeEar, _statFar, _statPassive, _statActive, _statAlerts;
    private double _statMaxP, _statInferMsEma;
    // Background phone check (AsyncCapture): the frame it is analysing, the running task, and its rest.
    private Task<(CaptureResult Det, double Ms)>? _captureTask;
    private Mat? _captureFrame;
    // The frame the latest finished phone check looked at (handed to ProcessFrame once, then disposed).
    private Mat? _analysedFrame;
    private double _captureRestUntil = double.NegativeInfinity;
    // Person alerts (2+ faces near / not the employee): frames in a row, re-armed once it clears.
    private int _personStreak;
    private bool _personArmed = true;

    private long _statPersonAlerts;
    private int _lastNearFaces;
    private DateTime? _statLastPhoneUtc;
    private long _statCaptureRuns, _statCaptureSkipped;
    private Mat? _motionRef;                // 16×12 grey of the last frame the phone pipeline saw
    private double _lastCaptureMono = double.NegativeInfinity;
    private CaptureResult? _lastDet;
    // v3.1 wristwatch / earbuds gates (alert only): one step per phone-check result, like the phone streak.
    private readonly SgStreakGate _watchGate;
    private readonly SgStreakGate _earbudsGate;
    private bool _watchArmed = true, _earbudsArmed = true;
    private double _lastWatchAlertMono = double.NegativeInfinity, _lastEarbudsAlertMono = double.NegativeInfinity;
    private bool _watchEnabled, _earbudsEnabled;
    private long _statWatchFrames, _statEarbudsFrames, _statWatchAlerts, _statEarbudsAlerts, _statMouseVetoed, _statWatchRescued, _statWatchZoomed;
    private double _statMaxWatchConf, _statMaxEarbudsConf;
    // Alert timing uses phone-pipeline frames only (skipped frames are fast and would fake a fast PC).
    private double _captureIntervalEma, _captureMsEma;
    private bool _closed;

    /// <summary>Threads the phone worker may use in total (shown in the stats).</summary>
    public int PhoneWorkerThreads { get; }

    /// <summary>Where the phone models run, e.g. "GPU: NVIDIA GeForce GTX 1650 (4096 MB)" or "CPU (10 threads)".</summary>
    public string Accelerator { get; private set; } = "CPU";

    /// <summary>Where the face models (SCRFD + w600k_r50) run.</summary>
    public string FaceDevice => _id.Device;

    /// <summary>
    /// Phone worker: the phone models run STRICTLY on a graphics card when one is fast enough
    /// (DirectML, no CPU fallback for any part of a model). Every NVIDIA / AMD / Intel card is tried
    /// (best first); each must finish a timed test check within ALPHA_SCREENGUARD_GPU_MAX_MS
    /// (default 1500 ms) — an old built-in chip that is slower than that is not used. No card fast
    /// enough → CPU with half of the PC's threads.
    /// </summary>
    private SgCaptureDetector CreateCaptureDetector(SgModelSet models, ScreenGuardOptions opt, SessionOptions cpuOpts)
    {
        var gpuOff = string.Equals(Environment.GetEnvironmentVariable("ALPHA_SCREENGUARD_GPU"), "false", StringComparison.OrdinalIgnoreCase);
        var maxMs = int.TryParse(Environment.GetEnvironmentVariable("ALPHA_SCREENGUARD_GPU_MAX_MS"), out var m) && m > 0 ? m : 1500;
        var candidates = gpuOff ? [] : SgGpu.Candidates();
        var tried = new List<string>();
        foreach (var gpu in candidates)
        {
            SessionOptions? gpuOpts = null;
            SgCaptureDetector? det = null;
            try
            {
                gpuOpts = new SessionOptions
                {
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL, // required by DirectML
                    EnableMemoryPattern = false,                  // required by DirectML
                };
                gpuOpts.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1"); // strictly the card
                gpuOpts.AppendExecutionProvider_DML(gpu.Index);
                det = new SgCaptureDetector(models, opt, gpuOpts, onGpu: true);
                var ms = TimeTestCheck(det);
                if (ms <= maxMs)
                {
                    Accelerator = $"GPU: {gpu.Name} ({gpu.VideoMemoryMb} MB, test check {ms} ms)";
                    Console.Error.WriteLine($"[screenguard] phone worker on {Accelerator}");
                    var keep = det;
                    det = null;
                    return keep;
                }
                tried.Add($"{gpu.Name} too slow ({ms} ms > {maxMs} ms)");
            }
            catch (Exception ex)
            {
                tried.Add($"{gpu.Name} could not run the phone models: {ex.Message}");
            }
            finally
            {
                det?.Dispose();
                gpuOpts?.Dispose();
            }
        }
        Accelerator = $"CPU ({PhoneWorkerThreads} of {Environment.ProcessorCount} threads, " +
                      (gpuOff ? "graphics card switched off by ALPHA_SCREENGUARD_GPU=false"
                       : tried.Count > 0 ? string.Join("; ", tried) : "no graphics card") + ")";
        Console.Error.WriteLine("[screenguard] phone worker on " + Accelerator);
        return new SgCaptureDetector(models, opt, cpuOpts);
    }

    /// <summary>
    /// Runs the phone pipeline twice on a plain grey picture (first run warms the card up) and
    /// returns the time of the second run in ms.
    /// </summary>
    private static long TimeTestCheck(SgCaptureDetector det)
    {
        using var frame = new Mat(480, 640, MatType.CV_8UC3, new Scalar(128, 128, 128));
        det.DetectAndClassify(frame, []);
        var sw = Stopwatch.StartNew();
        det.DetectAndClassify(frame, []);
        return sw.ElapsedMilliseconds;
    }

    public SgEngine(SgModelSet models, ScreenGuardOptions opt, string sessionDir, string sessionId, Action<SgEvent>? onEvent)
    {
        _opt = opt;
        // Thread budget: half of this PC's logical processors (or the configured number). The two
        // big phone models run at the same time, so each gets half of the budget — together they
        // never use more than the budget.
        PhoneWorkerThreads = opt.OrtThreads > 0 ? opt.OrtThreads : Math.Max(1, Environment.ProcessorCount / 2);
        var perModel = PhoneWorkerThreads;
        using var ortOpts = new SessionOptions
        {
            IntraOpNumThreads = perModel,
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
        };
        // ORT worker threads busy-spin between ops by default — pure CPU burn on a shared office PC.
        ortOpts.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        ortOpts.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
        // SCRFD below 640 works but ORT warns about its fixed output shapes on every frame.
        ortOpts.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;
        var useLogin = opt.LoginTemplates.Count > 0;
        _id = new SgFaceIdentity(models.FaceDet, models.FaceRec, opt.FaceDetScoreThresh, ortOpts, opt.FaceDetInputSize);
        Console.Error.WriteLine("[screenguard] face models on " + _id.Device);
        _tracker = new SgPrimaryFaceTracker(_id, "P01", opt.PrimaryMinHFrac, opt.MaxTrackMiss, opt.ReidSimThresh, opt.EmbedEveryNFrames);
        _tracker.RequireLoginFace = opt.RequireLoginFace;
        if (useLogin && _id.UsesLoginModel)
            _tracker.SeedFromLoginTemplates(opt.LoginTemplates, opt.LoginPersonId, opt.LoginFaceThreshold);
        _capture = CreateCaptureDetector(models, opt, ortOpts);
        Directory.CreateDirectory(sessionDir);
        Session = new SgSessionTracker(sessionDir, sessionId, opt.AbsentGraceSec, onEvent);
        _recorder = new SgRecorder(Session, opt);
        Session.StatsProvider = Stats;
        _prevMono = _clock.Elapsed.TotalSeconds;
        _watchGate = new SgStreakGate(opt.WatchStreakOn, opt.WatchStreakOff);
        _earbudsGate = new SgStreakGate(opt.EarbudsStreakOn, opt.EarbudsStreakOff);
        _watchEnabled = opt.WatchEnabled;
        _earbudsEnabled = opt.EarbudsEnabled;
    }

    /// <summary>Wristwatch / smartwatch alerts (web Runtime Policies). Off resets the gate (Python update_alert_config).</summary>
    public bool WatchAlertsEnabled
    {
        get => _watchEnabled;
        set
        {
            if (_watchEnabled == value) return;
            _watchEnabled = value;
            if (!value) { _watchGate.Reset(); _watchArmed = true; }
        }
    }

    /// <summary>Earbuds / handsfree alerts (web Runtime Policies). Off resets the gate.</summary>
    public bool EarbudsAlertsEnabled
    {
        get => _earbudsEnabled;
        set
        {
            if (_earbudsEnabled == value) return;
            _earbudsEnabled = value;
            if (!value) { _earbudsGate.Reset(); _earbudsArmed = true; }
        }
    }

    public bool WatchAlertActive => _watchGate.Active;
    public bool EarbudsAlertActive => _earbudsGate.Active;

    private SgGadgetHud GadgetHud() => new(_watchGate.Active, _watchGate.Pos, _watchGate.OnFrames, _watchEnabled,
        _earbudsGate.Active, _earbudsGate.Pos, _earbudsGate.OnFrames, _earbudsEnabled, _capture.WristZoom, _capture.WatchConf);

    /// <summary>Latest detection, redrawn on every live webcam frame (the "ScreenGuard Detection" stream source).</summary>
    private sealed record LiveOverlay(List<TrackedFace> Faces, CaptureResult Det, string Pid, double FrontS,
        bool Alert, int PosStreak, double Fps, int Width, int Height, DateTime AtUtc, SgGadgetHud Gadgets);
    private volatile LiveOverlay? _overlay;

    public SgSessionTracker Session { get; private set; }
    public bool AlertActive { get; private set; }
    public int PosStreak { get; private set; }
    public JsonObject LastStatus { get; private set; } = new();
    public double AlertThreshold => _capture.AlertThresh;
    public string IdentitySource => _tracker.IdentitySource;
    /// <summary>Frames the current alert needs (from AlertHoldSec and the real analysis speed).</summary>
    public int CurrentStreakOn { get; private set; } = 1;

    /// <summary>Motion gate for the heavy phone pipeline (face/presence still runs every frame).</summary>
    private bool ShouldRunCapture(Mat frameBgr, double mono)
    {
        if (_opt.MotionThreshold <= 0) return true;
        using var gray = new Mat();
        Cv2.CvtColor(frameBgr, gray, ColorConversionCodes.BGR2GRAY);
        var small = new Mat();
        Cv2.Resize(gray, small, new Size(16, 12), 0, 0, InterpolationFlags.Area);

        // A phone, watch or earbuds in view (or a gate counting) keeps the check running every frame: a
        // skipped check counts as a miss for the gadget gates, so a still employee wearing earbuds would
        // otherwise never reach the streak.
        var phoneContext = AlertActive || PosStreak > 0 || (_lastDet?.Mobiles.Count ?? 0) > 0
            || _watchGate.Active || _watchGate.Pos > 0 || _earbudsGate.Active || _earbudsGate.Pos > 0
            || (_lastDet?.Watches.Count ?? 0) > 0 || (_lastDet?.Earbuds.Count ?? 0) > 0;
        var idleDue = mono - _lastCaptureMono >= _opt.IdleCaptureSec;
        var changed = true;
        if (_motionRef is not null)
        {
            using var diff = new Mat();
            Cv2.Absdiff(small, _motionRef, diff);
            Cv2.MinMaxLoc(diff, out _, out double maxCell);
            changed = maxCell >= _opt.MotionThreshold;
        }

        var run = phoneContext || idleDue || changed;
        if (run)
        {
            _motionRef?.Dispose();
            _motionRef = small; // compare the next frames against what the pipeline last saw
        }
        else
        {
            small.Dispose();
        }
        return run;
    }

    private int EffectiveStreak(int maxFrames)
    {
        // Handover rule (engine.py): streak_on / streak_off consecutive frames, no time conversion.
        if (_opt.AlertHoldSec <= 0) return Math.Max(1, maxFrames);
        // Frames can never come faster than one analysis takes, so that is a floor for the spacing.
        var interval = Math.Max(_captureIntervalEma, _captureMsEma / 1000.0);
        if (interval <= 0) return Math.Max(1, maxFrames);
        var frames = (int)Math.Ceiling(_opt.AlertHoldSec / interval);
        return Math.Clamp(frames, 1, Math.Max(1, maxFrames));
    }

    /// <summary>Running detection diagnostics for this session (uploaded inside every event).</summary>
    public JsonObject Stats() => new()
    {
        ["frames"] = _statFrames,
        ["secPerFrame"] = Math.Round(_frameIntervalEma, 2),
        ["secPerPhoneCheck"] = Math.Round(Math.Max(_captureIntervalEma, _captureMsEma / 1000.0), 2),
        ["phoneCheckMs"] = Math.Round(_captureMsEma, 0),
        ["phoneWorkerThreads"] = PhoneWorkerThreads,
        ["accelerator"] = Accelerator,
        ["faceAccelerator"] = _id.Device,
        ["pcThreads"] = Environment.ProcessorCount,
        ["inferMs"] = Math.Round(_statInferMsEma, 0),
        ["streakOn"] = CurrentStreakOn,
        ["framesWithPhone"] = _statFramesWithPhone,
        ["safeDeskRest"] = _statSafeDesk,
        ["safeEarCall"] = _statSafeEar,
        ["farIgnored"] = _statFar,
        ["personAlerts"] = _statPersonAlerts,
        ["nearFaces"] = _lastNearFaces,
        ["maxDistanceCm"] = _opt.MaxDistanceCm,
        ["minDistanceCm"] = _opt.MinDistanceCm,
        ["passive"] = _statPassive,
        ["active"] = _statActive,
        ["alerts"] = _statAlerts,
        ["maxCaptureProb"] = Math.Round(_statMaxP, 3),
        ["threshold"] = Math.Round(_capture.AlertThresh, 2),
        ["lastPhoneAt"] = _statLastPhoneUtc?.ToString("O"),
        ["identity"] = _tracker.IdentitySource,
        ["mouseVetoed"] = _statMouseVetoed,
        ["framesWithWatch"] = _statWatchFrames,
        ["framesWithEarbuds"] = _statEarbudsFrames,
        ["watchRescued"] = _statWatchRescued,
        ["watchZoomed"] = _statWatchZoomed,
        ["watchAlerts"] = _statWatchAlerts,
        ["earbudsAlerts"] = _statEarbudsAlerts,
        ["maxWatchConf"] = Math.Round(_statMaxWatchConf, 3),
        ["maxEarbudsConf"] = Math.Round(_statMaxEarbudsConf, 3),
        ["watchEnabled"] = _watchEnabled,
        ["earbudsEnabled"] = _earbudsEnabled,
        ["captureRuns"] = _statCaptureRuns,
        ["captureSkipped"] = _statCaptureSkipped,
    };

    public void ResetPrimary() => _tracker.Reset();

    /// <summary>Phone check on this thread (CLI / parity): one result per frame.</summary>
    private CaptureResult RunCaptureNow(Mat frameBgr, List<SgFace> faces, ScoredBox? primaryFace, double mono)
    {
        if (!ShouldRunCapture(frameBgr, mono))
        {
            // Nothing moved and no phone was in view: same answer as last time, no heavy inference.
            _statCaptureSkipped++;
            return new CaptureResult { ImgSz = _capture.Stage1ImgSz };
        }
        var c0 = Stopwatch.GetTimestamp();
        var det = _capture.DetectAndClassify(frameBgr, faces, primaryFace, _watchEnabled, _opt.ShowPoseOverlay);
        NoteCaptureRun(Stopwatch.GetElapsedTime(c0).TotalMilliseconds, mono);
        return det;
    }

    private void NoteCaptureRun(double capMs, double mono)
    {
        _captureMsEma = _captureMsEma <= 0 ? capMs : 0.6 * _captureMsEma + 0.4 * capMs;
        if (_statCaptureRuns > 0 && !double.IsNegativeInfinity(_lastCaptureMono))
        {
            var gap = Math.Min(mono - _lastCaptureMono, 5.0);
            _captureIntervalEma = _captureIntervalEma <= 0 ? gap : 0.5 * _captureIntervalEma + 0.5 * gap;
        }
        _lastCaptureMono = mono;
        _statCaptureRuns++;
    }

    /// <summary>
    /// Background phone check: picks up a finished result (fresh) and starts the next run on the newest frame
    /// once the CPU rest is over. Between results the last phone result is shown (not counted again).
    /// </summary>
    private (CaptureResult Det, bool Fresh, Mat? Analysed) NextCaptureAsync(Mat frameBgr, List<SgFace> faces, ScoredBox? primaryFace, double mono)
    {
        var det = _lastDet ?? new CaptureResult { ImgSz = _capture.Stage1ImgSz };
        var fresh = false;
        Mat? analysed = null;
        if (_captureTask is { IsCompleted: true } done)
        {
            _captureTask = null;
            if (done.IsCompletedSuccessfully)
                analysed = _captureFrame;   // keep: the alert picture must show THIS frame
            else
                _captureFrame?.Dispose();
            _captureFrame = null;
            if (done.IsCompletedSuccessfully)
            {
                var (d, capMs) = done.Result;
                det = d;
                fresh = true;
                NoteCaptureRun(capMs, mono);
                var duty = Math.Clamp(_opt.CaptureDuty, 0.1, 1.0);
                _captureRestUntil = mono + capMs / 1000.0 * (1.0 / duty - 1.0);
            }
        }
        if (_captureTask is null && mono >= _captureRestUntil)
        {
            if (ShouldRunCapture(frameBgr, mono))
            {
                var clone = frameBgr.Clone();
                var snapshotFaces = faces.ToList();
                var watchOn = _watchEnabled;
                var pose = _opt.ShowPoseOverlay;
                _captureFrame = clone;
                _captureTask = Task.Run(() =>
                {
                    var c0 = Stopwatch.GetTimestamp();
                    var r = _capture.DetectAndClassify(clone, snapshotFaces, primaryFace, watchOn, pose);
                    return (r, Stopwatch.GetElapsedTime(c0).TotalMilliseconds);
                });
            }
            else if (!fresh)
            {
                _statCaptureSkipped++;
                det = new CaptureResult { ImgSz = _capture.Stage1ImgSz };
                fresh = true;
            }
        }
        return (det, fresh, analysed);
    }

    private void WaitCapture()
    {
        try { _captureTask?.Wait(); } catch { /* result no longer needed */ }
        _captureTask = null;
        _captureFrame?.Dispose();
        _captureFrame = null;
    }

    /// <summary>Distance of a face from the webcam (cm), same scale as the phone distance limit.</summary>

    /// <summary>
    /// Person alert: 2+ faces within the detection distance (multiple_persons), or - when P01 is the
    /// logged-in employee's login face - a near face that is not them while they are not in view
    /// (unknown_person). Fires on the first such frame (no streak); once, and re-arms when it clears.
    /// </summary>
    private void CheckPersons(List<TrackedFace> tracked, Mat annotated, string activePid, double frontS)
    {
        if (!_opt.LockOnMultipleFaces && !_opt.LockOnUnknownPerson) return;
        // Faces outside the detection area were already removed; with no area set, use P01's size rule.
        var band = SgDistance.Enabled(_opt.MinDistanceCm, _opt.MaxDistanceCm);
        var near = tracked.Where(t => t.Box.Conf >= 0.6 && (band || t.HFrac >= _opt.PrimaryMinHFrac)).ToList();
        _lastNearFaces = near.Count;

        string? reason = null;
        if (_opt.LockOnMultipleFaces && near.Count >= 2)
            reason = "multiple_persons";
        else if (_opt.LockOnUnknownPerson && _tracker.IdentitySource == "login_face"
                 && !near.Any(t => t.IsPrimary)
                 && near.Any(t => t.Sim is { } s && s < _opt.LoginFaceThreshold))
            reason = "unknown_person";

        if (reason is null)
        {
            _personStreak = 0;
            _personArmed = true;
            return;
        }
        // Wrong / extra person: lock on the FIRST frame (no streak, no wait).
        if (++_personStreak < 1 || !_personArmed) return;
        _personArmed = false;
        _statPersonAlerts++;
        byte[]? jpeg = null;
        try { Cv2.ImEncode(".jpg", annotated, out jpeg, new ImageEncodingParam(ImwriteFlags.JpegQuality, _opt.SnapshotJpegQuality)); }
        catch { /* the alert still goes out without the picture */ }
        Session.LogPersonAlert(reason, near.Count, activePid, frontS, jpeg);
    }

    /// <summary>Process one BGR frame. Returns the annotated frame (caller disposes) and the status.</summary>
    public (Mat Annotated, JsonObject Status) ProcessFrame(Mat frameBgr, double? nowMono = null)
    {
        var t0 = Stopwatch.GetTimestamp();
        var mono = nowMono ?? _clock.Elapsed.TotalSeconds;
        var rawDt = Math.Max(1e-3, mono - _prevMono);
        if (_statFrames > 0) // the first frame has no previous frame to measure against
            _frameIntervalEma = _frameIntervalEma <= 0 ? Math.Min(rawDt, 5.0) : 0.5 * _frameIntervalEma + 0.5 * Math.Min(rawDt, 5.0);
        var dtS = Math.Min(1.0, rawDt);
        _prevMono = mono;

        int w = frameBgr.Cols, h = frameBgr.Rows;
        var annotated = frameBgr.Clone();

        var yunetAll = _id.Detect(frameBgr);
        var yunet = yunetAll;
        // Detection area: only faces inside MIN..MAX cm reach the tracker (presence, P01, overlay). The phone
        // check still gets every YuNet face so it measures each person the same way and drops the far ones.
        if (SgDistance.Enabled(_opt.MinDistanceCm, _opt.MaxDistanceCm))
            yunet = yunetAll.Where(f => SgDistance.InBand(
                SgDistance.FaceFracToCm((f.Box.Y2 - f.Box.Y1) / Math.Max(1.0, h)),
                _opt.MinDistanceCm, _opt.MaxDistanceCm)).ToList();
        var tracked = _tracker.Update(frameBgr, yunet, w, h, dtS);
        var primary = tracked.FirstOrDefault(t => t.IsPrimary);
        Session.Update(primary, dtS, mono);

        // fresh = a new phone-check result is available this frame (one streak step per phone check).
        var primaryBox = primary?.Box;
        var (det, fresh, analysed) = _opt.AsyncCapture
            ? NextCaptureAsync(frameBgr, yunetAll, primaryBox, mono)
            : (RunCaptureNow(frameBgr, yunetAll, primaryBox, mono), true, null);
        _analysedFrame?.Dispose();
        _analysedFrame = analysed;
        var maxP = det.FrameMaxProb;
        var inferMsNow = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        _statInferMsEma = _statInferMsEma <= 0 ? inferMsNow : 0.7 * _statInferMsEma + 0.3 * inferMsNow;
        var streakOn = EffectiveStreak(_opt.StreakOn);
        var streakOff = EffectiveStreak(_opt.StreakOff);
        var phoneSeen = false;
        if (fresh)
        {
            _lastDet = det;
            _statFar += det.OutOfAreaDropped;
            var wasAlert = AlertActive;
            // Strict mode: a phone in view is enough — lock on this very check (no "pointed at the
            // screen" score, no waiting for a streak of slow CPU checks).
            // A phone box the mouse model vetoed is a computer mouse, never a phone in view.
            phoneSeen = _opt.LockOnAnyPhone && det.Outcomes.Any(o => o.Tag != "SAFE: MOUSE");
            var phoneHit = _opt.MergedPhone ? maxP > 0.0 : maxP >= _capture.AlertThresh;
            if (phoneHit || phoneSeen)
            {
                PosStreak++;
                _safeStreak = 0;
                if (phoneSeen || PosStreak >= streakOn) AlertActive = true;
            }
            else
            {
                _safeStreak++;
                PosStreak = 0;
                if (_safeStreak >= streakOff) AlertActive = false;
            }
            if (AlertActive && !wasAlert) _statAlerts++;
            if (det.Mobiles.Count > 0) { _statFramesWithPhone++; _statLastPhoneUtc = DateTime.UtcNow; }
            // v3.1 watch / earbuds hysteresis (Python: gate.update(bool(items) and enabled)).
            _watchGate.Update(det.Watches.Count > 0 && _watchEnabled);
            _earbudsGate.Update(det.Earbuds.Count > 0 && _earbudsEnabled);
            if (!_watchGate.Active) _watchArmed = true;
            if (!_earbudsGate.Active) _earbudsArmed = true;
            if (det.Watches.Count > 0) _statWatchFrames++;
            if (det.Earbuds.Count > 0) _statEarbudsFrames++;
            _statMouseVetoed += det.MouseVetoed;
            _statWatchRescued += det.WatchRescued;
            _statWatchZoomed += det.WatchZoomed;
            _statMaxWatchConf = Math.Max(_statMaxWatchConf, det.MaxWatchConf);
            _statMaxEarbudsConf = Math.Max(_statMaxEarbudsConf, det.MaxEarbudsConf);
            foreach (var o in det.Outcomes)
            {
                if (o.Tag == "SAFE: DESK REST") _statSafeDesk++;
                else if (o.Tag == "SAFE: EAR CALL") _statSafeEar++;
                else if (o.Status == "PASSIVE") _statPassive++;
                else if (o.Status is "ACTIVE" or "PHONE") _statActive++;
            }
            _statMaxP = Math.Max(_statMaxP, maxP);
        }
        CurrentStreakOn = streakOn;

        var inferMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        _statFrames++;
        _fpsEma = 0.85 * _fpsEma + 0.15 * Math.Min(120.0, 1000.0 / Math.Max(1.0, inferMs));

        var activePid = _tracker.Enrolled ? _tracker.PrimaryPid
            : _tracker.IdentitySource == "none" ? "NO FACE DATA" : "UNENROLLED";
        var frontS = _tracker.FrontS;

        // A fresh phone result was computed on an OLDER frame (a phone check takes seconds on a slow
        // CPU). Draw it on that frame, so the alert picture shows the phone that was actually seen —
        // not the newest frame, where the phone may already be gone.
        var clean = frameBgr;
        if (fresh && (det.Mobiles.Count > 0 || det.Watches.Count > 0 || det.Earbuds.Count > 0)
            && _analysedFrame is { IsDisposed: false } seen && seen.Rows == h && seen.Cols == w)
        {
            annotated.Dispose();
            annotated = seen.Clone();
            clean = seen;
        }
        // Evidence: an alert raised during this frame also carries the same picture WITHOUT the
        // boxes / skeleton (SgEvent.CleanJpeg). Reference only — encoded only when an alert fires.
        Session.CleanFrame = clean;

        var gadgets = GadgetHud();
        SgRecorder.RenderAnnotations(annotated, tracked, det, Session, activePid, frontS, AlertActive, PosStreak,
            streakOn, _fpsEma, _capture.AlertThresh, _opt.ShowPoseOverlay, _recorder.RecordSession, gadgets);

        _overlay = new LiveOverlay(tracked, det, activePid, frontS, AlertActive, PosStreak, _fpsEma, w, h, DateTime.UtcNow, gadgets);
        CheckPersons(tracked, annotated, activePid, frontS);
        if (fresh) EmitGadgetAlerts(det, annotated, activePid, frontS, mono);

        var (snap, clip) = _recorder.Step(annotated, AlertActive, fresh ? maxP : 0.0, _capture.AlertThresh, activePid, frontS,
            phoneAlert: fresh && (phoneSeen || (_opt.MergedPhone && maxP > 0.0)));
        Session.CleanFrame = null; // the frame belongs to the caller / is replaced next frame

        var status = new JsonObject
        {
            ["timestamp"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            ["backend"] = "onnx",
            ["session_state"] = Session.State,
            ["primary_id"] = activePid,
            ["primary_enrolled"] = _tracker.Enrolled,
            ["identity_source"] = _tracker.IdentitySource,
            ["front_time_s"] = Math.Round(frontS, 2),
            ["front_time_hms"] = SgGeometry.FmtHms(frontS),
            ["present_total_s"] = Math.Round(Session.PresentTotalS, 2),
            ["absent_total_s"] = Math.Round(Session.AbsentTotalS, 2),
            ["alert_active"] = AlertActive || _watchGate.Active || _earbudsGate.Active,
            ["capture_prob"] = Math.Round(maxP, 4),
            ["alert_threshold"] = Math.Round(_capture.AlertThresh, 2),
            ["num_faces"] = tracked.Count,
            ["num_mobiles"] = det.Mobiles.Count,
            ["num_watches"] = det.Watches.Count,
            ["num_earbuds"] = det.Earbuds.Count,
            ["phone_alert_active"] = AlertActive,
            ["watch_alert_active"] = _watchGate.Active,
            ["earbuds_alert_active"] = _earbudsGate.Active,
            ["active_alerts"] = ActiveAlerts(),
            ["watch_max_conf"] = Math.Round(det.MaxWatchConf, 4),
            ["earbuds_max_conf"] = Math.Round(det.MaxEarbudsConf, 4),
            ["mouse_vetoed"] = det.MouseVetoed,
            ["detections"] = Detections(tracked, det),
            ["fps"] = Math.Round(_fpsEma, 1),
            ["infer_ms"] = Math.Round(inferMs, 1),
            ["snapshot_saved"] = snap,
            ["active_clip"] = clip,
            ["session_dir"] = Session.SessionDir,
            ["outcomes"] = new JsonArray(det.Outcomes
                .Select(o => (JsonNode)new JsonArray(o.Status, Math.Round(o.P, 4))).ToArray()),
        };
        LastStatus = status;
        return (annotated, status);
    }

    /// <summary>
    /// Draw the latest detection onto a live webcam frame (any thread). Boxes are scaled when the
    /// frame size differs; the bottom line says how old the detection is.
    /// </summary>
    public void DrawLive(Mat frameBgr)
    {
        var o = _overlay;
        int w = frameBgr.Cols, h = frameBgr.Rows;
        if (o is null)
        {
            SgRecorder.DrawStatusBanner(frameBgr, "SCREENGUARD: starting… (first analysis running)", new Scalar(60, 65, 85));
            return;
        }
        var faces = o.Faces;
        var det = o.Det;
        if (o.Width != w || o.Height != h)
        {
            double sx = w / (double)o.Width, sy = h / (double)o.Height;
            ScoredBox S(ScoredBox b) => new((float)(b.X1 * sx), (float)(b.Y1 * sy), (float)(b.X2 * sx), (float)(b.Y2 * sy), b.Conf);
            faces = o.Faces.Select(f => new TrackedFace
            {
                Box = S(f.Box), Row = f.Row, HFrac = f.HFrac, Area = f.Area, Pid = f.Pid, FrontS = f.FrontS,
                IsPrimary = f.IsPrimary, Sim = f.Sim,
            }).ToList();
            det = new CaptureResult
            {
                Persons = o.Det.Persons, Mobiles = o.Det.Mobiles.Select(S).ToList(), Outcomes = o.Det.Outcomes,
                Watches = o.Det.Watches.Select(S).ToList(), Earbuds = o.Det.Earbuds.Select(S).ToList(),
                KinDebug = o.Det.KinDebug, FrameMaxProb = o.Det.FrameMaxProb, ImgSz = o.Det.ImgSz,
            };
        }
        SgRecorder.RenderAnnotations(frameBgr, faces, det, Session, o.Pid, o.FrontS, o.Alert, o.PosStreak,
            CurrentStreakOn, o.Fps, _capture.AlertThresh, _opt.ShowPoseOverlay, _recorder.RecordSession, o.Gadgets);
        var age = (DateTime.UtcNow - o.AtUtc).TotalSeconds;
        Cv2.PutText(frameBgr, $"detection {age:0.0}s ago | p={o.Det.FrameMaxProb:0.00}", new Point(8, h - 10),
            HersheyFonts.HersheySimplex, 0.45, age > 10 ? new Scalar(0, 165, 255) : new Scalar(230, 230, 230), 1, LineTypes.AntiAlias);
    }

    private JsonArray ActiveAlerts()
    {
        var a = new JsonArray();
        if (AlertActive) a.Add("PHONE");
        if (_watchGate.Active) a.Add("WATCH");
        if (_earbudsGate.Active) a.Add("EARBUDS");
        return a;
    }

    /// <summary>Structured detection list (v3.1 status "detections"): faces, phones (+ outcome), watches, earbuds.</summary>
    private static JsonArray Detections(List<TrackedFace> tracked, CaptureResult det)
    {
        static JsonArray Box(ScoredBox b) => new(Math.Round(b.X1, 1), Math.Round(b.Y1, 1), Math.Round(b.X2, 1), Math.Round(b.Y2, 1));
        var list = new JsonArray();
        foreach (var t in tracked)
            list.Add(new JsonObject
            {
                ["class_name"] = "face", ["conf"] = Math.Round(t.Box.Conf, 4), ["bbox_xyxy"] = Box(t.Box),
                ["person_id"] = t.Pid, ["is_primary"] = t.IsPrimary,
            });
        for (var i = 0; i < det.Mobiles.Count; i++)
        {
            var o = i < det.Outcomes.Count ? det.Outcomes[i] : new MobileOutcome("SAFE", "SAFE", 0);
            list.Add(new JsonObject
            {
                ["class_name"] = "phone", ["conf"] = Math.Round(det.Mobiles[i].Conf, 4), ["bbox_xyxy"] = Box(det.Mobiles[i]),
                ["status"] = o.Status, ["label"] = o.Tag, ["capture_prob"] = Math.Round(o.P, 4),
            });
        }
        foreach (var b in det.Watches)
            list.Add(new JsonObject { ["class_name"] = "wristwatch", ["conf"] = Math.Round(b.Conf, 4), ["bbox_xyxy"] = Box(b) });
        foreach (var b in det.Earbuds)
            list.Add(new JsonObject { ["class_name"] = "earbuds", ["conf"] = Math.Round(b.Conf, 4), ["bbox_xyxy"] = Box(b) });
        return list;
    }

    /// <summary>
    /// Watch / earbuds gate just turned on (and this check still sees the item): one WRISTWATCH_ALERT /
    /// EARBUDS_ALERT with the annotated picture. Re-armed once the gate turns off; never more often than
    /// the snapshot cooldown per type. Alert only — no lock.
    /// </summary>
    private void EmitGadgetAlerts(CaptureResult det, Mat annotated, string pid, double frontS, double mono)
    {
        void Try(string evType, string kind, SgStreakGate gate, ref bool armed, ref double lastMono, List<ScoredBox> items, ref long counter)
        {
            if (!gate.Active || !armed || items.Count == 0) return;
            if (mono - lastMono < _opt.SnapshotCooldownSec) return;
            armed = false;
            lastMono = mono;
            counter++;
            byte[]? jpeg = null;
            try { Cv2.ImEncode(".jpg", annotated, out jpeg, new ImageEncodingParam(ImwriteFlags.JpegQuality, _opt.SnapshotJpegQuality)); }
            catch { /* the alert still goes out without the picture */ }
            Session.LogGadgetAlert(evType, kind, items, pid, frontS, jpeg, _opt.SaveSnapshots);
        }
        if (_watchEnabled)
            Try("WRISTWATCH_ALERT", "wristwatch", _watchGate, ref _watchArmed, ref _lastWatchAlertMono, det.Watches, ref _statWatchAlerts);
        if (_earbudsEnabled)
            Try("EARBUDS_ALERT", "earbuds", _earbudsGate, ref _earbudsArmed, ref _lastEarbudsAlertMono, det.Earbuds, ref _statEarbudsAlerts);
    }

    /// <summary>
    /// Vision host: the models stay loaded from boot and each sign-in only starts a new session —
    /// the previous one is finalized, the signed-in employee's face templates become the identity,
    /// and events go to <paramref name="onEvent"/>. No model is reloaded (this is what makes the
    /// sign-in instant).
    /// </summary>
    public void BeginSession(string sessionDir, string sessionId, Action<SgEvent>? onEvent,
        IReadOnlyList<float[]> loginTemplates, string personId)
    {
        WaitCapture();
        if (!_closed) { try { Close(); } catch { /* best effort */ } }
        _tracker.SeedFromLoginTemplates(loginTemplates, personId, _opt.LoginFaceThreshold);
        _tracker.Reset();
        Directory.CreateDirectory(sessionDir);
        Session = new SgSessionTracker(sessionDir, sessionId, _opt.AbsentGraceSec, onEvent);
        _recorder = new SgRecorder(Session, _opt);
        Session.StatsProvider = Stats;
        _prevMono = _clock.Elapsed.TotalSeconds;
        _safeStreak = 0;
        _personStreak = 0;
        _personArmed = true;
        _watchGate.Reset();
        _earbudsGate.Reset();
        _watchArmed = _earbudsArmed = true;
        AlertActive = false;
        PosStreak = 0;
        _closed = false;
    }

    /// <summary>Finalize videos + CSV/JSON logs and emit SESSION_END. Safe to call twice.</summary>
    public JsonObject? Close()
    {
        if (_closed) return null;
        _closed = true;
        _recorder.Dispose();
        var perPerson = _tracker.Enrolled
            ? new Dictionary<string, double> { [_tracker.PrimaryPid] = _tracker.FrontS }
            : new Dictionary<string, double>();
        return Session.Finalize(perPerson, _recorder.SessionVideoName);
    }

    public void Dispose()
    {
        WaitCapture(); // the background phone check must finish before its models are released
        try { Close(); } catch { /* finalize is best-effort */ }
        _capture.Dispose();
        _id.Dispose();
        _motionRef?.Dispose();
        _analysedFrame?.Dispose();
    }
}

/// <summary>Port of v3.1 StreakGate: on_frames hits in a row turn it on, off_frames misses in a row turn it off.</summary>
public sealed class SgStreakGate
{
    public SgStreakGate(int onFrames, int offFrames)
    {
        OnFrames = Math.Max(1, onFrames);
        OffFrames = Math.Max(1, offFrames);
    }

    public int OnFrames { get; }
    public int OffFrames { get; }
    public int Pos { get; private set; }
    public int Neg { get; private set; }
    public bool Active { get; private set; }

    public void Reset()
    {
        Pos = 0;
        Neg = 0;
        Active = false;
    }

    public bool Update(bool hit)
    {
        if (hit)
        {
            Pos++;
            Neg = 0;
            if (Pos >= OnFrames) Active = true;
        }
        else
        {
            Neg++;
            Pos = 0;
            if (Neg >= OffFrames) Active = false;
        }
        return Active;
    }
}
