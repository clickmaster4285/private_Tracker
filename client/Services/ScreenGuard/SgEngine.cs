using System.Diagnostics;
using System.Text.Json.Nodes;
using client.Configuration;
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;

namespace client.Services.ScreenGuard;

/// <summary>All ScreenGuard tunables (config.yaml equivalents), read from ALPHA_SCREENGUARD_*.</summary>
public sealed record ScreenGuardOptions
{
    public bool UseCocoFallback { get; init; }
    public double Stage1Conf { get; init; } = 0.20;
    public double CocoPhoneConf { get; init; } = 0.25;
    public double PoseKptConf { get; init; } = 0.25;
    public double Threshold { get; init; } = 0.50;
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
    public int SnapshotJpegQuality { get; init; } = 80;
    public Size YuNetInputSize { get; init; } = new(640, 360);
    public float YuNetScoreThresh { get; init; } = 0.60f;
    public double PrimaryMinHFrac { get; init; } = 0.14;
    public double AbsentGraceSec { get; init; } = 1.5;
    public double ReidSimThresh { get; init; } = 0.34;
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
    /// <summary>Face lock recognition model (w600k_r50.onnx) used to compare with the templates.</summary>
    public string? LoginRecognizerPath { get; init; }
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

    public static ScreenGuardOptions FromConfig(AppConfig c) => new()
    {
        UseCocoFallback = c.ScreenGuardCocoFallback,
        Threshold = c.ScreenGuardThreshold,
        Stage1Conf = c.ScreenGuardPhoneConf,
        CocoPhoneConf = c.ScreenGuardCocoPhoneConf,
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
        LoginFaceThreshold = c.ScreenGuardLoginFaceThreshold,
        RequireLoginFace = c.ScreenGuardUseLoginFace,
        CaptureDuty = c.ScreenGuardMaxCpuDuty,
        LockOnAnyPhone = c.ScreenGuardLockOnAnyPhone,
    };
}

/// <summary>Local paths of the ONNX models (downloaded from the API into LocalAppData).</summary>
public sealed class SgModelSet
{
    public string YuNet { get; init; } = "";
    public string SFace { get; init; } = "";
    public string Stage1 { get; init; } = "";
    public string Pose { get; init; } = "";
    public string? Coco { get; init; }
    public string Stage3 { get; init; } = "";
    public string Stage3Config { get; init; } = "";

    /// <summary>Flat folder (the client cache) or the handover layout (face models + onnx\ subfolder).</summary>
    public static SgModelSet FromDir(string dir)
    {
        string F(string name)
        {
            var flat = Path.Combine(dir, name);
            var sub = Path.Combine(dir, "onnx", name);
            return File.Exists(flat) || !File.Exists(sub) ? flat : sub;
        }
        return new SgModelSet
        {
            YuNet = F("face_detection_yunet_2023mar.onnx"),
            SFace = F("face_recognition_sface_2021dec.onnx"),
            Stage1 = F("stage1_yolo_best.onnx"),
            Pose = F("yolo11n-pose.onnx"),
            Coco = F("yolo11x.onnx"),
            Stage3 = F("stage3_fusion.onnx"),
            Stage3Config = F("stage3_config.json"),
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
    private readonly SgRecorder _recorder;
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
    // Alert timing uses phone-pipeline frames only (skipped frames are fast and would fake a fast PC).
    private double _captureIntervalEma, _captureMsEma;
    private bool _closed;

    /// <summary>Threads the phone worker may use in total (shown in the stats).</summary>
    public int PhoneWorkerThreads { get; }

    /// <summary>Where the phone models run, e.g. "GPU: NVIDIA GeForce GTX 1650 (4096 MB)" or "CPU (10 threads)".</summary>
    public string Accelerator { get; private set; } = "CPU";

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
        var perModel = opt.UseCocoFallback ? Math.Max(1, PhoneWorkerThreads / 2) : PhoneWorkerThreads;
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
        var useLogin = opt.LoginTemplates.Count > 0 && File.Exists(opt.LoginRecognizerPath ?? "");
        _id = new SgFaceIdentity(models.YuNet, models.SFace, opt.YuNetInputSize, opt.YuNetScoreThresh, ortOpts,
            useLogin ? opt.LoginRecognizerPath : null);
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
    }

    /// <summary>Latest detection, redrawn on every live webcam frame (the "ScreenGuard Detection" stream source).</summary>
    private sealed record LiveOverlay(List<TrackedFace> Faces, CaptureResult Det, string Pid, double FrontS,
        bool Alert, int PosStreak, double Fps, int Width, int Height, DateTime AtUtc);
    private volatile LiveOverlay? _overlay;

    public SgSessionTracker Session { get; }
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

        var phoneContext = AlertActive || PosStreak > 0 || (_lastDet?.Mobiles.Count ?? 0) > 0;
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
        ["captureRuns"] = _statCaptureRuns,
        ["captureSkipped"] = _statCaptureSkipped,
    };

    public void ResetPrimary() => _tracker.Reset();

    /// <summary>Phone check on this thread (CLI / parity): one result per frame.</summary>
    private CaptureResult RunCaptureNow(Mat frameBgr, List<YuNetFace> faces, double mono)
    {
        if (!ShouldRunCapture(frameBgr, mono))
        {
            // Nothing moved and no phone was in view: same answer as last time, no heavy inference.
            _statCaptureSkipped++;
            return new CaptureResult { ImgSz = _capture.Stage1ImgSz };
        }
        var c0 = Stopwatch.GetTimestamp();
        var det = _capture.DetectAndClassify(frameBgr, faces);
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
    private (CaptureResult Det, bool Fresh, Mat? Analysed) NextCaptureAsync(Mat frameBgr, List<YuNetFace> faces, double mono)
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
                _captureFrame = clone;
                _captureTask = Task.Run(() =>
                {
                    var c0 = Stopwatch.GetTimestamp();
                    var r = _capture.DetectAndClassify(clone, snapshotFaces);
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
        try { Cv2.ImEncode(".jpg", annotated, out jpeg, new ImageEncodingParam(ImwriteFlags.JpegQuality, 85)); }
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
        var (det, fresh, analysed) = _opt.AsyncCapture ? NextCaptureAsync(frameBgr, yunetAll, mono) : (RunCaptureNow(frameBgr, yunetAll, mono), true, null);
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
            phoneSeen = _opt.LockOnAnyPhone && det.Mobiles.Count > 0;
            if (maxP >= _capture.AlertThresh || phoneSeen)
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
            foreach (var o in det.Outcomes)
            {
                if (o.Tag == "SAFE: DESK REST") _statSafeDesk++;
                else if (o.Tag == "SAFE: EAR CALL") _statSafeEar++;
                else if (o.Status == "PASSIVE") _statPassive++;
                else if (o.Status == "ACTIVE") _statActive++;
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
        if (fresh && det.Mobiles.Count > 0 && _analysedFrame is { IsDisposed: false } seen && seen.Rows == h && seen.Cols == w)
        {
            annotated.Dispose();
            annotated = seen.Clone();
        }

        SgRecorder.RenderAnnotations(annotated, tracked, det, Session, activePid, frontS, AlertActive, PosStreak,
            streakOn, _fpsEma, _capture.AlertThresh, _opt.ShowPoseOverlay, _recorder.RecordSession, _capture.UseFallback);

        _overlay = new LiveOverlay(tracked, det, activePid, frontS, AlertActive, PosStreak, _fpsEma, w, h, DateTime.UtcNow);
        CheckPersons(tracked, annotated, activePid, frontS);

        var (snap, clip) = _recorder.Step(annotated, AlertActive, fresh ? maxP : 0.0, _capture.AlertThresh, activePid, frontS,
            phoneAlert: fresh && phoneSeen);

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
            ["alert_active"] = AlertActive,
            ["capture_prob"] = Math.Round(maxP, 4),
            ["alert_threshold"] = Math.Round(_capture.AlertThresh, 2),
            ["num_faces"] = tracked.Count,
            ["num_mobiles"] = det.Mobiles.Count,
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
                KinDebug = o.Det.KinDebug, FrameMaxProb = o.Det.FrameMaxProb, ImgSz = o.Det.ImgSz,
            };
        }
        SgRecorder.RenderAnnotations(frameBgr, faces, det, Session, o.Pid, o.FrontS, o.Alert, o.PosStreak,
            CurrentStreakOn, o.Fps, _capture.AlertThresh, _opt.ShowPoseOverlay, _recorder.RecordSession, _capture.UseFallback);
        var age = (DateTime.UtcNow - o.AtUtc).TotalSeconds;
        Cv2.PutText(frameBgr, $"detection {age:0.0}s ago | p={o.Det.FrameMaxProb:0.00}", new Point(8, h - 10),
            HersheyFonts.HersheySimplex, 0.45, age > 10 ? new Scalar(0, 165, 255) : new Scalar(230, 230, 230), 1, LineTypes.AntiAlias);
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
