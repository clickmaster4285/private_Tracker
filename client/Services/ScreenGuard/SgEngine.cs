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
    public int OrtThreads { get; init; } = 2;
    /// <summary>Employee's enrolled login face templates (buffalo_l 512-D). Empty = first-face P01.</summary>
    public IReadOnlyList<float[]> LoginTemplates { get; init; } = Array.Empty<float[]>();
    /// <summary>Face lock recognition model (w600k_r50.onnx) used to compare with the templates.</summary>
    public string? LoginRecognizerPath { get; init; }
    public string LoginPersonId { get; init; } = "P01";
    public double LoginFaceThreshold { get; init; } = 0.45;

    public static ScreenGuardOptions FromConfig(AppConfig c) => new()
    {
        UseCocoFallback = c.ScreenGuardCocoFallback,
        Threshold = c.ScreenGuardThreshold,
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
    private long _statFrames, _statFramesWithPhone, _statSafeDesk, _statSafeEar, _statPassive, _statActive, _statAlerts;
    private double _statMaxP, _statInferMsEma;
    private DateTime? _statLastPhoneUtc;
    private long _statCaptureRuns, _statCaptureSkipped;
    private Mat? _motionRef;                // 16×12 grey of the last frame the phone pipeline saw
    private double _lastCaptureMono = double.NegativeInfinity;
    private CaptureResult? _lastDet;
    // Alert timing uses phone-pipeline frames only (skipped frames are fast and would fake a fast PC).
    private double _captureIntervalEma, _captureMsEma;
    private bool _closed;

    public SgEngine(SgModelSet models, ScreenGuardOptions opt, string sessionDir, string sessionId, Action<SgEvent>? onEvent)
    {
        _opt = opt;
        using var ortOpts = new SessionOptions
        {
            IntraOpNumThreads = Math.Clamp(opt.OrtThreads, 1, 8),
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
        if (useLogin && _id.UsesLoginModel)
            _tracker.SeedFromLoginTemplates(opt.LoginTemplates, opt.LoginPersonId, opt.LoginFaceThreshold);
        _capture = new SgCaptureDetector(models, opt, ortOpts);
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
        ["inferMs"] = Math.Round(_statInferMsEma, 0),
        ["streakOn"] = CurrentStreakOn,
        ["framesWithPhone"] = _statFramesWithPhone,
        ["safeDeskRest"] = _statSafeDesk,
        ["safeEarCall"] = _statSafeEar,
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

        var yunet = _id.Detect(frameBgr);
        var tracked = _tracker.Update(frameBgr, yunet, w, h, dtS);
        var primary = tracked.FirstOrDefault(t => t.IsPrimary);
        Session.Update(primary, dtS, mono);

        CaptureResult det;
        if (ShouldRunCapture(frameBgr, mono))
        {
            var c0 = Stopwatch.GetTimestamp();
            det = _capture.DetectAndClassify(frameBgr, yunet);
            var capMs = Stopwatch.GetElapsedTime(c0).TotalMilliseconds;
            _captureMsEma = _captureMsEma <= 0 ? capMs : 0.6 * _captureMsEma + 0.4 * capMs;
            if (_statCaptureRuns > 0 && !double.IsNegativeInfinity(_lastCaptureMono))
            {
                var gap = Math.Min(mono - _lastCaptureMono, 5.0);
                _captureIntervalEma = _captureIntervalEma <= 0 ? gap : 0.5 * _captureIntervalEma + 0.5 * gap;
            }
            _lastCaptureMono = mono;
            _statCaptureRuns++;
        }
        else
        {
            // Nothing moved and no phone was in view: same answer as last time, no heavy inference.
            det = new CaptureResult { ImgSz = _capture.Stage1ImgSz };
            _statCaptureSkipped++;
        }
        _lastDet = det;
        var maxP = det.FrameMaxProb;
        var inferMsNow = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        _statInferMsEma = _statInferMsEma <= 0 ? inferMsNow : 0.7 * _statInferMsEma + 0.3 * inferMsNow;
        var streakOn = EffectiveStreak(_opt.StreakOn);
        var streakOff = EffectiveStreak(_opt.StreakOff);
        var wasAlert = AlertActive;
        if (maxP >= _capture.AlertThresh)
        {
            PosStreak++;
            _safeStreak = 0;
            if (PosStreak >= streakOn) AlertActive = true;
        }
        else
        {
            _safeStreak++;
            PosStreak = 0;
            if (_safeStreak >= streakOff) AlertActive = false;
        }
        if (AlertActive && !wasAlert) _statAlerts++;
        CurrentStreakOn = streakOn;

        var inferMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        _statFrames++;
        if (det.Mobiles.Count > 0) { _statFramesWithPhone++; _statLastPhoneUtc = DateTime.UtcNow; }
        foreach (var o in det.Outcomes)
        {
            if (o.Tag == "SAFE: DESK REST") _statSafeDesk++;
            else if (o.Tag == "SAFE: EAR CALL") _statSafeEar++;
            else if (o.Status == "PASSIVE") _statPassive++;
            else if (o.Status == "ACTIVE") _statActive++;
        }
        _statMaxP = Math.Max(_statMaxP, maxP);
        _fpsEma = 0.85 * _fpsEma + 0.15 * Math.Min(120.0, 1000.0 / Math.Max(1.0, inferMs));

        var activePid = _tracker.Enrolled ? _tracker.PrimaryPid : "UNENROLLED";
        var frontS = _tracker.FrontS;

        SgRecorder.RenderAnnotations(annotated, tracked, det, Session, activePid, frontS, AlertActive, PosStreak,
            streakOn, _fpsEma, _capture.AlertThresh, _opt.ShowPoseOverlay, _recorder.RecordSession, _capture.UseFallback);

        _overlay = new LiveOverlay(tracked, det, activePid, frontS, AlertActive, PosStreak, _fpsEma, w, h, DateTime.UtcNow);

        var (snap, clip) = _recorder.Step(annotated, AlertActive, maxP, _capture.AlertThresh, activePid, frontS);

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
        try { Close(); } catch { /* finalize is best-effort */ }
        _capture.Dispose();
        _id.Dispose();
        _motionRef?.Dispose();
    }
}
