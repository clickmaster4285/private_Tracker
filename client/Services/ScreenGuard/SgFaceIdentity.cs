using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace client.Services.ScreenGuard;

/// <summary>One YuNet face: pixel box + the raw 15-value row (box, 5 landmarks, score).</summary>
public sealed class YuNetFace
{
    public ScoredBox Box { get; init; }
    public float[] Row { get; init; } = Array.Empty<float>();
}

/// <summary>One face as seen by the tracker this frame.</summary>
public sealed class TrackedFace
{
    public ScoredBox Box { get; init; }
    public float[] Row { get; init; } = Array.Empty<float>();
    public double HFrac { get; init; }
    public double Area { get; init; }
    public string Pid { get; set; } = "OTHER";
    public double FrontS { get; set; }
    public bool IsPrimary { get; set; }
    public double? Sim { get; set; }
}

/// <summary>
/// Port of FaceIdentityDetector: OpenCV YuNet (faces + 5 landmarks) and SFace 128-D identity.
/// OpenCvSharp has no FaceRecognizerSF wrapper, so alignCrop + feature run here (same template,
/// least-squares similarity = OpenCV's getSimilarityTransformMatrix, RGB 0..255 input).
/// </summary>
public sealed class SgFaceIdentity : IDisposable
{
    // OpenCV FaceRecognizerSF 112×112 landmark template.
    private static readonly double[,] SfaceTemplate =
    {
        { 38.2946, 51.6963 }, { 73.5318, 51.5014 }, { 56.0252, 71.7366 },
        { 41.5493, 92.3655 }, { 70.7299, 92.2041 },
    };

    private readonly FaceDetectorYN _detector;
    private readonly InferenceSession _sface;
    private readonly string _sfaceInput;
    // Login face lock model (InsightFace buffalo_l w600k_r50, 512-D). When loaded, every face
    // code comes from it so faces compare directly with the employee's enrolled login templates.
    private readonly InferenceSession? _arc;
    private readonly string _arcInput = "";
    private static readonly Point2f[] ArcFace5 =
    {
        new(38.2946f, 51.6963f), new(73.5318f, 51.5014f), new(56.0252f, 71.7366f),
        new(41.5493f, 92.3655f), new(70.7299f, 92.2041f),
    };
    private readonly Size _inputSize;
    private readonly object _gate = new();

    public SgFaceIdentity(string yunetPath, string sfacePath, Size inputSize, float scoreThresh, SessionOptions ortOptions,
        string? loginRecognizerPath = null)
    {
        if (!string.IsNullOrEmpty(loginRecognizerPath) && File.Exists(loginRecognizerPath))
        {
            _arc = new InferenceSession(loginRecognizerPath, ortOptions);
            _arcInput = _arc.InputMetadata.Keys.First();
        }
        _inputSize = inputSize;
        _detector = FaceDetectorYN.Create(yunetPath, "", inputSize, scoreThresh, 0.3f, 5000);
        _sface = new InferenceSession(sfacePath, ortOptions);
        _sfaceInput = _sface.InputMetadata.Keys.First();
        using var dummy = new Mat(inputSize.Height, inputSize.Width, MatType.CV_8UC3, Scalar.All(0));
        using var outM = new Mat();
        _detector.Detect(dummy, outM);
    }

    public List<YuNetFace> Detect(Mat rawBgr)
    {
        int hImg = rawBgr.Rows, wImg = rawBgr.Cols;
        var list = new List<YuNetFace>();
        using var small = new Mat();
        Cv2.Resize(rawBgr, small, _inputSize);
        using var dets = new Mat();
        lock (_gate) _detector.Detect(small, dets);
        if (dets.Empty() || dets.Rows == 0) return list;

        var sx = wImg / (double)_inputSize.Width;
        var sy = hImg / (double)_inputSize.Height;
        var cols = dets.Cols;
        for (var r = 0; r < dets.Rows; r++)
        {
            var f = new float[cols];
            for (var c = 0; c < cols; c++) f[c] = dets.At<float>(r, c);
            // x values at even indices 0..12, y at odd 1..13 (box + 5 landmarks); score stays.
            for (var i = 0; i < 14 && i < cols - 1; i++)
                f[i] = (float)(f[i] * (i % 2 == 0 ? sx : sy));
            var x1 = Math.Max(0.0, f[0]);
            var y1 = Math.Max(0.0, f[1]);
            var x2 = Math.Min(wImg, x1 + f[2]);
            var y2 = Math.Min(hImg, y1 + f[3]);
            if (x2 > x1 + 12 && y2 > y1 + 12)
                list.Add(new YuNetFace { Box = new ScoredBox((float)x1, (float)y1, (float)x2, (float)y2, f[cols - 1]), Row = f });
        }
        return list;
    }

    /// <summary>True when face codes come from the login face model (comparable with enrolled templates).</summary>
    public bool UsesLoginModel => _arc is not null;

    /// <summary>
    /// Face code for one YuNet face: the login model's 512-D code (same alignment + preprocessing as
    /// the face lock) when loaded, otherwise SFace's 128-D feature.
    /// </summary>
    public float[]? Embed(Mat rawBgr, float[]? row)
    {
        if (row is null || row.Length < 14) return null;
        if (_arc is not null) return EmbedLogin(rawBgr, row);
        using var warp = SimilarityTransform(row);
        using var aligned = new Mat();
        Cv2.WarpAffine(rawBgr, aligned, warp, new Size(112, 112), InterpolationFlags.Linear);

        var t = SgGeometry.Blob(aligned, 1.0, out _); // RGB 0..255, like FaceRecognizerSF::feature
        lock (_gate)
        {
            using var res = _sface.Run(new[] { NamedOnnxValue.CreateFromTensor(_sfaceInput, t) });
            return res.First().AsEnumerable<float>().ToArray();
        }
    }

    private float[]? EmbedLogin(Mat rawBgr, float[] row)
    {
        // YuNet landmarks share the ArcFace 5-point order; LMEDS like the face lock (FaceRecognitionEngine).
        var src = new Point2f[5];
        for (var i = 0; i < 5; i++) src[i] = new Point2f(row[4 + 2 * i], row[5 + 2 * i]);
        using var inliers = new Mat();
        using var m = Cv2.EstimateAffinePartial2D(InputArray.Create(src), InputArray.Create(ArcFace5), inliers,
            RobustEstimationAlgorithms.LMEDS);
        if (m is null || m.Empty()) return null;
        using var aligned = new Mat();
        Cv2.WarpAffine(rawBgr, aligned, m, new Size(112, 112), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
        // InsightFace ArcFace input: RGB, (x - 127.5) / 127.5
        var t = SgGeometry.Blob(aligned, 1.0, out var data);
        for (var i = 0; i < data.Length; i++) data[i] = (data[i] - 127.5f) / 127.5f;
        float[] v;
        lock (_gate)
        {
            using var res = _arc!.Run(new[] { NamedOnnxValue.CreateFromTensor(_arcInput, t) });
            v = res.First().AsEnumerable<float>().ToArray();
        }
        return L2Normalize(v);
    }

    public static float[] L2Normalize(float[] v)
    {
        double n = 0;
        foreach (var x in v) n += x * x;
        n = Math.Sqrt(n);
        if (n < 1e-12) return (float[])v.Clone();
        var o = new float[v.Length];
        for (var i = 0; i < v.Length; i++) o[i] = (float)(v[i] / n);
        return o;
    }

    /// <summary>OpenCV FR_COSINE: cosine of the two L2-normalised features.</summary>
    public static double CosineSim(float[]? a, float[]? b)
    {
        if (a is null || b is null || a.Length != b.Length) return 0.0;
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        if (na <= 1e-12 || nb <= 1e-12) return 0.0;
        return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    private static Mat SimilarityTransform(float[] row)
    {
        // Least-squares similarity (rotation + uniform scale + translation) landmark → template.
        double msx = 0, msy = 0, mdx = 0, mdy = 0;
        for (var i = 0; i < 5; i++)
        {
            msx += row[4 + 2 * i];
            msy += row[5 + 2 * i];
            mdx += SfaceTemplate[i, 0];
            mdy += SfaceTemplate[i, 1];
        }
        msx /= 5; msy /= 5; mdx /= 5; mdy /= 5;
        double num1 = 0, num2 = 0, den = 0;
        for (var i = 0; i < 5; i++)
        {
            var sx = row[4 + 2 * i] - msx;
            var sy = row[5 + 2 * i] - msy;
            var dx = SfaceTemplate[i, 0] - mdx;
            var dy = SfaceTemplate[i, 1] - mdy;
            num1 += sx * dx + sy * dy;
            num2 += sx * dy - sy * dx;
            den += sx * sx + sy * sy;
        }
        den = Math.Max(den, 1e-9);
        var a = num1 / den;
        var b = num2 / den;
        var tx = mdx - (a * msx - b * msy);
        var ty = mdy - (b * msx + a * msy);
        var m = new Mat(2, 3, MatType.CV_64FC1);
        m.Set(0, 0, a); m.Set(0, 1, -b); m.Set(0, 2, tx);
        m.Set(1, 0, b); m.Set(1, 1, a); m.Set(1, 2, ty);
        return m;
    }

    public void Dispose()
    {
        _detector.Dispose();
        _sface.Dispose();
        _arc?.Dispose();
    }
}

/// <summary>
/// Port of PrimaryFaceTracker: locks one primary operator (P01) via SFace, never promotes
/// others, and resumes P01 only on an identity match.
/// </summary>
public sealed class SgPrimaryFaceTracker
{
    private readonly SgFaceIdentity _id;
    private readonly double _minHFrac;
    private readonly int _maxMiss;
    private readonly double _reidThresh;
    private readonly int _embedInterval;
    private readonly int _maxPrototypes;
    private readonly List<float[]> _prototypes = new();
    private ScoredBox? _activeBox;
    private int _miss;
    private int _age;
    // Seeded from the employee's login face templates: identity is fixed (no first-face
    // enrolment, prototypes never drift towards whoever sits in front).
    private readonly List<float[]> _seed = new();
    private double _seedThresh;

    public SgPrimaryFaceTracker(SgFaceIdentity id, string primaryPid, double minHFrac, int maxMiss,
        double reidThresh, int embedInterval, int maxPrototypes = 6)
    {
        _id = id;
        PrimaryPid = primaryPid;
        _minHFrac = minHFrac;
        _maxMiss = maxMiss;
        _reidThresh = reidThresh;
        _embedInterval = Math.Max(1, embedInterval);
        _maxPrototypes = maxPrototypes;
        Reset();
    }

    public string PrimaryPid { get; private set; }
    public bool Enrolled { get; private set; }
    /// <summary>
    /// True: only the employee's enrolled login face (admin-saved embeddings) can be the tracked person;
    /// without them nobody is tracked. False: the old "first big face = P01" behaviour.
    /// </summary>
    public bool RequireLoginFace { get; set; }

    /// <summary>"login_face" (tracking the enrolled employee), "none" (no face data: nobody tracked) or "first_face".</summary>
    public string IdentitySource => _seed.Count > 0 ? "login_face" : RequireLoginFace ? "none" : "first_face";

    /// <summary>
    /// Use the employee's enrolled login face templates as P01's identity. Only a face whose code
    /// matches them (cosine ≥ <paramref name="threshold"/>) is ever counted as P01.
    /// </summary>
    public void SeedFromLoginTemplates(IEnumerable<float[]> templates, string pid, double threshold)
    {
        _seed.Clear();
        foreach (var t in templates)
            if (t is { Length: > 0 }) _seed.Add(SgFaceIdentity.L2Normalize(t));
        if (_seed.Count == 0) return;
        PrimaryPid = pid;
        _seedThresh = threshold;
        Reset();
    }

    private double ReidThresh => _seed.Count > 0 ? _seedThresh : _reidThresh;
    public double FrontS { get; private set; }

    public void Reset()
    {
        Enrolled = _seed.Count > 0;
        _prototypes.Clear();
        _prototypes.AddRange(_seed);
        _activeBox = null;
        _miss = 0;
        _age = 0;
        FrontS = 0.0;
    }

    private double MaxSim(float[]? emb)
    {
        if (emb is null || _prototypes.Count == 0) return 0.0;
        return _prototypes.Max(p => SgFaceIdentity.CosineSim(emb, p));
    }

    private void UpdatePrototypes(float[]? emb, double sim)
    {
        if (_seed.Count > 0) return; // enrolled login identity stays fixed
        if (emb is null || sim < 0.42) return;
        if (_prototypes.Count < _maxPrototypes && sim < 0.78)
        {
            _prototypes.Add((float[])emb.Clone());
        }
        else if (_prototypes.Count > 0)
        {
            var bestI = 0;
            var bestS = double.MinValue;
            for (var i = 0; i < _prototypes.Count; i++)
            {
                var s = SgFaceIdentity.CosineSim(emb, _prototypes[i]);
                if (s > bestS) { bestS = s; bestI = i; }
            }
            var upd = new float[emb.Length];
            double norm = 0;
            for (var k = 0; k < emb.Length; k++)
            {
                upd[k] = 0.80f * _prototypes[bestI][k] + 0.20f * emb[k];
                norm += upd[k] * upd[k];
            }
            norm = Math.Sqrt(norm);
            if (norm > 1e-6)
            {
                for (var k = 0; k < upd.Length; k++) upd[k] = (float)(upd[k] / norm);
                _prototypes[bestI] = upd;
            }
        }
    }

    public List<TrackedFace> Update(Mat rawBgr, List<YuNetFace> faces, int imgW, int imgH, double dtS)
    {
        var items = faces.Select(d => new TrackedFace
        {
            Box = d.Box,
            Row = d.Row,
            HFrac = (d.Box.Y2 - d.Box.Y1) / Math.Max(1.0, imgH),
            Area = Math.Max(1.0, (double)(d.Box.X2 - d.Box.X1) * (d.Box.Y2 - d.Box.Y1)),
        }).ToList();

        if (items.Count == 0)
        {
            if (_activeBox is not null)
            {
                _miss++;
                if (_miss > _maxMiss) _activeBox = null;
            }
            return items;
        }

        if (!Enrolled)
        {
            if (RequireLoginFace) return items; // no enrolled face data: never adopt whoever sits down
            var fg = items.Where(it => it.HFrac >= _minHFrac && it.Box.Conf >= 0.70).ToList();
            if (fg.Count > 0)
            {
                var chosen = fg.MaxBy(it => it.Area)!;
                var emb = _id.Embed(rawBgr, chosen.Row);
                if (emb is not null)
                {
                    Enrolled = true;
                    _prototypes.Clear();
                    _prototypes.Add(emb);
                    _activeBox = chosen.Box;
                    _miss = 0;
                    _age = 1;
                    FrontS += dtS;
                    chosen.Pid = PrimaryPid;
                    chosen.FrontS = FrontS;
                    chosen.IsPrimary = true;
                    chosen.Sim = 1.0;
                }
            }
            return items;
        }

        TrackedFace? matched = null;
        if (_activeBox is { } active)
        {
            var bestIou = 0.25;
            foreach (var it in items)
            {
                var iou = SgGeometry.Iou(active, it.Box);
                if (iou >= bestIou)
                {
                    bestIou = iou;
                    matched = it;
                }
            }
            if (matched is not null && (bestIou < 0.45 || (_age + 1) % _embedInterval == 0))
            {
                var emb = _id.Embed(rawBgr, matched.Row);
                var sim = MaxSim(emb);
                matched.Sim = sim;
                if (emb is not null && sim < ReidThresh - 0.04)
                {
                    matched = null;
                    _activeBox = null;
                }
                else if (emb is not null)
                {
                    UpdatePrototypes(emb, sim);
                }
            }
        }

        if (matched is null)
        {
            if (_activeBox is not null)
            {
                _miss++;
                if (_miss > _maxMiss) _activeBox = null;
            }
            if (_activeBox is null)
            {
                TrackedFace? bestCand = null;
                var bestSim = ReidThresh;
                foreach (var it in items)
                {
                    if (it.HFrac < _minHFrac * 0.65) continue;
                    var emb = _id.Embed(rawBgr, it.Row);
                    var sim = MaxSim(emb);
                    it.Sim = sim;
                    if (sim >= bestSim)
                    {
                        bestSim = sim;
                        bestCand = it;
                    }
                }
                if (bestCand is not null)
                {
                    matched = bestCand;
                    matched.Sim = bestSim;
                }
            }
        }

        if (matched is not null)
        {
            _activeBox = matched.Box;
            _miss = 0;
            _age++;
            FrontS += dtS;
            matched.Pid = PrimaryPid;
            matched.FrontS = FrontS;
            matched.IsPrimary = true;
        }
        return items;
    }
}
