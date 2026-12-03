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
    /// <summary>Mobile index → (p_capture, raw 14-D vector) for the debug overlay.</summary>
    public Dictionary<int, (double P, float[] Kin)> KinDebug { get; init; } = new();
    public double FrameMaxProb { get; init; }
    public int ImgSz { get; init; }
    /// <summary>Phones removed this frame because they were outside the detection area.</summary>
    public int OutOfAreaDropped { get; init; }
}

/// <summary>
/// Port of CapturePipeline (ONNX Runtime backend): Stage 1 YOLO (face + phone), YOLO pose
/// (17 keypoints), optional COCO cell-phone fallback, Stage 2 safe-position rules and the
/// Stage 3 DualBranchFusionNet (224×224 crop + 14 body measurements → p_capture).
/// </summary>
public sealed class SgCaptureDetector : IDisposable
{
    private readonly InferenceSession _stage1;
    private readonly InferenceSession _pose;
    private readonly InferenceSession? _coco;
    private readonly InferenceSession _fusion;
    private readonly float[] _kinMean;
    private readonly float[] _kinStdSafe;
    private readonly double _stage1Conf;
    private readonly double _cocoConf;
    private readonly double _maxDistanceCm;
    private readonly double _minDistanceCm;
    private readonly double _poseKptConf;
    private readonly double _cropExpand;
    private readonly int _cropSize;

    /// <summary>True when the phone models run on the graphics card (DirectML).</summary>
    public bool OnGpu { get; }

    public SgCaptureDetector(SgModelSet models, ScreenGuardOptions opt, SessionOptions ortOptions, bool onGpu = false)
    {
        OnGpu = onGpu;
        _stage1 = new InferenceSession(models.Stage1, ortOptions);
        _pose = new InferenceSession(models.Pose, ortOptions);
        // COCO yolo11x only when the fallback is on (it is the largest model: ~230 MB RAM + ~1.7 s/frame on CPU).
        _coco = opt.UseCocoFallback && models.Coco is { } c && File.Exists(c) ? new InferenceSession(c, ortOptions) : null;
        _fusion = new InferenceSession(models.Stage3, ortOptions);

        using var doc = JsonDocument.Parse(File.ReadAllText(models.Stage3Config));
        var root = doc.RootElement;
        _kinMean = root.GetProperty("kin_mean").EnumerateArray().Select(e => e.GetSingle()).ToArray();
        _kinStdSafe = root.GetProperty("kin_std").EnumerateArray()
            .Select(e => e.GetSingle() < 1e-6f ? 1f : e.GetSingle()).ToArray();
        var ckptTau = root.TryGetProperty("optimal_threshold", out var t) ? t.GetDouble() : 0.5;
        _cropSize = root.TryGetProperty("crop_size", out var cs) ? cs.GetInt32() : 224;
        _cropExpand = root.TryGetProperty("expand_ratio", out var er) ? er.GetDouble() : 0.35;

        _stage1Conf = opt.Stage1Conf;
        _maxDistanceCm = opt.MaxDistanceCm;
        _minDistanceCm = opt.MinDistanceCm;
        _cocoConf = opt.CocoPhoneConf;
        _poseKptConf = opt.PoseKptConf;
        UseFallback = opt.UseCocoFallback;
        AlertThresh = Math.Max(opt.Threshold, ckptTau);
    }

    public bool UseFallback { get; set; }
    public double AlertThresh { get; set; }
    public bool HasCoco => _coco is not null;
    public int Stage1ImgSz => InputSize(_stage1, 640).H;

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

    /// <summary>YOLO head output [1, C, N] → (values, C, N).</summary>
    private static (float[] V, int C, int N) RunHead(InferenceSession s, DenseTensor<float> input)
    {
        var name = s.InputMetadata.Keys.First();
        using var res = s.Run(new[] { NamedOnnxValue.CreateFromTensor(name, input) });
        var t = res.First().AsTensor<float>();
        var dims = t.Dimensions.ToArray();
        var arr = t.ToArray();
        int c = dims[1], n = dims[2];
        if (c > n)
        {
            // [1, N, C] layout — transpose to channel-major.
            var tr = new float[arr.Length];
            for (var i = 0; i < c; i++)
            for (var j = 0; j < n; j++)
                tr[j * c + i] = arr[i * n + j];
            return (tr, n, c);
        }
        return (arr, c, n);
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

    private List<(ScoredBox Box, int Cls)> DetectYolo(InferenceSession s, Mat frame, double confThresh, int[] classes)
    {
        var (ih, iw) = InputSize(s, 640);
        int h = frame.Rows, w = frame.Cols;
        var (tensor, r, dw, dh) = Letterbox(frame, ih, iw);
        var (v, c, n) = RunHead(s, tensor);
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

    private (List<PosePerson> Persons, List<ScoredBox> PoseFaces) DetectPose(Mat frame)
    {
        var (ih, iw) = InputSize(_pose, 480);
        int h = frame.Rows, w = frame.Cols;
        var (tensor, r, dw, dh) = Letterbox(frame, ih, iw);
        var (v, _, n) = RunHead(_pose, tensor);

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
        var poseFaces = new List<ScoredBox>();
        if (boxes.Count == 0) return (persons, poseFaces);

        foreach (var bi in Nms(boxes, 0.25))
        {
            var j = keptIdx[bi];
            var person = new PosePerson { Bbox = SgGeometry.ToXywhn(boxes[bi], w, h) };
            var head = new List<(int K, double X, double Y, double C)>();
            for (var k = 0; k < 17; k++)
            {
                var px = Math.Clamp((v[(5 + 3 * k) * n + j] - dw) / r, 0, w);
                var py = Math.Clamp((v[(6 + 3 * k) * n + j] - dh) / r, 0, h);
                double kc = v[(7 + 3 * k) * n + j];
                if (kc >= _poseKptConf && !(px <= 1.0 && py <= 1.0))
                {
                    person.Kps[SgGeometry.CocoKpNames[k]] = (px / w, py / h, kc);
                    if (k < 5) head.Add((k, px, py, kc));
                }
            }
            persons.Add(person);

            if (head.Count >= 2 && head.Any(p => p.K is 0 or 1 or 2))
            {
                double minX = head.Min(p => p.X), maxX = head.Max(p => p.X);
                double minY = head.Min(p => p.Y), maxY = head.Max(p => p.Y);
                var span = Math.Max(Math.Max(maxX - minX, maxY - minY), 36.0);
                var padX = head.Count >= 4 ? 0.72 * span : 1.05 * span;
                double cx = 0.5 * (minX + maxX), cy = 0.5 * (minY + maxY);
                var fx1 = Math.Max(0.0, cx - padX);
                var fy1 = Math.Max(0.0, cy - 1.05 * span);
                var fx2 = Math.Min(w, cx + padX);
                var fy2 = Math.Min(h, cy + 1.05 * span);
                if (fx2 > fx1 + 10 && fy2 > fy1 + 10)
                    poseFaces.Add(new ScoredBox((float)fx1, (float)fy1, (float)fx2, (float)fy2, (float)head.Average(p => p.C)));
            }
        }
        return (persons, poseFaces);
    }

    /// <summary>
    /// Distance of the person holding <paramref name="phone"/> on the face lock's scale. The holder is the
    /// face nearest the phone within 4 face-heights; with no such face the phone's long side is used
    /// (a ~16 cm phone vs a ~20 cm face box, biased to "near" so a hidden face never drops a real capture).
    /// <paramref name="fromFace"/> is false for the phone-size estimate.
    /// </summary>
    private static double EstimateDistanceCm(ScoredBox phone, IReadOnlyList<ScoredBox> faces, int frameH,
        Func<ScoredBox, double> faceCm, out bool fromFace)
    {
        fromFace = false;
        if (frameH <= 0) return 0;
        double pcx = (phone.X1 + phone.X2) / 2, pcy = (phone.Y1 + phone.Y2) / 2;
        double bestNd = double.MaxValue;
        ScoredBox? best = null;
        foreach (var f in faces)
        {
            double fh = f.Y2 - f.Y1;
            if (fh <= 1) continue;
            double fcx = (f.X1 + f.X2) / 2, fcy = (f.Y1 + f.Y2) / 2;
            var nd = Math.Sqrt((pcx - fcx) * (pcx - fcx) + (pcy - fcy) * (pcy - fcy)) / fh;
            if (nd <= 4.0 && nd < bestNd)
            {
                bestNd = nd;
                best = f;
            }
        }
        if (best is { } holder)
        {
            fromFace = true;
            return faceCm(holder);
        }
        var longSide = Math.Max(phone.X2 - phone.X1, phone.Y2 - phone.Y1) / frameH;
        return longSide <= 0 ? 0 : SgDistance.FaceFracToCm(longSide / 0.8);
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

    public CaptureResult DetectAndClassify(Mat frame, IReadOnlyList<YuNetFace> yunetFaces)
    {
        int h = frame.Rows, w = frame.Cols;
        var faces = new List<ScoredBox>();
        var mobiles = new List<ScoredBox>();

        // Pose AND the COCO phone backup run next to Stage 1 (separate sessions, read-only frame):
        // same detections, but the two big phone models no longer wait for each other — the phone
        // check takes about as long as the slower model instead of both added up.
        // On the graphics card the models run one after another (each takes a few ms and the
        // card works on one at a time anyway); on the CPU they run side by side.
        var poseTask = OnGpu ? Task.FromResult(DetectPose(frame)) : Task.Run(() => DetectPose(frame));
        var cocoTask = UseFallback && _coco is not null
            ? (OnGpu
                ? Task.FromResult(DetectYolo(_coco, frame, _cocoConf, new[] { 67 }).Select(x => x.Box).ToList())
                : Task.Run(() => DetectYolo(_coco, frame, _cocoConf, new[] { 67 }).Select(x => x.Box).ToList()))
            : null;
        foreach (var (box, cls) in DetectYolo(_stage1, frame, _stage1Conf, new[] { 0, 1 }))
            (cls == 0 ? faces : mobiles).Add(box);
        var (persons, poseFaces) = poseTask.GetAwaiter().GetResult();
        if (UseFallback)
        {
            faces = SgGeometry.MergeUnique(faces, poseFaces, 0.25);
            if (cocoTask is not null)
                mobiles = SgGeometry.MergeUnique(mobiles, cocoTask.GetAwaiter().GetResult(), 0.35);
        }

        var allFaces = SgGeometry.MergeUnique(faces, yunetFaces.Select(f => f.Box), 0.25);
        var dropped = 0;
        if (SgDistance.Enabled(_minDistanceCm, _maxDistanceCm))
        {
            // Detection area: people / faces / phones outside MIN..MAX cm are removed entirely (not drawn,
            // not classified, never alert). Phones are judged by their holder's face (all faces), and only
            // the far end applies when no face is near the phone (a phone close to the lens is the threat).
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
                var cm = EstimateDistanceCm(m, everyFace, h, FaceCm, out var fromFace);
                var keep = fromFace ? InArea(cm) : (_maxDistanceCm <= 0 || cm <= _maxDistanceCm);
                if (keep) keptMobiles.Add(m);
                else dropped++;
            }
            mobiles = keptMobiles;
            allFaces = everyFace.Where(f => InArea(FaceCm(f))).ToList();
            // A pose skeleton stays only when its head belongs to a face inside the area.
            persons = persons.Where(p => allFaces.Any(f => HeadInside(p, f, w, h))).ToList();
        }
        var faceXywhns = allFaces.Select(b => SgGeometry.ToXywhn(b, w, h)).ToList();

        var outcomes = Enumerable.Repeat(new MobileOutcome("", "", 0.0), mobiles.Count).ToList();
        var kinDebug = new Dictionary<int, (double, float[])>();
        var s3Idx = new List<int>();
        var crops = new List<Mat>();
        var kinStd = new List<float[]>();
        var kinRaw = new List<float[]>();

        for (var i = 0; i < mobiles.Count; i++)
        {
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

        var frameMax = 0.0;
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
            KinDebug = kinDebug,
            FrameMaxProb = frameMax,
            ImgSz = Stage1ImgSz,
            OutOfAreaDropped = dropped,
        };
    }

    public void Dispose()
    {
        _stage1.Dispose();
        _pose.Dispose();
        _coco?.Dispose();
        _fusion.Dispose();
    }
}
