using client.Services.FaceVerify;
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;

namespace client.Services.ScreenGuard;

/// <summary>
/// One detected face: pixel box + a 15-value row in the layout every ScreenGuard rule reads
/// (x, y, w, h, 5 landmarks as x/y pairs in ArcFace order, score). Filled from SCRFD det_10g.
/// </summary>
public sealed class SgFace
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
/// ScreenGuard's faces use the SAME models and code as the face lock (BuffaloFace.cs):
/// SCRFD det_10g finds faces + 5 landmarks, w600k_r50 (512-D) makes the face code, so a face
/// seen here compares directly with the employee's face enrolled on the web.
/// (YuNet + SFace from the Python handover were removed on 2026-12-10.)
/// </summary>
public sealed class SgFaceIdentity : IDisposable
{
    private readonly ScrfdDetector _detector;
    private readonly ArcFaceRecognizer _arc;
    private readonly float _scoreThresh;
    private readonly int _detInput;

    public SgFaceIdentity(string detPath, string recPath, float scoreThresh, SessionOptions ortOptions, int detInput = 640)
    {
        // Graphics card first (DirectML: NVIDIA / AMD / Intel Arc), CPU only when no card can run them.
        _detector = ScrfdDetector.CreateAccelerated(detPath, ortOptions);
        _arc = ArcFaceRecognizer.CreateAccelerated(recPath, ortOptions);
        _scoreThresh = scoreThresh;
        _detInput = detInput;
        // Warm-up so the first real frame is not slow.
        using var dummy = new Mat(360, 640, MatType.CV_8UC3, Scalar.All(0));
        _detector.Detect(dummy, _scoreThresh, _detInput);
    }

    public List<SgFace> Detect(Mat rawBgr)
    {
        int hImg = rawBgr.Rows, wImg = rawBgr.Cols;
        var list = new List<SgFace>();
        foreach (var d in _detector.Detect(rawBgr, _scoreThresh, _detInput))
        {
            var x1 = Math.Max(0.0, d.X1);
            var y1 = Math.Max(0.0, d.Y1);
            var x2 = Math.Min(wImg, d.X2);
            var y2 = Math.Min(hImg, d.Y2);
            if (!(x2 > x1 + 12 && y2 > y1 + 12) || !d.HasKps) continue;
            var f = new float[15];
            f[0] = (float)x1; f[1] = (float)y1; f[2] = (float)(x2 - x1); f[3] = (float)(y2 - y1);
            for (var i = 0; i < 5; i++)
            {
                f[4 + 2 * i] = d.Kps[i].X;
                f[5 + 2 * i] = d.Kps[i].Y;
            }
            f[14] = d.Score;
            list.Add(new SgFace { Box = new ScoredBox((float)x1, (float)y1, (float)x2, (float)y2, d.Score), Row = f });
        }
        return list;
    }

    /// <summary>Where the face models run, e.g. "det GPU: Intel(R) Arc(TM) 140V GPU, rec GPU: …".</summary>
    public string Device => _detector.Device == _arc.Device ? _detector.Device : $"det {_detector.Device}, rec {_arc.Device}";

    /// <summary>Face codes always come from the login face model (comparable with enrolled templates).</summary>
    public bool UsesLoginModel => true;

    /// <summary>512-D w600k_r50 face code for one detected face (same alignment as the face lock).</summary>
    public float[]? Embed(Mat rawBgr, float[]? row)
    {
        if (row is null || row.Length < 14) return null;
        var five = new Point2f[5];
        for (var i = 0; i < 5; i++) five[i] = new Point2f(row[4 + 2 * i], row[5 + 2 * i]);
        return _arc.Embed(rawBgr, five);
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

    public void Dispose()
    {
        _detector.Dispose();
        _arc.Dispose();
    }
}

/// <summary>
/// Port of PrimaryFaceTracker: locks one primary operator (P01) by face code, never promotes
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

    public List<TrackedFace> Update(Mat rawBgr, List<SgFace> faces, int imgW, int imgH, double dtS)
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
