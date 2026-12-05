using OpenCvSharp;

namespace client.Services.ScreenGuard;

/// <summary>Normalised centre box (cx, cy, w, h) in 0..1 of the frame.</summary>
public readonly record struct Xywhn(double Cx, double Cy, double W, double H);

/// <summary>One detected box in frame pixels (x1, y1, x2, y2) with its confidence.</summary>
public readonly record struct ScoredBox(float X1, float Y1, float X2, float Y2, float Conf)
{
    public float Width => X2 - X1;
    public float Height => Y2 - Y1;
}

/// <summary>
/// Webcam distance from face size, on the face lock's own scale (face height ÷ picture height:
/// 0.25 = 70 cm, 0.48 = 50 cm, linear in between; 1/distance outside that band).
/// </summary>
public static class SgDistance
{
    public static double FaceFracToCm(double frac)
    {
        if (frac <= 0) return double.MaxValue;
        if (frac <= 0.25) return 17.5 / frac;               // 70 cm at 0.25, further = smaller face
        if (frac <= 0.48) return 70.0 - (frac - 0.25) / 0.23 * 20.0;
        return 24.0 / frac;                                 // 50 cm at 0.48, closer = bigger face
    }

    /// <summary>True when <paramref name="cm"/> is inside [min, max] (0 = that end not limited).</summary>
    public static bool InBand(double cm, double minCm, double maxCm) =>
        (maxCm <= 0 || cm <= maxCm) && (minCm <= 0 || cm >= minCm);

    public static bool Enabled(double minCm, double maxCm) => minCm > 0 || maxCm > 0;
}

/// <summary>One pose person: normalised bbox + visible keypoints (normalised x, y, conf).</summary>
public sealed class PosePerson
{
    public Xywhn Bbox { get; init; }
    public Dictionary<string, (double X, double Y, double C)> Kps { get; } = new();
}

/// <summary>
/// Port of screenguard/geometry.py: box maths, Stage 2 safe-position rules,
/// the 35%-expanded 224×224 crop and the 14 body measurements (exact training formulas).
/// </summary>
public static class SgGeometry
{
    private static readonly float[] ImagenetMean = { 0.485f, 0.456f, 0.406f };
    private static readonly float[] ImagenetStd = { 0.229f, 0.224f, 0.225f };

    public static readonly string[] CocoKpNames =
    {
        "nose", "left_eye", "right_eye", "left_ear", "right_ear",
        "left_shoulder", "right_shoulder", "left_elbow", "right_elbow",
        "left_wrist", "right_wrist", "left_hip", "right_hip",
        "left_knee", "right_knee", "left_ankle", "right_ankle",
    };

    public static readonly (string A, string B)[] SkeletonLinks =
    {
        ("nose", "left_eye"), ("nose", "right_eye"),
        ("left_eye", "left_ear"), ("right_eye", "right_ear"),
        ("left_shoulder", "right_shoulder"),
        ("left_shoulder", "left_elbow"), ("left_elbow", "left_wrist"),
        ("right_shoulder", "right_elbow"), ("right_elbow", "right_wrist"),
        ("left_shoulder", "left_hip"), ("right_shoulder", "right_hip"),
        ("left_hip", "right_hip"),
    };

    /// <summary>Windows-filename-safe duration (e.g. 01m24s, 02h05m00s).</summary>
    public static string FmtHms(double seconds)
    {
        var s = Math.Max(0, (int)Math.Round(seconds, MidpointRounding.ToEven));
        var h = s / 3600;
        var m = (s % 3600) / 60;
        var sec = s % 60;
        return h > 0 ? $"{h:00}h{m:00}m{sec:00}s" : $"{m:00}m{sec:00}s";
    }

    public static double Iou(ScoredBox a, ScoredBox b)
    {
        var ix1 = Math.Max(a.X1, b.X1);
        var iy1 = Math.Max(a.Y1, b.Y1);
        var ix2 = Math.Min(a.X2, b.X2);
        var iy2 = Math.Min(a.Y2, b.Y2);
        var inter = Math.Max(0.0, ix2 - ix1) * Math.Max(0.0, iy2 - iy1);
        if (inter <= 0.0) return 0.0;
        var ua = Math.Max(1.0, (double)(a.X2 - a.X1) * (a.Y2 - a.Y1))
                 + Math.Max(1.0, (double)(b.X2 - b.X1) * (b.Y2 - b.Y1)) - inter;
        return inter / Math.Max(1.0, ua);
    }

    /// <summary>Keep every primary box; add an extra box only when it overlaps none of the merged ones.</summary>
    public static List<ScoredBox> MergeUnique(IReadOnlyList<ScoredBox> primary, IEnumerable<ScoredBox> extras, double iouThresh)
    {
        var merged = new List<ScoredBox>(primary);
        foreach (var e in extras)
        {
            if (merged.All(p => Iou(e, p) < iouThresh))
                merged.Add(e);
        }
        return merged;
    }

    public static Xywhn ToXywhn(ScoredBox b, int imgW, int imgH) => new(
        0.5 * (b.X1 + b.X2) / imgW,
        0.5 * (b.Y1 + b.Y2) / imgH,
        Math.Max(1.0, b.X2 - b.X1) / imgW,
        Math.Max(1.0, b.Y2 - b.Y1) / imgH);

    /// <summary>35%-expanded, zero-padded square crop around the phone, resized to <paramref name="outSize"/>.</summary>
    public static Mat ExtractPaddedSquareCrop(Mat imgBgr, ScoredBox box, double expandRatio, int outSize)
    {
        int hImg = imgBgr.Rows, wImg = imgBgr.Cols;
        var bw = Math.Max(1.0, box.X2 - box.X1);
        var bh = Math.Max(1.0, box.Y2 - box.Y1);
        var cx = 0.5 * (box.X1 + box.X2);
        var cy = 0.5 * (box.Y1 + box.Y2);
        var side = Math.Max(16, (int)Math.Round((1.0 + expandRatio) * Math.Max(bw, bh), MidpointRounding.ToEven));
        var half = side / 2;
        var sx1 = (int)Math.Round(cx, MidpointRounding.ToEven) - half;
        var sy1 = (int)Math.Round(cy, MidpointRounding.ToEven) - half;
        int sx2 = sx1 + side, sy2 = sy1 + side;
        int padL = Math.Max(0, -sx1), padT = Math.Max(0, -sy1);
        int padR = Math.Max(0, sx2 - wImg), padB = Math.Max(0, sy2 - hImg);

        int rx1 = Math.Max(0, sx1), ry1 = Math.Max(0, sy1);
        int rx2 = Math.Min(wImg, sx2), ry2 = Math.Min(hImg, sy2);
        Mat patch;
        if (rx2 <= rx1 || ry2 <= ry1)
        {
            patch = new Mat(side, side, MatType.CV_8UC3, Scalar.All(0));
        }
        else
        {
            using var roi = new Mat(imgBgr, new Rect(rx1, ry1, rx2 - rx1, ry2 - ry1));
            patch = new Mat();
            if (padL > 0 || padT > 0 || padR > 0 || padB > 0)
                Cv2.CopyMakeBorder(roi, patch, padT, padB, padL, padR, BorderTypes.Constant, Scalar.All(0));
            else
                roi.CopyTo(patch);
        }

        var interp = Math.Max(patch.Rows, patch.Cols) >= outSize ? InterpolationFlags.Area : InterpolationFlags.Cubic;
        var outMat = new Mat();
        Cv2.Resize(patch, outMat, new Size(outSize, outSize), 0, 0, interp);
        patch.Dispose();
        return outMat;
    }

    /// <summary>BGR image → [1,3,H,W] RGB float tensor scaled by <paramref name="scale"/> (OpenCV blobFromImage).</summary>
    public static Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float> Blob(Mat bgr, double scale, out float[] data)
    {
        using var blob = OpenCvSharp.Dnn.CvDnn.BlobFromImage(bgr, scale, new Size(bgr.Cols, bgr.Rows), new Scalar(), swapRB: true, crop: false);
        data = new float[3 * bgr.Rows * bgr.Cols];
        System.Runtime.InteropServices.Marshal.Copy(blob.Data, data, 0, data.Length);
        return new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(data, new[] { 1, 3, bgr.Rows, bgr.Cols });
    }

    /// <summary>BGR crop → CHW float RGB, ImageNet-normalised, written into <paramref name="dest"/> at <paramref name="offset"/>.</summary>
    public static void CropToTensor(Mat cropBgr, float[] dest, int offset)
    {
        Blob(cropBgr, 1.0 / 255.0, out var data);
        var plane = cropBgr.Rows * cropBgr.Cols;
        for (var c = 0; c < 3; c++)
        {
            float m = ImagenetMean[c], sd = ImagenetStd[c];
            var o = c * plane;
            for (var i = 0; i < plane; i++)
                dest[offset + o + i] = (data[o + i] - m) / sd;
        }
    }

    public static Xywhn? FindNearestFace(Xywhn cand, IReadOnlyList<Xywhn> faces, double imgW, double imgH)
    {
        if (faces.Count == 0) return null;
        Xywhn best = faces[0];
        var bestD = double.MaxValue;
        foreach (var f in faces)
        {
            var d = Hypot((cand.Cx - f.Cx) * imgW, (cand.Cy - f.Cy) * imgH);
            if (d < bestD) { bestD = d; best = f; }
        }
        return best;
    }

    /// <summary>Stage 2: phone flat at the bottom = desk rest; upright beside the head = ear call.</summary>
    public static string? Stage2SafeReason(Xywhn phone, IReadOnlyList<Xywhn> faces, double imgW, double imgH)
    {
        var pxAr = phone.H * imgH / Math.Max(phone.W * imgW, 1.0);
        if ((phone.Cy > 0.86 && pxAr < 0.85) || (pxAr < 0.40 && phone.Cy > 0.58))
            return "SAFE: DESK REST";
        var face = FindNearestFace(phone, faces, imgW, imgH);
        if (face is { } f)
        {
            var dxNorm = Math.Abs(phone.Cx - f.Cx) / Math.Max(f.W, 1e-4);
            var dyNorm = Math.Abs(phone.Cy - f.Cy) / Math.Max(f.H, 1e-4);
            if ((dxNorm is >= 0.26 and <= 0.95 && dyNorm <= 0.38 && pxAr >= 1.25) ||
                (dxNorm is >= 0.45 and <= 1.20 && dyNorm <= 0.28 && pxAr >= 0.85))
                return "SAFE: EAR CALL";
        }
        return null;
    }

    public static (double X, double Y)? KpPx(PosePerson p, string name, double imgW, double imgH) =>
        p.Kps.TryGetValue(name, out var v) ? (v.X * imgW, v.Y * imgH) : null;

    private static double JointAngleNorm((double X, double Y)? a, (double X, double Y)? b, (double X, double Y)? c)
    {
        if (a is null || b is null || c is null) return 0.5;
        double ux = a.Value.X - b.Value.X, uy = a.Value.Y - b.Value.Y;
        double vx = c.Value.X - b.Value.X, vy = c.Value.Y - b.Value.Y;
        double nu = Hypot(ux, uy), nv = Hypot(vx, vy);
        if (nu < 1e-4 || nv < 1e-4) return 0.5;
        return Math.Acos(Math.Clamp((ux * vx + uy * vy) / (nu * nv), -1.0, 1.0)) / Math.PI;
    }

    private static Xywhn? SynthesizeFaceFromPose(PosePerson? person, double imgW, double imgH)
    {
        if (person is null) return null;
        var pts = new List<(double X, double Y)>();
        foreach (var nm in new[] { "nose", "left_eye", "right_eye", "left_ear", "right_ear" })
            if (KpPx(person, nm, imgW, imgH) is { } pt) pts.Add(pt);
        if (pts.Count == 0) return null;
        var spanX = pts.Max(p => p.X) - pts.Min(p => p.X);
        var ls = KpPx(person, "left_shoulder", imgW, imgH);
        var rs = KpPx(person, "right_shoulder", imgW, imgH);
        var sw = ls is { } l && rs is { } r
            ? Hypot(l.X - r.X, l.Y - r.Y)
            : Math.Max(24.0, person.Bbox.W * imgW * 0.55);
        var fw = Math.Max(18.0, spanX > 6.0 ? spanX * 1.45 : sw * 0.45);
        var fh = Math.Max(22.0, fw * 1.25);
        return new Xywhn(pts.Average(p => p.X) / imgW, pts.Average(p => p.Y) / imgH, fw / imgW, fh / imgH);
    }

    public static PosePerson? AssociatePerson(Xywhn cand, IReadOnlyList<PosePerson> persons, double imgW, double imgH)
    {
        if (persons.Count == 0) return null;
        double cx = cand.Cx * imgW, cy = cand.Cy * imgH;
        PosePerson? best = null;
        var bestD = 1e9;
        foreach (var p in persons)
        {
            var anchors = new List<(double X, double Y)>();
            foreach (var nm in new[] { "left_wrist", "right_wrist", "nose", "left_shoulder", "right_shoulder" })
                if (KpPx(p, nm, imgW, imgH) is { } pt) anchors.Add(pt);
            if (anchors.Count == 0) anchors.Add((p.Bbox.Cx * imgW, p.Bbox.Cy * imgH));
            var d = anchors.Min(a => Hypot(cx - a.X, cy - a.Y));
            if (d < bestD) { bestD = d; best = p; }
        }
        return best;
    }

    /// <summary>
    /// Pose person nearest the tracked primary face P01 (nose, else bbox centre, within 25 % of the frame
    /// width); otherwise the largest person in view (v3.1 find_primary_person).
    /// </summary>
    public static PosePerson? FindPrimaryPerson(IReadOnlyList<PosePerson> persons, ScoredBox? primaryFace, double imgW, double imgH)
    {
        if (persons.Count == 0) return null;
        if (primaryFace is { } pb)
        {
            double fcx = 0.5 * (pb.X1 + pb.X2), fcy = 0.5 * (pb.Y1 + pb.Y2);
            double Dist(PosePerson p) => KpPx(p, "nose", imgW, imgH) is { } nose
                ? Hypot(nose.X - fcx, nose.Y - fcy)
                : Hypot(p.Bbox.Cx * imgW - fcx, p.Bbox.Cy * imgH - fcy);
            var best = persons[0];
            var bestD = Dist(best);
            for (var i = 1; i < persons.Count; i++)
            {
                var d = Dist(persons[i]);
                if (d < bestD) { bestD = d; best = persons[i]; }
            }
            if (bestD < 0.25 * imgW) return best;
        }
        var largest = persons[0];
        for (var i = 1; i < persons.Count; i++)
            if (persons[i].Bbox.W * persons[i].Bbox.H > largest.Bbox.W * largest.Bbox.H) largest = persons[i];
        return largest;
    }

    /// <summary>
    /// v3.1 forearm-segment rescue: a small near-square "phone" box sitting on a wrist → elbow strap point
    /// (wrist, 15 % and 30 % toward the elbow) of any person is really a smartwatch.
    /// </summary>
    public static (List<ScoredBox> Mobiles, List<ScoredBox> Watches) RescueWristSmartwatches(
        List<ScoredBox> mobiles, List<ScoredBox> watches, IReadOnlyList<PosePerson> persons, int imgW, int imgH)
    {
        if (mobiles.Count == 0 || persons.Count == 0) return (mobiles, watches);
        var strap = new List<(double X, double Y)>();
        foreach (var p in persons)
        {
            foreach (var (wNm, eNm) in new[] { ("left_wrist", "left_elbow"), ("right_wrist", "right_elbow") })
            {
                if (KpPx(p, wNm, imgW, imgH) is not { } wPt) continue;
                strap.Add(wPt);
                if (KpPx(p, eNm, imgW, imgH) is { } ePt)
                    foreach (var frac in new[] { 0.15, 0.30 })
                        strap.Add((wPt.X + frac * (ePt.X - wPt.X), wPt.Y + frac * (ePt.Y - wPt.Y)));
            }
        }
        if (strap.Count == 0) return (mobiles, watches);

        var keptMobiles = new List<ScoredBox>();
        var outWatches = new List<ScoredBox>(watches);
        foreach (var box in mobiles)
        {
            var bw = Math.Max(1.0, (double)box.X2 - box.X1);
            var bh = Math.Max(1.0, (double)box.Y2 - box.Y1);
            var cx = 0.5 * ((double)box.X1 + box.X2);
            var cy = 0.5 * ((double)box.Y1 + box.Y2);
            var ar = bh / bw;
            var smallSquare = Math.Max(bw, bh) <= 0.10 * imgW && ar >= 0.50 && ar <= 1.75;
            var onStrap = strap.Any(s => Math.Abs(cx - s.X) <= 0.80 * bw && Math.Abs(cy - s.Y) <= 0.80 * bh);
            if (smallSquare && onStrap)
            {
                if (outWatches.All(wb => Iou(box, wb) < 0.30))
                    outWatches.Add(box);
            }
            else
            {
                keptMobiles.Add(box);
            }
        }
        return (keptMobiles, outWatches);
    }

    /// <summary>The 14 body measurements the Stage 3 MLP was trained on (isotropic pixel space).</summary>
    public static float[] Compute14dKinematics(Xywhn cand, IReadOnlyList<Xywhn> faces, IReadOnlyList<PosePerson> persons, double imgW, double imgH)
    {
        imgW = Math.Max(1.0, imgW);
        imgH = Math.Max(1.0, imgH);
        double pxPx = cand.Cx * imgW, pyPx = cand.Cy * imgH, pwPx = cand.W * imgW, phPx = cand.H * imgH;
        var person = AssociatePerson(cand, persons, imgW, imgH);
        var face = FindNearestFace(cand, faces, imgW, imgH) ?? SynthesizeFaceFromPose(person, imgW, imgH);

        double f1, f2, f3, f6;
        if (face is { } fb)
        {
            double fxPx = fb.Cx * imgW, fyPx = fb.Cy * imgH;
            double fwPx = Math.Max(1.0, fb.W * imgW), fhPx = Math.Max(1.0, fb.H * imgH);
            f1 = Math.Clamp((pxPx - fxPx) / fwPx, -5.0, 5.0);
            f2 = Math.Clamp((pyPx - fyPx) / fhPx, -5.0, 5.0);
            f3 = Math.Clamp(Hypot(f1, f2), 0.0, 7.0);
            f6 = Math.Clamp(pwPx * phPx / (fwPx * fhPx), 0.0, 5.0);
        }
        else
        {
            f1 = 0.0; f2 = 0.5; f3 = 0.5; f6 = 0.25;
        }

        var f4 = Math.Clamp(phPx / Math.Max(pwPx, 1.0), 0.1, 6.0);
        var f5 = Math.Clamp(cand.W * cand.H, 0.0, 1.0);
        var f7 = Math.Clamp(cand.Cy, 0.0, 1.0);

        double f8, f9, f10, f11, f12, f13, f14;
        if (person is not null)
        {
            var ls = KpPx(person, "left_shoulder", imgW, imgH);
            var rs = KpPx(person, "right_shoulder", imgW, imgH);
            var le = KpPx(person, "left_elbow", imgW, imgH);
            var re = KpPx(person, "right_elbow", imgW, imgH);
            var lw = KpPx(person, "left_wrist", imgW, imgH);
            var rw = KpPx(person, "right_wrist", imgW, imgH);
            var nose = KpPx(person, "nose", imgW, imgH);

            (double X, double Y) sMid;
            double ds;
            if (ls is { } l && rs is { } r)
            {
                sMid = (0.5 * (l.X + r.X), 0.5 * (l.Y + r.Y));
                ds = Math.Max(16.0, Hypot(l.X - r.X, l.Y - r.Y));
            }
            else if (ls is not null || rs is not null)
            {
                sMid = (ls ?? rs)!.Value;
                ds = Math.Max(20.0, person.Bbox.W * imgW * 0.55);
            }
            else
            {
                sMid = (person.Bbox.Cx * imgW, (person.Bbox.Cy - 0.12 * person.Bbox.H) * imgH);
                ds = Math.Max(20.0, person.Bbox.W * imgW * 0.55);
            }

            var wrists = new List<(double D, (double X, double Y) W, (double X, double Y)? E)>();
            if (lw is { } lwv) wrists.Add((Hypot(lwv.X - pxPx, lwv.Y - pyPx), lwv, le));
            if (rw is { } rwv) wrists.Add((Hypot(rwv.X - pxPx, rwv.Y - pyPx), rwv, re));
            wrists.Sort((a, b) => a.D.CompareTo(b.D));

            if (wrists.Count > 0)
            {
                var (dNear, wAct, eAct) = wrists[0];
                f8 = Math.Clamp(dNear / ds, 0.0, 5.0);
                f9 = Math.Clamp((sMid.Y - wAct.Y) / ds, -3.0, 3.0);
                f10 = Math.Clamp(wrists.Count > 1 ? wrists[1].D / ds : 2.5, 0.0, 5.0);
                f13 = Math.Clamp(eAct is { } e ? (e.Y - wAct.Y) / ds : 0.0, -3.0, 3.0);
            }
            else
            {
                f8 = 2.0; f9 = 0.0; f10 = 2.5; f13 = 0.0;
            }
            f11 = JointAngleNorm(ls, le, lw);
            f12 = JointAngleNorm(rs, re, rw);
            f14 = Math.Clamp(nose is { } n ? (n.Y - sMid.Y) / ds : -0.45, -2.0, 2.0);
        }
        else
        {
            f8 = 2.0; f9 = 0.0; f10 = 2.5; f11 = 0.5; f12 = 0.5; f13 = 0.0; f14 = -0.45;
        }

        var vec = new[] { f1, f2, f3, f4, f5, f6, f7, f8, f9, f10, f11, f12, f13, f14 };
        var outVec = new float[14];
        for (var i = 0; i < 14; i++)
        {
            var v = vec[i];
            outVec[i] = double.IsNaN(v) ? 0f : double.IsPositiveInfinity(v) ? 5f : double.IsNegativeInfinity(v) ? -5f : (float)v;
        }
        return outVec;
    }

    public static double Hypot(double x, double y) => Math.Sqrt(x * x + y * y);
}
