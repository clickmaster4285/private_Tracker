using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace client.Services.FaceVerify;

/// <summary>One SCRFD face in frame pixels: box (x1,y1,x2,y2), score and 5 landmarks
/// (left eye, right eye, nose, left mouth corner, right mouth corner — image left/right,
/// the ArcFace template order). <see cref="HasKps"/> is false when the model has no landmark head.</summary>
public sealed class ScrfdDetection
{
    public float X1, Y1, X2, Y2, Score;
    public Point2f[] Kps = new Point2f[5];
    public bool HasKps;
}

/// <summary>
/// InsightFace buffalo_l SCRFD face detector (det_10g.onnx) — the ONE face detector of the product:
/// face lock / AlphaGate, ScreenGuard, and (in Python) face_worker + camera_worker.
/// Decoding is the face lock's original code moved here unchanged (parity with face_worker).
/// Thread-safe: ORT runs are serialised.
/// </summary>
public sealed class ScrfdDetector : IDisposable
{
    private static readonly int[] FeatStrides = { 8, 16, 32 };
    private const int NumAnchors = 2;

    private readonly InferenceSession _session;
    private readonly string _input;
    private readonly bool _useKps;
    private readonly Dictionary<(int, int, int), float[,]> _centerCache = new();
    private readonly object _gate = new();

    public ScrfdDetector(string modelPath, SessionOptions options)
        : this(new InferenceSession(modelPath, options), "CPU")
    {
    }

    /// <summary>Wraps a ready session (e.g. from <see cref="OrtAccel.CreateSession"/>).</summary>
    public ScrfdDetector(InferenceSession session, string device)
    {
        _session = session;
        Device = device;
        _input = _session.InputMetadata.Keys.First();
        _useKps = _session.OutputMetadata.Count == 9;
    }

    /// <summary>Where the model runs, e.g. "GPU: Intel(R) Arc(TM) 140V GPU" or "CPU".</summary>
    public string Device { get; }

    /// <summary>
    /// det_10g's reshape nodes are built for a 640×640 input: the CPU tolerates other sizes, DirectML
    /// does not ("Reshape … parameter is incorrect"). On a graphics card every call therefore runs at 640.
    /// </summary>
    public bool FixedAt640 => Device != "CPU";

    /// <summary>On the PC's graphics card when one can run it, else on the CPU with <paramref name="cpuOptions"/>.</summary>
    public static ScrfdDetector CreateAccelerated(string modelPath, SessionOptions cpuOptions)
    {
        var s = OrtAccel.CreateSession(modelPath, cpuOptions, out var device);
        return new ScrfdDetector(s, device);
    }

    /// <summary>
    /// Detect faces in a BGR frame. The frame is letterboxed (top-left) into a square of
    /// <paramref name="inputSize"/> (640 = InsightFace default). Boxes/landmarks are in frame pixels.
    /// </summary>
    public List<ScrfdDetection> Detect(Mat bgr, float detThresh, int inputSize = 640, float nmsThresh = 0.4f)
    {
        var list = new List<ScrfdDetection>();
        if (bgr.Empty() || bgr.Width < 16 || bgr.Height < 16)
            return list;
        if (FixedAt640) inputSize = 640;

        var imgH = bgr.Height;
        var imgW = bgr.Width;
        var imRatio = (float)imgH / imgW;
        const float modelRatio = 1f;
        int newWidth, newHeight;
        if (imRatio > modelRatio)
        {
            newHeight = inputSize;
            newWidth = Math.Max(1, (int)(newHeight / imRatio));
        }
        else
        {
            newWidth = inputSize;
            newHeight = Math.Max(1, (int)(newWidth * imRatio));
        }
        var detScale = (float)newHeight / imgH;

        using var resized = new Mat();
        Cv2.Resize(bgr, resized, new Size(newWidth, newHeight));
        using var detImg = new Mat(inputSize, inputSize, MatType.CV_8UC3, Scalar.All(0));
        resized.CopyTo(detImg[new Rect(0, 0, newWidth, newHeight)]);

        // InsightFace SCRFD: RGB planes, (x - 127.5) / 128
        var tensor = ToPlanarRgb(detImg, 1f / 128f, -127.5f / 128f);

        float[][] outs;
        lock (_gate)
        {
            var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(_input, tensor) };
            using var results = _session.Run(inputs);
            outs = results.Select(r => r.AsEnumerable<float>().ToArray()).ToArray();
        }

        var scoresList = new List<float>();
        var boxesList = new List<float[]>();
        var kpsList = new List<float[]>();

        for (var idx = 0; idx < FeatStrides.Length; idx++)
        {
            var stride = FeatStrides[idx];
            var scores = outs[idx];
            var bboxPreds = outs[idx + 3];
            float[]? kpsPreds = _useKps ? outs[idx + 6] : null;

            var height = inputSize / stride;
            var width = inputSize / stride;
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

        foreach (var i in Nms(dets, nmsThresh))
        {
            var d = dets[i];
            var det = new ScrfdDetection
            {
                X1 = d[0] / detScale, Y1 = d[1] / detScale,
                X2 = d[2] / detScale, Y2 = d[3] / detScale,
                Score = d[4],
            };
            if (i < kpsOrdered.Count)
            {
                var k = kpsOrdered[i];
                for (var p = 0; p < 5; p++)
                    det.Kps[p] = new Point2f(k[p * 2] / detScale, k[p * 2 + 1] / detScale);
                det.HasKps = true;
            }
            list.Add(det);
        }

        return list;
    }

    /// <summary>
    /// BGR 8-bit image → 1×3×H×W float tensor, RGB planes, value·scale + shift. OpenCV does the
    /// conversion in bulk (was a per-pixel C# loop: ~1.2 M calls per 640×640 frame).
    /// </summary>
    internal static DenseTensor<float> ToPlanarRgb(Mat bgr, float scale, float shift)
    {
        int h = bgr.Rows, w = bgr.Cols, plane = h * w;
        var data = new float[3 * plane];
        using var f32 = new Mat();
        bgr.ConvertTo(f32, MatType.CV_32FC3, scale, shift);
        var ch = Cv2.Split(f32);
        try
        {
            // ch[0]=B ch[1]=G ch[2]=R → planes R, G, B
            for (var c = 0; c < 3; c++)
            {
                using var src = ch[2 - c].IsContinuous() ? ch[2 - c] : ch[2 - c].Clone();
                System.Runtime.InteropServices.Marshal.Copy(src.Data, data, c * plane, plane);
            }
        }
        finally
        {
            foreach (var m in ch) m.Dispose();
        }
        return new DenseTensor<float>(data, new[] { 1, 3, h, w });
    }

    private float[,] GetAnchorCenters(int height, int width, int stride)
    {
        var key = (height, width, stride);
        lock (_centerCache)
        {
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

    public void Dispose() => _session.Dispose();
}

/// <summary>
/// InsightFace buffalo_l recognition (w600k_r50.onnx, 512-D) — the ONE face-recognition model of the
/// product (face lock, AlphaGate, ScreenGuard, server enrolment, CCTV attendance). LMEDS 5-point
/// alignment to 112×112 + RGB (x-127.5)/127.5, as face_worker (face-preprocess-v2-buffalo-l).
/// Thread-safe: ORT runs are serialised.
/// </summary>
public sealed class ArcFaceRecognizer : IDisposable
{
    private static readonly Point2f[] ArcFace5 =
    {
        new(38.2946f, 51.6963f),
        new(73.5318f, 51.5014f),
        new(56.0252f, 71.7366f),
        new(41.5493f, 92.3655f),
        new(70.7299f, 92.2041f),
    };

    private readonly InferenceSession _session;
    private readonly string _input;
    private readonly object _gate = new();

    public ArcFaceRecognizer(string modelPath, SessionOptions options)
        : this(new InferenceSession(modelPath, options), "CPU")
    {
    }

    /// <summary>Wraps a ready session (e.g. from <see cref="OrtAccel.CreateSession"/>).</summary>
    public ArcFaceRecognizer(InferenceSession session, string device)
    {
        _session = session;
        Device = device;
        _input = _session.InputMetadata.Keys.First();
    }

    /// <summary>Where the model runs, e.g. "GPU: Intel(R) Arc(TM) 140V GPU" or "CPU".</summary>
    public string Device { get; }

    /// <summary>On the PC's graphics card when one can run it, else on the CPU with <paramref name="cpuOptions"/>.</summary>
    public static ArcFaceRecognizer CreateAccelerated(string modelPath, SessionOptions cpuOptions)
    {
        var s = OrtAccel.CreateSession(modelPath, cpuOptions, out var device);
        return new ArcFaceRecognizer(s, device);
    }

    /// <summary>Warp the face to the 112×112 ArcFace template (5 landmarks in template order). Caller disposes.</summary>
    public static Mat? Align112(Mat bgr, Point2f[] five)
    {
        using var inliers = new Mat();
        using var m = Cv2.EstimateAffinePartial2D(
            InputArray.Create(five),
            InputArray.Create(ArcFace5),
            inliers,
            RobustEstimationAlgorithms.LMEDS);
        if (m == null || m.Empty())
            return null;
        var outMat = new Mat();
        Cv2.WarpAffine(bgr, outMat, m, new Size(112, 112), InterpolationFlags.Linear,
            BorderTypes.Constant, Scalar.All(0));
        return outMat;
    }

    /// <summary>L2-normalised 512-D code of an aligned 112×112 BGR face.</summary>
    public float[] Embed(Mat faceBgr112)
    {
        // InsightFace ArcFace: RGB planes, (x - 127.5) / 127.5
        var tensor = ScrfdDetector.ToPlanarRgb(faceBgr112, 1f / 127.5f, -1f);

        float[] output;
        lock (_gate)
        {
            var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(_input, tensor) };
            using var results = _session.Run(inputs);
            output = results.First().AsEnumerable<float>().ToArray();
        }
        return L2Normalize(output);
    }

    /// <summary>Align + embed in one step (null when alignment fails).</summary>
    public float[]? Embed(Mat bgr, Point2f[] five)
    {
        using var aligned = Align112(bgr, five);
        return aligned is null ? null : Embed(aligned);
    }

    public static float[] L2Normalize(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += x * x;
        var n = Math.Sqrt(sum);
        if (n < 1e-12) return (float[])v.Clone();
        var o = new float[v.Length];
        for (var i = 0; i < v.Length; i++) o[i] = (float)(v[i] / n);
        return o;
    }

    public void Dispose() => _session.Dispose();
}
