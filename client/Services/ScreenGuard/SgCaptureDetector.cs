using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;
using OpenCvSharp.Dnn;

namespace client.Services.ScreenGuard;

/// <summary>Stage 1–3 result for one phone box.</summary>
public readonly record struct MobileOutcome(string Status, string Tag, double P);

/// <summary>Everything the capture branch found in one frame.</summary>
public sealed class CaptureResult
{
    public List<PosePerson> Persons { get; init; } = new();
    public List<ScoredBox> Mobiles { get; init; } = new();
    public List<MobileOutcome> Outcomes { get; init; } = new();
    /// <summary>Wristwatches / smartwatches (Stage 1 class 2 + forearm rescue + wrist zoom).</summary>
    public List<ScoredBox> Watches { get; init; } = new();
    /// <summary>Earbuds / handsfree (Stage 1 class 3).</summary>
    public List<ScoredBox> Earbuds { get; init; } = new();
    /// <summary>Mobile index → (p_capture, raw 14-D vector) for the debug overlay.</summary>
    public Dictionary<int, (double P, float[] Kin)> KinDebug { get; init; } = new();
    public double FrameMaxProb { get; init; }
    public int ImgSz { get; init; }
    /// <summary>Phones / watches / earbuds removed this frame because they were outside the detection area.</summary>
    public int OutOfAreaDropped { get; init; }
    /// <summary>Phone boxes the mouse model said are a computer mouse (outcome SAFE: MOUSE).</summary>
    public int MouseVetoed { get; init; }
    /// <summary>"phone" boxes moved to watches by the forearm-segment rescue.</summary>
    public int WatchRescued { get; init; }
    /// <summary>Watches found only by the wrist zoom.</summary>
    public int WatchZoomed { get; init; }

    public double MaxWatchConf => Watches.Count == 0 ? 0.0 : Watches.Max(b => (double)b.Conf);
    public double MaxEarbudsConf => Earbuds.Count == 0 ? 0.0 : Earbuds.Max(b => (double)b.Conf);
}

/// <summary>
/// Port of ScreenGuard v3.1 MultiGadgetDetector (pure ONNX Runtime): one 4-class Stage 1 YOLO26x
/// (face, phone, wristwatch, earbuds) with per-class thresholds, YOLO pose (17 keypoints, 480),
/// forearm-segment smartwatch rescue + P01 wrist zoom, an on-demand COCO mouse veto for phones,
/// Stage 2 safe-position rules and the Stage 3 DualBranchFusionNet (224×224 crop + 14 body
/// measurements → p_capture).
/// </summary>
public sealed class SgCaptureDetector : IDisposable
{
    public const int ClsFace = 0, ClsPhone = 1, ClsWatch = 2, ClsEarbuds = 3;
    private const int CocoMouse = 64, CocoPhone = 67;

    private readonly InferenceSession _stage1;
    private readonly InferenceSession _pose;
    private readonly InferenceSession? _mouse;
    private readonly InferenceSession _fusion;
    private readonly float[] _kinMean;
    private readonly float[] _kinStdSafe;
    private readonly double _stage1MinConf;
    private readonly double[] _classConf;
    private readonly double _maxDistanceCm;
    private readonly double _minDistanceCm;
    private readonly double _poseKptConf;
    private readonly double _mouseVetoConf;
    private readonly double _wristZoomConf;
    private readonly double _cropExpand;
    private readonly int _cropSize;

    /// <summary>True when the phone models run on the graphics card (DirectML).</summary>
    public bool OnGpu { get; }

    public SgCaptureDetector(SgModelSet models, ScreenGuardOptions opt, SessionOptions ortOptions, bool onGpu = false)
    {
        OnGpu = onGpu;
        _stage1 = new InferenceSession(models.Stage1, ortOptions);
        _pose = new InferenceSession(models.Pose, ortOptions);
        // Mouse veto model (COCO, 480): loaded only when the veto is on; runs only when Stage 1 saw a phone.
        _mouse = opt.MouseVeto && models.Mouse is { } m && File.Exists(m) ? new InferenceSession(m, ortOptions) : null;
        _fusion = new InferenceSession(models.Stage3, ortOptions);

        using var doc = JsonDocument.Parse(File.ReadAllText(models.Stage3Config));
        var root = doc.RootElement;
        _kinMean = root.GetProperty("kin_mean").EnumerateArray().Select(e => e.GetSingle()).ToArray();
        _kinStdSafe = root.GetProperty("kin_std").EnumerateArray()
            .Select(e => e.GetSingle() < 1e-6f ? 1f : e.GetSingle()).ToArray();
        var ckptTau = root.TryGetProperty("optimal_threshold", out var t) ? t.GetDouble() : 0.5;
        // v3.1 detector.py takes crop size / expand ratio from config.yaml (224 / 0.35), not the json.
        _cropSize = opt.CropSize;
        _cropExpand = opt.CropExpandRatio;

        _stage1MinConf = opt.Stage1MinConf;
        _classConf = new[] { opt.FaceConf, opt.PhoneConf, opt.WatchConf, opt.EarbudsConf };
        _maxDistanceCm = opt.MaxDistanceCm;
        _minDistanceCm = opt.MinDistanceCm;
        _poseKptConf = opt.PoseKptConf;
        _mouseVetoConf = opt.MouseVetoConf;
        _wristZoomConf = opt.WristZoomConf;
        MouseVeto = opt.MouseVeto;
        WristZoom = opt.WristZoom;
        MergedPhone = opt.MergedPhone;
        AlertThresh = Math.Max(opt.Threshold, ckptTau);
    }

    public double AlertThresh { get; set; }
    public bool MouseVeto { get; set; }
    public bool WristZoom { get; set; }
    /// <summary>v3.1 handover: every non-mouse phone = PHONE (p = Stage 1 confidence); no Stage 2 / Stage 3.</summary>
    public bool MergedPhone { get; set; }
    public bool HasMouseModel => _mouse is not null;
    public int Stage1ImgSz => InputSize(_stage1, 640).H;
    public double WatchConf => _classConf[ClsWatch];

    /// <summary>v3.1 phone floor (config.yaml class_conf.phone): phone boxes from here up reach the rescue.</summary>
    public const double RescuePhoneFloor = 0.28;

    private static (int H, int W) InputSize(InferenceSession s, int fallback)
    {
        var dims = s.InputMetadata.Values.First().Dimensions;
        var h = dims.Length > 2 && dims[2] > 0 ? dims[2] : fallback;
        var w = dims.Length > 3 && dims[3] > 0 ? dims[3] : fallback;
        return (h, w);
    }

    private static (DenseTensor<float> Tensor, double R, double Dw, double Dh) Letterbox(Mat img, int nh, int nw)
    {
        int h = img.Rows, w = img.Cols;
        var r = Math.Min(nh / (double)h, nw / (double)w);
        var rw = (int)Math.Round(w * r, MidpointRounding.ToEven);
        var rh = (int)Math.Round(h * r, MidpointRounding.ToEven);
        var dw = (nw - rw) * 0.5;
        var dh = (nh - rh) * 0.5;
        using var resized = new Mat();
        Cv2.Resize(img, resized, new Size(rw, rh), 0, 0, InterpolationFlags.Linear);
        var top = (int)Math.Round(dh - 0.1, MidpointRounding.ToEven);
        var bottom = (int)Math.Round(dh + 0.1, MidpointRounding.ToEven);
        var left = (int)Math.Round(dw - 0.1, MidpointRounding.ToEven);
        var right = (int)Math.Round(dw + 0.1, MidpointRounding.ToEven);
        using var padded = new Mat();
        Cv2.CopyMakeBorder(resized, padded, top, bottom, left, right, BorderTypes.Constant, new Scalar(114, 114, 114));

        // Same as the Python letterbox: RGB, /255, CHW (blobFromImage is a fast native copy).
        var tensor = SgGeometry.Blob(padded, 1.0 / 255.0, out _);
        return (tensor, r, dw, dh);
    }

    /// <summary>Raw head output (values + dims without the batch axis).</summary>
    private static (float[] V, int D1, int D2) RunRaw(InferenceSession s, DenseTensor<float> input)
    {
        var name = s.InputMetadata.Keys.First();
        using var res = s.Run(new[] { NamedOnnxValue.CreateFromTensor(name, input) });
        var t = res.First().AsTensor<float>();
        var dims = t.Dimensions.ToArray();
        return (t.ToArray(), dims[1], dims[2]);
    }

    /// <summary>[D1, D2] → channel-major [C, N] (Python: preds = raw.T if raw.shape[0] &lt; raw.shape[1]).</summary>
    private static (float[] V, int C, int N) ChannelMajor(float[] arr, int d1, int d2)
    {
        if (d1 <= d2) return (arr, d1, d2);
        // [N, C] layout — transpose to channel-major.
        var tr = new float[arr.Length];
        for (var i = 0; i < d1; i++)
        for (var j = 0; j < d2; j++)
            tr[j * d1 + i] = arr[i * d2 + j];
        return (tr, d2, d1);
    }

    private static ScoredBox ScaleBox(float cx, float cy, float bw, float bh, double r, double dw, double dh, int w, int h, float conf) => new(
        (float)Math.Clamp((cx - 0.5 * bw - dw) / r, 0, w),
        (float)Math.Clamp((cy - 0.5 * bh - dh) / r, 0, h),
        (float)Math.Clamp((cx + 0.5 * bw - dw) / r, 0, w),
        (float)Math.Clamp((cy + 0.5 * bh - dh) / r, 0, h),
        conf);

    private static int[] Nms(IReadOnlyList<ScoredBox> boxes, double conf, double iou = 0.45)
    {
        if (boxes.Count == 0) return Array.Empty<int>();
        var rects = boxes.Select(b => new Rect2d(b.X1, b.Y1, b.X2 - b.X1, b.Y2 - b.Y1)).ToList();
        CvDnn.NMSBoxes(rects, boxes.Select(b => b.Conf).ToList(), (float)conf, (float)iou, out var idx);
        return idx ?? Array.Empty<int>();
    }

    /// <summary>
    /// Port of _run_onnx_yolo_detect: letterbox → [4+nc, N] (or end-to-end [N, 6]) → argmax class →
    /// conf + class filter → per-class NMS (classes in ascending order, like Python's sorted(set(...))).
    /// </summary>
    private List<(ScoredBox Box, int Cls)> DetectYolo(InferenceSession s, Mat frame, double confThresh, int[] classes)
    {
        var (ih, iw) = InputSize(s, 640);
        int h = frame.Rows, w = frame.Cols;
        var (tensor, r, dw, dh) = Letterbox(frame, ih, iw);
        var (raw, d1, d2) = RunRaw(s, tensor);

        if (d2 == 6 && d1 <= 1000)
        {
            // End-to-end export: rows of (x1, y1, x2, y2, score, class) in letterbox pixels, already NMS'd.
            var e2e = new List<(ScoredBox, int)>();
            for (var i = 0; i < d1; i++)
            {
                var o = i * 6;
                float sc = raw[o + 4];
                var cid = (int)raw[o + 5];
                if (sc < confThresh || Array.IndexOf(classes, cid) < 0) continue;
                var bx1 = (float)Math.Clamp((raw[o] - dw) / r, 0, w);
                var by1 = (float)Math.Clamp((raw[o + 1] - dh) / r, 0, h);
                var bx2 = (float)Math.Clamp((raw[o + 2] - dw) / r, 0, w);
                var by2 = (float)Math.Clamp((raw[o + 3] - dh) / r, 0, h);
                if (bx2 > bx1 + 2 && by2 > by1 + 2) e2e.Add((new ScoredBox(bx1, by1, bx2, by2, sc), cid));
            }
            return e2e;
        }

        var (v, c, n) = ChannelMajor(raw, d1, d2);
        var nc = c - 4;
        var byClass = new SortedDictionary<int, List<ScoredBox>>();
        for (var j = 0; j < n; j++)
        {
            var best = 0;
            var bestS = float.MinValue;
            for (var k = 0; k < nc; k++)
            {
                var sc = v[(4 + k) * n + j];
                if (sc > bestS) { bestS = sc; best = k; }
            }
            if (bestS < confThresh || Array.IndexOf(classes, best) < 0) continue;
            var box = ScaleBox(v[j], v[n + j], v[2 * n + j], v[3 * n + j], r, dw, dh, w, h, bestS);
            if (!byClass.TryGetValue(best, out var list)) byClass[best] = list = new List<ScoredBox>();
            list.Add(box);
        }

        var outList = new List<(ScoredBox, int)>();
        foreach (var (cls, list) in byClass)
            foreach (var ki in Nms(list, confThresh))
                outList.Add((list[ki], cls));
        return outList;
    }

    /// <summary>Port of _run_onnx_pose (input size from the model: 480 for pose_model.onnx).</summary>
    private List<PosePerson> DetectPose(Mat frame)
    {
        var (ih, iw) = InputSize(_pose, 480);
        int h = frame.Rows, w = frame.Cols;
        var (tensor, r, dw, dh) = Letterbox(frame, ih, iw);
        var (raw, d1, d2) = RunRaw(_pose, tensor);
        var (v, _, n) = ChannelMajor(raw, d1, d2);

        var keptIdx = new List<int>();
        var boxes = new List<ScoredBox>();
        for (var j = 0; j < n; j++)
        {
            var sc = v[4 * n + j];
            if (sc < 0.25f) continue;
            keptIdx.Add(j);
            boxes.Add(ScaleBox(v[j], v[n + j], v[2 * n + j], v[3 * n + j], r, dw, dh, w, h, sc));
        }

        var persons = new List<PosePerson>();
        if (boxes.Count == 0) return persons;

        foreach (var bi in Nms(boxes, 0.25))
        {
            var j = keptIdx[bi];
            var person = new PosePerson { Bbox = SgGeometry.ToXywhn(boxes[bi], w, h) };
            for (var k = 0; k < 17; k++)
            {
                var px = Math.Clamp((v[(5 + 3 * k) * n + j] - dw) / r, 0, w);
                var py = Math.Clamp((v[(6 + 3 * k) * n + j] - dh) / r, 0, h);
                double kc = v[(7 + 3 * k) * n + j];
                if (kc >= _poseKptConf && !(px <= 1.0 && py <= 1.0))
                    person.Kps[SgGeometry.CocoKpNames[k]] = (px / w, py / h, kc);
            }
            persons.Add(person);
        }
        return persons;
    }

    /// <summary>
    /// Port of _run_pose_wrist_zoom_watches: a 224×224 patch around each visible wrist of the
    /// primary person (pulled 15 % toward the elbow), Stage 1 on the patch (phone + watch ≥ 0.25);
    /// a small centred, near-square "phone" in the patch also counts as a watch.
    /// </summary>
    private List<ScoredBox> WristZoomWatches(Mat frame, PosePerson? primary, List<ScoredBox> existing, int imgW, int imgH, int cropSize = 224)
    {
        if (primary is null) return existing;
        var half = cropSize / 2;
        var outList = new List<ScoredBox>(existing);
        foreach (var (wNm, eNm) in new[] { ("left_wrist", "left_elbow"), ("right_wrist", "right_elbow") })
        {
            if (SgGeometry.KpPx(primary, wNm, imgW, imgH) is not { } wPt) continue;
            double cx = wPt.X, cy = wPt.Y;
            if (SgGeometry.KpPx(primary, eNm, imgW, imgH) is { } ePt)
            {
                cx += 0.15 * (ePt.X - cx);
                cy += 0.15 * (ePt.Y - cy);
            }
            var x1 = Math.Max(0, (int)Math.Round(cx, MidpointRounding.ToEven) - half);
            var y1 = Math.Max(0, (int)Math.Round(cy, MidpointRounding.ToEven) - half);
            var x2 = Math.Min(imgW, x1 + cropSize);
            var y2 = Math.Min(imgH, y1 + cropSize);
            x1 = Math.Max(0, x2 - cropSize);
            y1 = Math.Max(0, y2 - cropSize);
            int pw = x2 - x1, ph = y2 - y1;
            if (ph < 64 || pw < 64) continue;
            using var patch = new Mat(frame, new Rect(x1, y1, pw, ph));
            foreach (var (box, cls) in DetectYolo(_stage1, patch, _wristZoomConf, new[] { ClsPhone, ClsWatch }))
            {
                double bw = box.X2 - box.X1, bh = box.Y2 - box.Y1;
                if (bw > 0.65 * pw || bh > 0.65 * ph) continue;
                var isWatch = cls == ClsWatch;
                if (!isWatch && cls == ClsPhone && box.Conf >= 0.30)
                {
                    double bcx = 0.5 * (box.X1 + box.X2), bcy = 0.5 * (box.Y1 + box.Y2);
                    var arZ = bh / Math.Max(1.0, bw);
                    var centred = bcx >= 0.22 * pw && bcx <= 0.78 * pw && bcy >= 0.22 * ph && bcy <= 0.78 * ph;
                    if (centred && arZ >= 0.55 && arZ <= 1.65 && Math.Max(bw, bh) <= 0.50 * Math.Min(pw, ph))
                        isWatch = true;
                }
                if (!isWatch) continue;
                var full = new ScoredBox(box.X1 + x1, box.Y1 + y1, box.X2 + x1, box.Y2 + y1, box.Conf);
                if (outList.All(wb => SgGeometry.Iou(full, wb) < 0.30))
                    outList.Add(full);
            }
        }
        return outList;
    }

    /// <summary>
    /// Port of _veto_mouse_boxes: COCO model (classes mouse 64 + cell phone 67, ≥ 0.20) on the full
    /// frame; a phone box overlapping a mouse (IoU ≥ 0.25) with mouse conf ≥ veto conf and higher than
    /// any overlapping COCO phone is a computer mouse.
    /// </summary>
    private bool[] VetoMouseBoxes(Mat frame, IReadOnlyList<ScoredBox> mobiles)
    {
        var flags = new bool[mobiles.Count];
        if (mobiles.Count == 0 || !MouseVeto || _mouse is null) return flags;
        var mice = new List<ScoredBox>();
        var cphones = new List<ScoredBox>();
        foreach (var (b, cls) in DetectYolo(_mouse, frame, 0.20, new[] { CocoMouse, CocoPhone }))
            (cls == CocoMouse ? mice : cphones).Add(b);
        for (var i = 0; i < mobiles.Count; i++)
        {
            var mb = mobiles[i];
            var bestMouse = mice.Where(x => SgGeometry.Iou(mb, x) >= 0.25).Select(x => (double)x.Conf).DefaultIfEmpty(0.0).Max();
            var bestPhone = cphones.Where(x => SgGeometry.Iou(mb, x) >= 0.25).Select(x => (double)x.Conf).DefaultIfEmpty(0.0).Max();
            flags[i] = bestMouse >= _mouseVetoConf && bestMouse > bestPhone;
        }
        return flags;
    }

    /// <summary>
    /// Distance of the person a box belongs to, on the face lock's scale. The holder is the face nearest
    /// the box within <paramref name="maxFaceHeights"/> face-heights; with no such face: null.
    /// </summary>
    private static double? HolderFaceCm(ScoredBox item, IReadOnlyList<ScoredBox> faces, double maxFaceHeights, Func<ScoredBox, double> faceCm)
    {
        double icx = (item.X1 + item.X2) / 2, icy = (item.Y1 + item.Y2) / 2;
        double bestNd = double.MaxValue;
        ScoredBox? best = null;
        foreach (var f in faces)
        {
            double fh = f.Y2 - f.Y1;
            if (fh <= 1) continue;
            double fcx = (f.X1 + f.X2) / 2, fcy = (f.Y1 + f.Y2) / 2;
            var nd = Math.Sqrt((icx - fcx) * (icx - fcx) + (icy - fcy) * (icy - fcy)) / fh;
            if (nd <= maxFaceHeights && nd < bestNd)
            {
                bestNd = nd;
                best = f;
            }
        }
        return best is { } holder ? faceCm(holder) : null;
    }

    private bool InArea(double cm) => SgDistance.InBand(cm, _minDistanceCm, _maxDistanceCm);

    /// <summary>True when a visible head keypoint (nose / eyes / ears) of <paramref name="p"/> lies in the face box (+25 %).</summary>
    private static bool HeadInside(PosePerson p, ScoredBox f, int w, int h)
    {
        double padX = (f.X2 - f.X1) * 0.25, padY = (f.Y2 - f.Y1) * 0.25;
        foreach (var k in new[] { "nose", "left_eye", "right_eye", "left_ear", "right_ear" })
        {
            if (!p.Kps.TryGetValue(k, out var v)) continue;
            double x = v.X * w, y = v.Y * h;
            if (x >= f.X1 - padX && x <= f.X2 + padX && y >= f.Y1 - padY && y <= f.Y2 + padY) return true;
        }
        return false;
    }

    /// <summary>
    /// One frame through the v3.1 pipeline (detect_and_classify).
    /// </summary>
    /// <param name="primaryFace">Box of the tracked primary face (P01), picks whose wrists the zoom looks at.</param>
    /// <param name="watchEnabled">Watch alerts on: forearm rescue + wrist zoom run (Python watch_alerts_enabled).</param>
    /// <param name="needPoseOverlay">Pose is drawn on the overlay, so it always runs (Python need_pose_overlay).</param>
    public CaptureResult DetectAndClassify(Mat frame, IReadOnlyList<SgFace> yunetFaces, ScoredBox? primaryFace = null,
        bool watchEnabled = true, bool needPoseOverlay = true)
    {
        int h = frame.Rows, w = frame.Cols;
        var faces = new List<ScoredBox>();
        var mobiles = new List<ScoredBox>();
        var watches = new List<ScoredBox>();
        var earbuds = new List<ScoredBox>();

        // Pose is known to be needed before Stage 1 when it is drawn or the wrist zoom may use it: then it
        // runs next to Stage 1 (separate sessions, read-only frame) on the CPU; on the graphics card the
        // models run one after another (the card works on one at a time anyway).
        var poseUpFront = needPoseOverlay || (watchEnabled && WristZoom);
        Task<List<PosePerson>>? poseTask = null;
        if (poseUpFront)
            poseTask = OnGpu ? Task.FromResult(DetectPose(frame)) : Task.Run(() => DetectPose(frame));

        // 1. Unified 4-class Stage 1 (base floor, then each class's own threshold).
        foreach (var (box, cls) in DetectYolo(_stage1, frame, _stage1MinConf, new[] { ClsFace, ClsPhone, ClsWatch, ClsEarbuds }))
        {
            // Phones use the v3.1 floor (0.28) here even when ALPHA_SCREENGUARD_PHONE_CONF is stricter: a
            // smartwatch Stage 1 scores as a weak "phone" must still reach the forearm rescue. The stricter
            // phone threshold is applied after the rescue, to what is still a phone.
            var minConf = cls == ClsPhone ? Math.Min(_classConf[ClsPhone], RescuePhoneFloor)
                : cls >= 0 && cls < _classConf.Length ? _classConf[cls] : 0.28;
            if (box.Conf < minConf) continue;
            switch (cls)
            {
                case ClsFace: faces.Add(box); break;
                case ClsPhone: mobiles.Add(box); break;
                case ClsWatch: watches.Add(box); break;
                case ClsEarbuds: earbuds.Add(box); break;
            }
        }

        // 2. Pose keypoints.
        var persons = poseTask is not null ? poseTask.GetAwaiter().GetResult()
            : mobiles.Count > 0 ? DetectPose(frame) : new List<PosePerson>();

        // 3. Forearm-segment smartwatch rescue. It always runs (Python runs it only with watch alerts on):
        // it only re-labels boxes, and a smartwatch left in the phone list would lock the PC through
        // LOCK_ON_ANY_PHONE even when the admin switched watch detection off. The watch switch gates the
        // watch alert (engine) and the wrist zoom below.
        int rescued = 0, zoomed = 0;
        {
            var before = watches.Count;
            (mobiles, watches) = SgGeometry.RescueWristSmartwatches(mobiles, watches, persons, w, h);
            rescued = watches.Count - before;
        }
        if (_classConf[ClsPhone] > RescuePhoneFloor)
            mobiles = mobiles.Where(m => m.Conf >= _classConf[ClsPhone]).ToList();

        var allFaces = SgGeometry.MergeUnique(faces, yunetFaces.Select(f => f.Box), 0.25);

        // Detection area (our addition on top of v3.1): people / faces / items outside MIN..MAX cm are
        // removed entirely (not drawn, not classified, never alert). Items are judged by their holder's
        // face (all faces); with no face near a phone only the far end applies (phone-size estimate);
        // a watch / earbud with no face near it is kept (its owner cannot be measured).
        var dropped = 0;
        if (SgDistance.Enabled(_minDistanceCm, _maxDistanceCm))
        {
            var everyFace = allFaces;
            // One distance per person: measure with the YuNet box (what the tracker and the live label use);
            // Stage 1 face boxes are tighter and would read further away.
            double FaceCm(ScoredBox f)
            {
                var hgt = (double)(f.Y2 - f.Y1);
                var bestIou = 0.25;
                foreach (var y in yunetFaces)
                {
                    var iou = SgGeometry.Iou(f, y.Box);
                    if (iou >= bestIou) { bestIou = iou; hgt = y.Box.Y2 - y.Box.Y1; }
                }
                return SgDistance.FaceFracToCm(hgt / Math.Max(1.0, h));
            }

            var keptMobiles = new List<ScoredBox>();
            foreach (var m in mobiles)
            {
                bool keep;
                if (HolderFaceCm(m, everyFace, 4.0, FaceCm) is { } cm) keep = InArea(cm);
                else
                {
                    // No face near the phone: its long side (~16 cm phone vs ~20 cm face box, biased to
                    // "near" so a hidden face never drops a real capture); only the far end applies.
                    var longSide = Math.Max(m.X2 - m.X1, m.Y2 - m.Y1) / Math.Max(1.0, h);
                    var est = longSide <= 0 ? 0 : SgDistance.FaceFracToCm(longSide / 0.8);
                    keep = _maxDistanceCm <= 0 || est <= _maxDistanceCm;
                }
                if (keep) keptMobiles.Add(m);
                else dropped++;
            }
            mobiles = keptMobiles;

            List<ScoredBox> FilterByHolder(List<ScoredBox> items, double maxNd)
            {
                var kept = new List<ScoredBox>();
                foreach (var it in items)
                {
                    if (HolderFaceCm(it, everyFace, maxNd, FaceCm) is not { } cm || InArea(cm)) kept.Add(it);
                    else dropped++;
                }
                return kept;
            }
            // A wrist can be several face-heights below the face; earbuds sit at the face.
            watches = FilterByHolder(watches, 6.0);
            earbuds = FilterByHolder(earbuds, 2.0);

            allFaces = everyFace.Where(f => InArea(FaceCm(f))).ToList();
            // A pose skeleton stays only when its head belongs to a face inside the area.
            persons = persons.Where(p => allFaces.Any(f => HeadInside(p, f, w, h))).ToList();
        }

        // 3b. P01 pose wrist-zoom assist — decided after the distance filter, so a coworker's watch outside
        // the area (already dropped) never stops the zoom on the employee's own wrists.
        if (watchEnabled && WristZoom && watches.Count == 0)
        {
            var p01 = SgGeometry.FindPrimaryPerson(persons, primaryFace, w, h);
            watches = WristZoomWatches(frame, p01, watches, w, h);
            zoomed = watches.Count;
        }
        var faceXywhns = allFaces.Select(b => SgGeometry.ToXywhn(b, w, h)).ToList();

        // 4. Phone routing: on-demand COCO mouse veto → Stage 2 safe rules → Stage 3 fusion.
        var mouseFlags = VetoMouseBoxes(frame, mobiles);
        var outcomes = Enumerable.Repeat(new MobileOutcome("SAFE", "SAFE", 0.0), mobiles.Count).ToList();
        var kinDebug = new Dictionary<int, (double, float[])>();
        var s3Idx = new List<int>();
        var crops = new List<Mat>();
        var kinStd = new List<float[]>();
        var kinRaw = new List<float[]>();
        var vetoed = 0;

        for (var i = 0; i < mobiles.Count; i++)
        {
            if (mouseFlags[i])
            {
                outcomes[i] = new MobileOutcome("SAFE", "SAFE: MOUSE", 0.0);
                vetoed++;
                continue;
            }
            if (MergedPhone)
            {
                // v3.1 single merged class: passive / calling / desk / active are all PHONE.
                var cf = (double)mobiles[i].Conf;
                outcomes[i] = new MobileOutcome("PHONE", $"PHONE {cf:0.00}", cf);
                continue;
            }
            var cand = SgGeometry.ToXywhn(mobiles[i], w, h);
            var safe = SgGeometry.Stage2SafeReason(cand, faceXywhns, w, h);
            if (safe is not null)
            {
                outcomes[i] = new MobileOutcome("SAFE", safe, 0.0);
                continue;
            }
            crops.Add(SgGeometry.ExtractPaddedSquareCrop(frame, mobiles[i], _cropExpand, _cropSize));
            var raw = SgGeometry.Compute14dKinematics(cand, faceXywhns, persons, w, h);
            var std = new float[raw.Length];
            for (var k = 0; k < raw.Length; k++) std[k] = (raw[k] - _kinMean[k]) / _kinStdSafe[k];
            s3Idx.Add(i);
            kinStd.Add(std);
            kinRaw.Add(raw);
        }

        var frameMax = MergedPhone && outcomes.Count > 0 ? outcomes.Max(o => o.P) : 0.0;
        if (s3Idx.Count > 0)
        {
            var b = s3Idx.Count;
            var plane = 3 * _cropSize * _cropSize;
            var img = new float[b * plane];
            var kin = new float[b * 14];
            for (var i = 0; i < b; i++)
            {
                SgGeometry.CropToTensor(crops[i], img, i * plane);
                Array.Copy(kinStd[i], 0, kin, i * 14, 14);
                crops[i].Dispose();
            }

            var names = _fusion.InputMetadata.Keys.ToArray();
            var inputs = new[]
            {
                NamedOnnxValue.CreateFromTensor(names[0], new DenseTensor<float>(img, new[] { b, 3, _cropSize, _cropSize })),
                NamedOnnxValue.CreateFromTensor(names[1], new DenseTensor<float>(kin, new[] { b, 14 })),
            };
            using var res = _fusion.Run(inputs);
            var logits = res.First().AsEnumerable<float>().ToArray();
            for (var i = 0; i < b && i < logits.Length; i++)
            {
                var z = Math.Clamp(logits[i], -40.0, 40.0);
                var p = 1.0 / (1.0 + Math.Exp(-z));
                frameMax = Math.Max(frameMax, p);
                var status = p >= AlertThresh ? "ACTIVE" : "PASSIVE";
                outcomes[s3Idx[i]] = new MobileOutcome(status, $"{status} p={p:0.00}", p);
                kinDebug[s3Idx[i]] = (p, kinRaw[i]);
            }
        }

        return new CaptureResult
        {
            Persons = persons,
            Mobiles = mobiles,
            Outcomes = outcomes,
            Watches = watches,
            Earbuds = earbuds,
            KinDebug = kinDebug,
            FrameMaxProb = frameMax,
            ImgSz = Stage1ImgSz,
            OutOfAreaDropped = dropped,
            MouseVetoed = vetoed,
            WatchRescued = rescued,
            WatchZoomed = zoomed,
        };
    }

    public void Dispose()
    {
        _stage1.Dispose();
        _pose.Dispose();
        _mouse?.Dispose();
        _fusion.Dispose();
    }
}
