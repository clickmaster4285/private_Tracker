using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using client.Core;

namespace client.Services.FaceVerify;

public sealed class FaceMatchResult
{
    /// <summary>True only after consecutive-frame + motion PAD gates pass.</summary>
    public bool Matched { get; init; }
    public double Score { get; init; }
    public string Detail { get; init; } = "";
    public Mat? PreviewBgr { get; init; }
    public int MatchStreak { get; init; }
    /// <summary>This frame alone cleared the cosine threshold (before streak/PAD).</summary>
    public bool FrameAboveThreshold { get; init; }
    /// <summary>Face gate (1:N): employee whose template scored best on this frame.</summary>
    public string MatchedEmployeeId { get; init; } = "";
}

/// <summary>
/// Windows webcam → ORT SCRFD (det_10g) → LMEDS align 112 → buffalo_l w600k_r50 → cosine vs local templates.
/// Must stay numerically aligned with server/face_worker (face-preprocess-v2-buffalo-l).
/// </summary>
public sealed class FaceRecognitionEngine : IDisposable
{
    private static readonly Point2f[] ArcFace5 =
    {
        new(38.2946f, 51.6963f),
        new(73.5318f, 51.5014f),
        new(56.0252f, 71.7366f),
        new(41.5493f, 92.3655f),
        new(70.7299f, 92.2041f),
    };

    private static readonly int[] FeatStrides = { 8, 16, 32 };
    private const int NumAnchors = 2;
    private const int DetInput = 640;
    private const float DetThresh = 0.5f;
    /// <summary>Lower SCRFD score when frame mean luminance is dim.</summary>
    private const float DetThreshDim = 0.35f;
    private const float QualityScoreFloor = 0.65f;
    private const float QualityScoreFloorDim = 0.55f;
    /// <summary>Mean gray &lt; this → CLAHE + dim det/quality floors.</summary>
    private const double DimLumaMean = 70.0;
    private const float NmsThresh = 0.4f;
    private const int MinFacePx = 60;
    private const int RequiredMatchStreak = 3;
    private const double MinMotionPx = 6.0;
    private const int MinFrameSpacingMs = 180;
    /// <summary>~50–70 cm org band: face height / frame height (laptop webcam FOV).</summary>
    private const float DistanceMinFrac = 0.25f;
    private const float DistanceMaxFrac = 0.48f;

    private VideoCapture? _cam;
    private WebcamSharedMemoryReader? _shmReader;
    private bool _useSharedMemory;
    private InferenceSession? _det;
    private InferenceSession? _rec;
    private string _detInput = "input.1";
    private string _recInput = "input.1";
    private string[] _detOutputs = Array.Empty<string>();
    private bool _useKps = true;
    private readonly Dictionary<(int, int, int), float[,]> _centerCache = new();
    private readonly List<(string? PoseId, float[] Vector)> _templates = new();
    /// <summary>EmployeeId of each entry in <see cref="_templates"/> (face gate identifies 1:N).</summary>
    private readonly List<string> _templateOwners = new();
    /// <summary>The streak (consecutive frames + motion PAD) only counts frames of ONE person.</summary>
    private string _streakOwner = "";
    private double _threshold = 0.8;
    /// <summary>
    /// Face Gate (1:N): the best employee must beat every OTHER employee on this PC by this much,
    /// so two similar-looking employees are never confused. 0 = off (1:1 face lock).
    /// </summary>
    private double _ownerMargin;
    private bool _disposed;
    private int _matchStreak;
    private double _motionAccum;
    private Point2f? _prevCenter;
    private DateTime _lastStreakUtc = DateTime.MinValue;
    /// <summary>Only the preview loop reads the webcam; match samples this clone.</summary>
    private readonly object _frameGate = new();
    private Mat? _latestBgr;

    public bool IsReady =>
        (_useSharedMemory || (_cam != null && _cam.IsOpened())) && _rec != null && _det != null && _templates.Count > 0;

    public bool ModelsReady => _rec != null && _det != null;

    /// <summary>True while frames come from the tracker's shared memory (camera owned elsewhere).</summary>
    public bool UsingSharedFrames => _useSharedMemory;

    /// <summary>
    /// Never open the webcam: only read the tracker's shared frames, and just wait while they are
    /// late (no hand-off, so the tracker's webcam monitoring is never switched off). Set before
    /// <see cref="Initialize(IReadOnlyList{LocalFaceTemplate}, double)"/>. Used by the away lock.
    /// </summary>
    public bool SharedFramesOnly { get; set; }

    /// <summary>
    /// Skip the 50-70 cm distance rule (the away lock only asks WHO is there: people at work
    /// often sit closer or lean back, and that must not count as "nobody").
    /// </summary>
    public bool IgnoreDistance { get; set; }

    /// <summary>
    /// Open the webcam at once without waiting for shared frames: nothing publishes them in this
    /// Windows session (the Face Gate screen). Set before Initialize.
    /// </summary>
    public bool DirectCameraOnly { get; set; }

    public void Initialize(IReadOnlyList<LocalFaceTemplate> templates, double threshold)
        => Initialize(templates, threshold, floor: 0.8, ownerMargin: 0);

    /// <param name="floor">Lowest threshold allowed (face lock keeps 0.8; the Face Gate passes its own).</param>
    /// <param name="ownerMargin">Face Gate: required lead of the best employee over the next one.</param>
    public void Initialize(IReadOnlyList<LocalFaceTemplate> templates, double threshold, double floor, double ownerMargin)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Face verify is Windows-only.");

        _threshold = Math.Max(floor, threshold);
        _ownerMargin = Math.Max(0, ownerMargin);
        _templates.Clear();
        _templateOwners.Clear();
        foreach (var t in templates)
        {
            if (t.Vector is { Length: > 0 })
            {
                _templates.Add((t.PoseId, L2Normalize(t.Vector)));
                _templateOwners.Add(t.EmployeeId ?? "");
            }
        }

        LoadModels();

        _cam?.Dispose();
        _cam = null;
        _shmReader?.Dispose();
        _shmReader = null;
        _useSharedMemory = false;

        // Preferred: read the tracker's frames from shared memory (camera already running, no
        // second open). The tracker may still be starting / reopening the camera right after
        // sign-in, so give it a few seconds before falling back.
        if (DirectCameraOnly)
        {
            OpenCameraDirect();
        }
        else if (SharedFramesOnly || WebcamSharedMemoryReader.WaitForProducer(SharedFrameWaitMs))
        {
            _shmReader = new WebcamSharedMemoryReader();
            _useSharedMemory = true;
            _lastSharedFrameAt = Environment.TickCount64;
            Console.Error.WriteLine(SharedFramesOnly
                ? "[face] Shared webcam frames only (the tracker owns the camera)"
                : "[face] Using the tracker's shared webcam frames");
        }
        else
        {
            OpenCameraDirect();
        }
    }

    /// <summary>How long to wait for the tracker's shared frames before opening the camera ourselves.</summary>
    private const int SharedFrameWaitMs = 4000;
    /// <summary>
    /// No new shared frame for this long → switch to the camera directly (not in
    /// <see cref="SharedFramesOnly"/> mode). Long enough to ride out a short hiccup of the
    /// tracker's capture instead of taking the camera away from it (camera off → on).
    /// </summary>
    private const int SharedFrameLostMs = 8000;
    /// <summary>SharedFramesOnly: a frame older than this is no longer used for face checks.</summary>
    private const int SharedFrameStaleMs = 1500;
    private long _lastSharedFrameAt;
    private long _handoffRefreshedAt;

    /// <summary>
    /// Fallback: ask the tracker to release the camera (it closes it within ~1 s), then open it here.
    /// </summary>
    private void OpenCameraDirect()
    {
        _shmReader?.Dispose();
        _shmReader = null;
        _useSharedMemory = false;

        FaceCameraHandoff.Request();
        _handoffRefreshedAt = Environment.TickCount64;
        Exception? last = null;
        var deadline = Environment.TickCount64 + 5000;
        while (true)
        {
            try
            {
                _cam?.Dispose();
                _cam = new VideoCapture(0, VideoCaptureAPIs.DSHOW);
                if (!_cam.IsOpened())
                {
                    _cam.Dispose();
                    _cam = new VideoCapture(0);
                }
                if (_cam.IsOpened())
                    break;
            }
            catch (Exception ex) { last = ex; }
            if (Environment.TickCount64 >= deadline)
            {
                _cam?.Dispose();
                _cam = null;
                throw new InvalidOperationException("Could not open webcam.", last);
            }
            Thread.Sleep(300); // tracker is still releasing it
        }
        TryBoostCameraLowLight(_cam);
        Console.Error.WriteLine("[face] Opened the webcam directly (shared frames unavailable)");
    }

    /// <summary>Load SCRFD + buffalo_l recognition without opening the webcam.</summary>
    public void LoadModels()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Face verify is Windows-only.");
        if (!File.Exists(FacePaths.DetPath))
            throw new FileNotFoundException("buffalo_l det_10g missing", FacePaths.DetPath);
        if (!File.Exists(FacePaths.RecPath))
            throw new FileNotFoundException("buffalo_l w600k_r50 missing", FacePaths.RecPath);

        // Face models stay on the CPU provider. The runtime is the DirectML build (the phone worker
        // uses the NVIDIA card); its onnxruntime.dll needs DirectML.dll beside it (installer ships it).
        var probe = OrtNativeBootstrap.ProbeWindowsLoadError();
        if (probe != null)
            throw new InvalidOperationException(probe);

        OrtNativeBootstrap.EnsureWindows();

        // Cap ORT threads so soft-lock does not pin every core on weak office PCs.
        // ALPHA_FACE_ORT_THREADS (default 2) = IntraOp; InterOp stays 1.
        var threads = ResolveOrtIntraOpThreads();
        var opts = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
        };
        opts.AppendExecutionProvider_CPU();
        Console.Error.WriteLine("[face] ORT EP=CPU, intraOp=" + threads + ", interOp=1");

        try
        {
            _det?.Dispose();
            _rec?.Dispose();
            _det = new InferenceSession(FacePaths.DetPath, opts);
            _rec = new InferenceSession(FacePaths.RecPath, opts);
        }
        catch (TypeInitializationException ex)
        {
            var detail = OrtNativeBootstrap.ProbeWindowsLoadError()
                         ?? UnwrapOrtInit(ex)
                         ?? ex.Message;
            throw new InvalidOperationException(detail, ex);
        }
        catch (DllNotFoundException ex)
        {
            throw new InvalidOperationException(
                OrtNativeBootstrap.ProbeWindowsLoadError() ?? ex.Message, ex);
        }
        _detInput = _det!.InputMetadata.Keys.First();
        _recInput = _rec!.InputMetadata.Keys.First();
        _detOutputs = _det.OutputMetadata.Keys.ToArray();
        _useKps = _detOutputs.Length == 9;
        _centerCache.Clear();
    }

    private static string? UnwrapOrtInit(TypeInitializationException ex)
    {
        var inner = ex.InnerException;
        while (inner != null)
        {
            if (inner is DllNotFoundException or BadImageFormatException)
                return inner.Message;
            if (!string.IsNullOrWhiteSpace(inner.Message)
                && inner.Message.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase))
                return inner.Message;
            inner = inner.InnerException;
        }
        return ex.InnerException?.Message;
    }

    /// <summary>Best-effort auto-exposure / gain for dim offices (DirectShow props vary by webcam).</summary>
    private static void TryBoostCameraLowLight(VideoCapture cam)
    {
        try
        {
            // Many DSHOW drivers: 0.75 = auto exposure on.
            cam.Set(VideoCaptureProperties.AutoExposure, 0.75);
            cam.Set(VideoCaptureProperties.Brightness, Math.Max(cam.Get(VideoCaptureProperties.Brightness), 0.55));
            cam.Set(VideoCaptureProperties.Gain, Math.Max(cam.Get(VideoCaptureProperties.Gain), 0.4));
            cam.Set(VideoCaptureProperties.Contrast, Math.Max(cam.Get(VideoCaptureProperties.Contrast), 0.45));
        }
        catch
        {
            // Driver may reject any property — ignore.
        }
    }

    public float[]? EmbedImageFile(string imagePath)
    {
        if (_rec == null || _det == null)
            LoadModels();
        using var bgr = Cv2.ImRead(imagePath, ImreadModes.Color);
        if (bgr.Empty())
            return null;
        var faces = DetectFaces(bgr);
        if (faces.Count < 1)
            return null;
        var best = faces.OrderByDescending(f => f.W * f.H).First();
        using var aligned = AlignFace112(bgr, best);
        if (aligned == null)
            return null;
        return Embed(aligned);
    }

    public void ResetMatchStreak()
    {
        _streakOwner = "";
        _matchStreak = 0;
        _motionAccum = 0;
        _prevCenter = null;
        _lastStreakUtc = DateTime.MinValue;
    }

    /// <summary>
    /// Fast path for smooth UI: read one webcam frame, stash a clone for matching,
    /// return another clone for the PictureBox. Caller owns and must Dispose the Mat.
    /// Only this method (preview loop) should call <see cref="VideoCapture.Read"/>.
    /// </summary>
    public bool TryGrabPreview(out Mat? previewBgr)
    {
        previewBgr = null;

        if (_useSharedMemory && _shmReader != null)
        {
            if (_shmReader.TryReadLatest(out var frameBgr) && frameBgr != null)
            {
                _lastSharedFrameAt = Environment.TickCount64;
                lock (_frameGate)
                {
                    _latestBgr?.Dispose();
                    _latestBgr = frameBgr; // already our own copy
                    previewBgr = _latestBgr.Clone();
                }
                return true;
            }
            if (SharedFramesOnly)
            {
                // Wait for the tracker. Drop the old frame so nobody judges "no face" from a
                // picture that is no longer live (CompareLatest then says camera_frame_empty).
                if (Environment.TickCount64 - _lastSharedFrameAt > SharedFrameStaleMs)
                {
                    lock (_frameGate)
                    {
                        _latestBgr?.Dispose();
                        _latestBgr = null;
                    }
                }
                return false;
            }
            // Tracker stopped publishing (restart, camera unplugged/reopened): recover on our own.
            if (Environment.TickCount64 - _lastSharedFrameAt > SharedFrameLostMs)
            {
                Console.Error.WriteLine("[face] Shared webcam frames stopped — switching to the camera directly");
                try { OpenCameraDirect(); }
                catch (Exception ex) { Console.Error.WriteLine($"[face] Direct camera failed: {ex.Message}"); }
            }
            return false;
        }

        // Direct mode: keep the hand-off request fresh so the tracker does not reopen the camera.
        if (Environment.TickCount64 - _handoffRefreshedAt > 60_000)
        {
            FaceCameraHandoff.Request();
            _handoffRefreshedAt = Environment.TickCount64;
        }

        if (_cam == null || !_cam.IsOpened())
            return false;
        try
        {
            using var frame = new Mat();
            if (!_cam.Read(frame) || frame.Empty())
                return false;
            lock (_frameGate)
            {
                _latestBgr?.Dispose();
                _latestBgr = frame.Clone();
                previewBgr = _latestBgr.Clone();
            }
            return true;
        }
        catch
        {
            previewBgr?.Dispose();
            previewBgr = null;
            return false;
        }
    }

    /// <summary>
    /// ORT match on the latest frame stashed by <see cref="TryGrabPreview"/>.
    /// Does not touch the webcam (keeps preview smooth / CPU match cadence independent).
    /// </summary>
    public FaceMatchResult CompareLatest(string? poseId = null)
    {
        Mat? work = null;
        lock (_frameGate)
        {
            if (_latestBgr == null || _latestBgr.Empty())
                return new FaceMatchResult { Detail = "camera_frame_empty" };
            work = _latestBgr.Clone();
        }
        using (work)
            return CompareFrame(work, poseId, attachPreview: false);
    }

    /// <summary>Legacy single-shot: grab + compare (tests / callers that need one API).</summary>
    public FaceMatchResult CaptureAndCompare(string? poseId = null)
    {
        if (!TryGrabPreview(out var preview) || preview == null)
            return new FaceMatchResult { Detail = "camera_frame_empty" };
        using (preview)
            return CompareFrame(preview, poseId, attachPreview: true);
    }

    private FaceMatchResult CompareFrame(Mat frame, string? poseId, bool attachPreview)
    {
        try
        {
            if (_rec == null || _det == null)
                return new FaceMatchResult { Detail = "engine_not_ready" };

            Mat? preview = attachPreview ? frame.Clone() : null;
            var dim = IsDimFrame(frame);
            // Detect on CLAHE-enhanced copy when dim; align/embed stay on raw for enrollment parity.
            var faces = DetectFaces(frame, dim);
            if (faces.Count < 1)
            {
                ResetMatchStreak();
                return new FaceMatchResult { PreviewBgr = preview, Detail = "no_face", Score = 0 };
            }
            if (faces.Count > 1)
            {
                ResetMatchStreak();
                return new FaceMatchResult { PreviewBgr = preview, Detail = "multiple_faces", Score = 0 };
            }

            var best = faces[0];
            var dist = IgnoreDistance ? null : CheckFaceDistance(best, frame.Height);
            if (dist != null)
            {
                ResetMatchStreak();
                if (preview != null)
                {
                    Cv2.Rectangle(preview,
                        new Rect((int)best.X, (int)best.Y, (int)best.W, (int)best.H),
                        Scalar.Orange, 2);
                }
                return new FaceMatchResult { PreviewBgr = preview, Detail = dist, Score = 0 };
            }

            var aligned = AlignFace112(frame, best);
            if (aligned == null)
            {
                ResetMatchStreak();
                return new FaceMatchResult { PreviewBgr = preview, Detail = "align_failed", Score = 0 };
            }

            using (aligned)
            {
                var qualityFloor = dim ? QualityScoreFloorDim : QualityScoreFloor;
                if (best.Score < qualityFloor || Math.Max(best.W, best.H) < MinFacePx * 1.2)
                {
                    ResetMatchStreak();
                    return new FaceMatchResult { PreviewBgr = preview, Detail = "low_quality", Score = 0 };
                }

                var emb = Embed(aligned);
                if (emb == null)
                {
                    ResetMatchStreak();
                    return new FaceMatchResult { PreviewBgr = preview, Detail = "embed_failed", Score = 0 };
                }

                var candidates = SelectTemplates(poseId);
                if (candidates.Count == 0)
                    return new FaceMatchResult { PreviewBgr = preview, Detail = "no_templates", Score = 0 };

                var score = 0.0;
                var owner = "";
                var bestPerOwner = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                if (string.IsNullOrWhiteSpace(poseId))
                {
                    for (var i = 0; i < _templates.Count; i++)
                    {
                        var s = Dot(emb, _templates[i].Vector);
                        var o = i < _templateOwners.Count ? _templateOwners[i] : "";
                        if (!bestPerOwner.TryGetValue(o, out var prevBest) || s > prevBest) bestPerOwner[o] = s;
                        if (s > score)
                        {
                            score = s;
                            owner = o;
                        }
                    }
                }
                else
                {
                    foreach (var t in candidates)
                    {
                        var s = Dot(emb, t);
                        if (s > score) score = s;
                    }
                }
                // A different person than the running streak restarts it (no mixing two faces).
                if (owner.Length > 0 && _streakOwner.Length > 0 && owner != _streakOwner)
                    ResetMatchStreak();

                var above = score >= _threshold;
                // Face Gate: too close to another employee's face → don't guess, keep looking.
                if (above && _ownerMargin > 0 && owner.Length > 0)
                {
                    var runnerUp = bestPerOwner.Where(kv => !string.Equals(kv.Key, owner, StringComparison.OrdinalIgnoreCase))
                        .Select(kv => kv.Value).DefaultIfEmpty(0).Max();
                    if (score - runnerUp < _ownerMargin) above = false;
                }
                var center = new Point2f(best.X + best.W / 2f, best.Y + best.H / 2f);
                var now = DateTime.UtcNow;

                if (!above)
                {
                    ResetMatchStreak();
                    if (preview != null)
                    {
                        Cv2.Rectangle(preview,
                            new Rect((int)best.X, (int)best.Y, (int)best.W, (int)best.H),
                            Scalar.OrangeRed, 2);
                    }
                    return new FaceMatchResult
                    {
                        Matched = false,
                        Score = score,
                        Detail = "failed",
                        PreviewBgr = preview,
                        FrameAboveThreshold = false,
                        MatchStreak = 0,
                    };
                }

                if (_lastStreakUtc != DateTime.MinValue
                    && (now - _lastStreakUtc).TotalMilliseconds < MinFrameSpacingMs)
                {
                    if (preview != null)
                    {
                        Cv2.Rectangle(preview,
                            new Rect((int)best.X, (int)best.Y, (int)best.W, (int)best.H),
                            Scalar.Orange, 2);
                    }
                    return new FaceMatchResult
                    {
                        Matched = false,
                        Score = score,
                        Detail = "spacing",
                        PreviewBgr = preview,
                        FrameAboveThreshold = true,
                        MatchStreak = _matchStreak,
                    };
                }

                if (_prevCenter is { } prev)
                {
                    var dx = center.X - prev.X;
                    var dy = center.Y - prev.Y;
                    _motionAccum += Math.Sqrt(dx * dx + dy * dy);
                }
                _prevCenter = center;
                _lastStreakUtc = now;
                _matchStreak++;
                _streakOwner = owner;

                var padOk = _matchStreak < RequiredMatchStreak
                    || _motionAccum >= MinMotionPx;
                var matched = _matchStreak >= RequiredMatchStreak && padOk;
                if (_matchStreak >= RequiredMatchStreak && !padOk)
                {
                    ResetMatchStreak();
                    if (preview != null)
                    {
                        Cv2.Rectangle(preview,
                            new Rect((int)best.X, (int)best.Y, (int)best.W, (int)best.H),
                            Scalar.OrangeRed, 2);
                    }
                    return new FaceMatchResult
                    {
                        Matched = false,
                        Score = score,
                        Detail = "pad_static",
                        PreviewBgr = preview,
                        FrameAboveThreshold = true,
                        MatchStreak = 0,
                    };
                }

                if (preview != null)
                {
                    Cv2.Rectangle(preview,
                        new Rect((int)best.X, (int)best.Y, (int)best.W, (int)best.H),
                        matched ? Scalar.LimeGreen : Scalar.Orange, 2);
                }

                return new FaceMatchResult
                {
                    Matched = matched,
                    Score = score,
                    Detail = matched ? "verified" : $"streak_{_matchStreak}/{RequiredMatchStreak}",
                    PreviewBgr = preview,
                    FrameAboveThreshold = true,
                    MatchStreak = _matchStreak,
                    MatchedEmployeeId = owner,
                };
            }
        }
        catch (Exception ex)
        {
            ResetMatchStreak();
            return new FaceMatchResult
            {
                Detail = "detect_error:" + ex.GetType().Name,
                Score = 0,
            };
        }
    }

    /// <summary>
    /// Soft-lock CPU budget: default 2 IntraOp threads (was ProcessorCount).
    /// Override with <c>ALPHA_FACE_ORT_THREADS</c> (1..ProcessorCount).
    /// </summary>
    internal static int ResolveOrtIntraOpThreads()
    {
        var cores = Math.Max(1, Environment.ProcessorCount);
        var fallback = Math.Min(2, cores);
        try
        {
            var env = Environment.GetEnvironmentVariable("ALPHA_FACE_ORT_THREADS");
            if (int.TryParse(env, out var n) && n > 0)
                return Math.Clamp(n, 1, cores);
        }
        catch { /* defaults */ }
        return fallback;
    }

    /// <summary>
    /// Org policy 50–70 cm approximated by face-height fraction of the frame
    /// (same band as server face_worker <c>check_face_distance</c>).
    /// </summary>
    private static string? CheckFaceDistance(ScrfdFace face, int imgH)
    {
        if (imgH <= 0) return "too_far";
        var minFrac = DistanceMinFrac;
        var maxFrac = DistanceMaxFrac;
        try
        {
            var envMin = Environment.GetEnvironmentVariable("ALPHA_FACE_DISTANCE_MIN_FRAC");
            var envMax = Environment.GetEnvironmentVariable("ALPHA_FACE_DISTANCE_MAX_FRAC");
            if (float.TryParse(envMin, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var lo))
                minFrac = Math.Clamp(lo, 0.05f, 0.9f);
            if (float.TryParse(envMax, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var hi))
                maxFrac = Math.Clamp(hi, minFrac + 0.05f, 0.95f);
        }
        catch { /* defaults */ }

        var frac = face.H / imgH;
        if (frac < minFrac) return "too_far";
        if (frac > maxFrac) return "too_close";
        return null;
    }

    private List<float[]> SelectTemplates(string? poseId)
    {
        if (!string.IsNullOrWhiteSpace(poseId))
        {
            return _templates
                .Where(t => string.Equals(t.PoseId, poseId, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Vector)
                .ToList();
        }

        var front = _templates
            .Where(t => t.PoseId is "front" or "front_return")
            .Select(t => t.Vector)
            .ToList();
        if (front.Count > 0) return front;
        return _templates.Select(t => t.Vector).ToList();
    }

    private sealed class ScrfdFace
    {
        public float X, Y, W, H;
        public Point2f Le, Re, Nt, Lm, Rm;
        public float Score;
    }

    private static bool IsDimFrame(Mat bgr)
    {
        if (bgr.Empty()) return false;
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        return Cv2.Mean(gray).Val0 < DimLumaMean;
    }

    /// <summary>CLAHE on L channel — geometry unchanged so landmarks map to the raw frame.</summary>
    private static Mat EnhanceClaheBgr(Mat bgr)
    {
        using var lab = new Mat();
        Cv2.CvtColor(bgr, lab, ColorConversionCodes.BGR2Lab);
        var channels = Cv2.Split(lab);
        try
        {
            using var clahe = Cv2.CreateCLAHE(clipLimit: 2.0, tileGridSize: new OpenCvSharp.Size(8, 8));
            clahe.Apply(channels[0], channels[0]);
            using var merged = new Mat();
            Cv2.Merge(channels, merged);
            var outBgr = new Mat();
            Cv2.CvtColor(merged, outBgr, ColorConversionCodes.Lab2BGR);
            return outBgr;
        }
        finally
        {
            foreach (var c in channels) c.Dispose();
        }
    }

    private List<ScrfdFace> DetectFaces(Mat bgr, bool? dimOverride = null)
    {
        if (_det == null || bgr.Empty() || bgr.Width < 16 || bgr.Height < 16)
            return new List<ScrfdFace>();

        var dim = dimOverride ?? IsDimFrame(bgr);
        var detThresh = dim ? DetThreshDim : DetThresh;
        Mat work = bgr;
        Mat? enhanced = null;
        try
        {
            if (dim)
            {
                enhanced = EnhanceClaheBgr(bgr);
                work = enhanced;
            }

            return DetectFacesCore(work, detThresh);
        }
        finally
        {
            enhanced?.Dispose();
        }
    }

    private List<ScrfdFace> DetectFacesCore(Mat bgr, float detThresh)
    {
        var list = new List<ScrfdFace>();
        if (_det == null || bgr.Empty() || bgr.Width < 16 || bgr.Height < 16)
            return list;

        var imgH = bgr.Height;
        var imgW = bgr.Width;
        var imRatio = (float)imgH / imgW;
        const float modelRatio = 1f;
        int newWidth, newHeight;
        if (imRatio > modelRatio)
        {
            newHeight = DetInput;
            newWidth = Math.Max(1, (int)(newHeight / imRatio));
        }
        else
        {
            newWidth = DetInput;
            newHeight = Math.Max(1, (int)(newWidth * imRatio));
        }
        var detScale = (float)newHeight / imgH;

        using var resized = new Mat();
        Cv2.Resize(bgr, resized, new OpenCvSharp.Size(newWidth, newHeight));
        using var detImg = new Mat(DetInput, DetInput, MatType.CV_8UC3, Scalar.All(0));
        resized.CopyTo(detImg[new Rect(0, 0, newWidth, newHeight)]);

        var tensor = new DenseTensor<float>(new[] { 1, 3, DetInput, DetInput });
        for (var y = 0; y < DetInput; y++)
        for (var x = 0; x < DetInput; x++)
        {
            var p = detImg.At<Vec3b>(y, x);
            // InsightFace SCRFD: RGB, (x - 127.5) / 128
            tensor[0, 0, y, x] = (p.Item2 - 127.5f) / 128f;
            tensor[0, 1, y, x] = (p.Item1 - 127.5f) / 128f;
            tensor[0, 2, y, x] = (p.Item0 - 127.5f) / 128f;
        }

        var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(_detInput, tensor) };
        using var results = _det.Run(inputs);
        var outs = results.Select(r => r.AsEnumerable<float>().ToArray()).ToArray();

        var scoresList = new List<float>();
        var boxesList = new List<float[]>();
        var kpsList = new List<float[]>();

        for (var idx = 0; idx < FeatStrides.Length; idx++)
        {
            var stride = FeatStrides[idx];
            var scores = outs[idx];
            var bboxPreds = outs[idx + 3];
            float[]? kpsPreds = _useKps ? outs[idx + 6] : null;

            var height = DetInput / stride;
            var width = DetInput / stride;
            var anchors = GetAnchorCenters(height, width, stride);

            var num = scores.Length;
            for (var i = 0; i < num; i++)
            {
                if (scores[i] < detThresh) continue;
                var bi = i * 4;
                var x1 = anchors[i, 0] - bboxPreds[bi] * stride;
                var y1 = anchors[i, 1] - bboxPreds[bi + 1] * stride;
                var x2 = anchors[i, 0] + bboxPreds[bi + 2] * stride;
                var y2 = anchors[i, 1] + bboxPreds[bi + 3] * stride;
                scoresList.Add(scores[i]);
                boxesList.Add(new[] { x1, y1, x2, y2 });
                if (kpsPreds != null)
                {
                    var ki = i * 10;
                    var kps = new float[10];
                    for (var k = 0; k < 5; k++)
                    {
                        kps[k * 2] = anchors[i, 0] + kpsPreds[ki + k * 2] * stride;
                        kps[k * 2 + 1] = anchors[i, 1] + kpsPreds[ki + k * 2 + 1] * stride;
                    }
                    kpsList.Add(kps);
                }
            }
        }

        if (scoresList.Count == 0)
            return list;

        var order = Enumerable.Range(0, scoresList.Count).OrderByDescending(i => scoresList[i]).ToArray();
        var dets = new List<float[]>();
        var kpsOrdered = new List<float[]>();
        foreach (var i in order)
        {
            var b = boxesList[i];
            dets.Add(new[] { b[0], b[1], b[2], b[3], scoresList[i] });
            if (kpsList.Count > i)
                kpsOrdered.Add(kpsList[i]);
        }

        var keep = Nms(dets, NmsThresh);
        foreach (var i in keep)
        {
            var d = dets[i];
            var x1 = d[0] / detScale;
            var y1 = d[1] / detScale;
            var x2 = d[2] / detScale;
            var y2 = d[3] / detScale;
            var w = Math.Max(0f, x2 - x1);
            var h = Math.Max(0f, y2 - y1);
            if (Math.Max(w, h) < MinFacePx) continue;

            Point2f le, re, nt, lm, rm;
            if (i < kpsOrdered.Count)
            {
                var k = kpsOrdered[i];
                le = new Point2f(k[0] / detScale, k[1] / detScale);
                re = new Point2f(k[2] / detScale, k[3] / detScale);
                nt = new Point2f(k[4] / detScale, k[5] / detScale);
                lm = new Point2f(k[6] / detScale, k[7] / detScale);
                rm = new Point2f(k[8] / detScale, k[9] / detScale);
            }
            else
            {
                var cx = x1 + w * 0.5f;
                var cy = y1 + h * 0.5f;
                le = new Point2f(cx - w * 0.2f, cy - h * 0.15f);
                re = new Point2f(cx + w * 0.2f, cy - h * 0.15f);
                nt = new Point2f(cx, cy);
                lm = new Point2f(cx - w * 0.15f, cy + h * 0.2f);
                rm = new Point2f(cx + w * 0.15f, cy + h * 0.2f);
            }

            list.Add(new ScrfdFace
            {
                X = x1, Y = y1, W = w, H = h,
                Le = le, Re = re, Nt = nt, Lm = lm, Rm = rm,
                Score = d[4],
            });
        }

        return list;
    }

    private float[,] GetAnchorCenters(int height, int width, int stride)
    {
        var key = (height, width, stride);
        if (_centerCache.TryGetValue(key, out var cached))
            return cached;

        var n = height * width * NumAnchors;
        var centers = new float[n, 2];
        var idx = 0;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        for (var a = 0; a < NumAnchors; a++)
        {
            centers[idx, 0] = x * stride;
            centers[idx, 1] = y * stride;
            idx++;
        }
        _centerCache[key] = centers;
        return centers;
    }

    private static List<int> Nms(List<float[]> dets, float thresh)
    {
        var keep = new List<int>();
        var order = Enumerable.Range(0, dets.Count).OrderByDescending(i => dets[i][4]).ToList();
        var areas = dets.Select(d => (d[2] - d[0] + 1) * (d[3] - d[1] + 1)).ToArray();
        while (order.Count > 0)
        {
            var i = order[0];
            keep.Add(i);
            var next = new List<int>();
            for (var j = 1; j < order.Count; j++)
            {
                var k = order[j];
                var xx1 = Math.Max(dets[i][0], dets[k][0]);
                var yy1 = Math.Max(dets[i][1], dets[k][1]);
                var xx2 = Math.Min(dets[i][2], dets[k][2]);
                var yy2 = Math.Min(dets[i][3], dets[k][3]);
                var w = Math.Max(0f, xx2 - xx1 + 1);
                var h = Math.Max(0f, yy2 - yy1 + 1);
                var inter = w * h;
                var ovr = inter / (areas[i] + areas[k] - inter);
                if (ovr <= thresh)
                    next.Add(k);
            }
            order = next;
        }
        return keep;
    }

    private static Mat? AlignFace112(Mat bgr, ScrfdFace face)
    {
        var src = new[] { face.Le, face.Re, face.Nt, face.Lm, face.Rm };
        using var inliers = new Mat();
        using var m = Cv2.EstimateAffinePartial2D(
            InputArray.Create(src),
            InputArray.Create(ArcFace5),
            inliers,
            RobustEstimationAlgorithms.LMEDS);
        if (m == null || m.Empty())
            return null;
        var outMat = new Mat();
        Cv2.WarpAffine(bgr, outMat, m, new OpenCvSharp.Size(112, 112), InterpolationFlags.Linear,
            BorderTypes.Constant, Scalar.All(0));
        return outMat;
    }

    private float[]? Embed(Mat faceBgr112)
    {
        if (_rec == null) return null;
        using var rgb = new Mat();
        Cv2.CvtColor(faceBgr112, rgb, ColorConversionCodes.BGR2RGB);
        var tensor = new DenseTensor<float>(new[] { 1, 3, 112, 112 });
        for (var y = 0; y < 112; y++)
        for (var x = 0; x < 112; x++)
        {
            var p = rgb.At<Vec3b>(y, x);
            // InsightFace ArcFace: (x - 127.5) / 127.5
            tensor[0, 0, y, x] = (p.Item0 - 127.5f) / 127.5f;
            tensor[0, 1, y, x] = (p.Item1 - 127.5f) / 127.5f;
            tensor[0, 2, y, x] = (p.Item2 - 127.5f) / 127.5f;
        }

        var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(_recInput, tensor) };
        using var results = _rec.Run(inputs);
        var output = results.First().AsEnumerable<float>().ToArray();
        return L2Normalize(output);
    }

    private static float[] L2Normalize(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += x * x;
        var n = Math.Sqrt(sum);
        if (n < 1e-12) return (float[])v.Clone();
        var o = new float[v.Length];
        for (var i = 0; i < v.Length; i++) o[i] = (float)(v[i] / n);
        return o;
    }

    private static double Dot(float[] a, float[] b)
    {
        var n = Math.Min(a.Length, b.Length);
        double s = 0;
        for (var i = 0; i < n; i++) s += a[i] * b[i];
        return s;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_frameGate)
        {
            _latestBgr?.Dispose();
            _latestBgr = null;
        }
        _shmReader?.Dispose();
        _shmReader = null;
        var hadCamera = _cam != null;
        _cam?.Dispose();
        _cam = null;
        if (hadCamera) FaceCameraHandoff.Clear(); // give the camera back to the tracker
        _det?.Dispose();
        _rec?.Dispose();
    }
}
