using OpenCvSharp;

namespace client.Services.ScreenGuard;

/// <summary>Wristwatch / earbuds gate state for the overlay (v3.1 recorder.py).</summary>
public readonly record struct SgGadgetHud(bool WatchActive, int WatchPos, int WatchOn, bool WatchEnabled,
    bool EarbudsActive, int EarbudsPos, int EarbudsOn, bool EarbudsEnabled, bool WristZoom, double WatchConf)
{
    public static SgGadgetHud None => new(false, 0, 2, true, false, 0, 3, true, true, 0.20);
}

/// <summary>
/// Port of recorder.py: draws the HUD / face / phone / pose overlay, writes the optional full
/// session video, 15-frame pre/post alert clips, and rate-limited alert snapshots.
/// </summary>
public sealed class SgRecorder : IDisposable
{
    private readonly SgSessionTracker _session;
    private readonly double _recordFps;
    private readonly int _postRollFrames;
    private readonly double _snapshotCooldownS;
    private readonly int _jpegQuality;
    private readonly Queue<Mat> _frameBuffer = new();
    private readonly int _preRoll;
    private VideoWriter? _sessionWriter;
    private VideoWriter? _clipWriter;
    private int _clipPostRem;
    private DateTime _lastSnapUtc = DateTime.MinValue;

    public SgRecorder(SgSessionTracker session, ScreenGuardOptions opt)
    {
        _session = session;
        RecordSession = opt.RecordSession;
        SaveAlerts = opt.SaveSnapshots;
        SaveClips = opt.SaveClips;
        _recordFps = opt.RecordFps;
        _preRoll = Math.Max(1, opt.PreRollFrames);
        _postRollFrames = opt.PostRollFrames;
        _snapshotCooldownS = opt.SnapshotCooldownSec;
        _jpegQuality = opt.SnapshotJpegQuality;
    }

    public bool RecordSession { get; set; }
    public bool SaveAlerts { get; set; }
    public bool SaveClips { get; set; }
    public string? SessionVideoName { get; private set; }
    public string? ActiveClipName { get; private set; }

    private VideoWriter? OpenWriter(string pathNoExt, int w, int h, out string? fileName)
    {
        foreach (var (codec, suffix) in new[] { ("mp4v", ".mp4"), ("XVID", ".avi"), ("MJPG", ".avi") })
        {
            var path = pathNoExt + suffix;
            var vw = new VideoWriter(path, FourCC.FromString(codec), _recordFps, new Size(w, h));
            if (vw.IsOpened())
            {
                fileName = Path.GetFileName(path);
                return vw;
            }
            vw.Dispose();
        }
        fileName = null;
        return null;
    }

    /// <param name="phoneAlert">
    /// The alert comes from "any phone in view" (strict mode): fire the CAPTURE_ALERT (snapshot + lock)
    /// even though the "pointed at the screen" score is below the threshold.
    /// </param>
    public (string? Snapshot, string? Clip) Step(Mat annotated, bool alertActive, double frameMaxProb,
        double alertThresh, string activePid, double activeFrontS, bool phoneAlert = false)
    {
        int w = annotated.Cols, h = annotated.Rows;
        if (RecordSession)
        {
            if (_sessionWriter is null)
            {
                _sessionWriter = OpenWriter(Path.Combine(_session.SessionDir, "session_recording"), w, h, out var n);
                SessionVideoName ??= n;
            }
            _sessionWriter?.Write(annotated);
        }
        else if (_sessionWriter is not null)
        {
            _sessionWriter.Release();
            _sessionWriter.Dispose();
            _sessionWriter = null;
        }

        _frameBuffer.Enqueue(annotated.Clone());
        while (_frameBuffer.Count > _preRoll) _frameBuffer.Dequeue().Dispose();

        if (SaveClips)
        {
            if (alertActive)
            {
                if (_clipWriter is null)
                {
                    var stem = $"alert_clip_{activePid}_front{SgGeometry.FmtHms(activeFrontS)}_{DateTime.Now:HHmmss}";
                    _clipWriter = OpenWriter(Path.Combine(_session.ClipsDir, stem), w, h, out var clipName);
                    ActiveClipName = clipName;
                    if (_clipWriter is not null)
                        foreach (var bf in _frameBuffer) _clipWriter.Write(bf);
                }
                else
                {
                    _clipWriter.Write(annotated);
                }
                _clipPostRem = _postRollFrames;
            }
            else if (_clipWriter is not null)
            {
                if (_clipPostRem > 0)
                {
                    _clipWriter.Write(annotated);
                    _clipPostRem--;
                }
                else
                {
                    CloseClip();
                }
            }
        }

        string? snap = null;
        if (alertActive && SaveAlerts && (frameMaxProb >= alertThresh || phoneAlert) &&
            (DateTime.UtcNow - _lastSnapUtc).TotalSeconds >= _snapshotCooldownS)
        {
            _lastSnapUtc = DateTime.UtcNow;
            snap = $"alert_{activePid}_front{SgGeometry.FmtHms(activeFrontS)}_{DateTime.Now:HHmmss}_p{frameMaxProb:0.00}.jpg";
            byte[]? jpeg = null;
            try
            {
                Cv2.ImEncode(".jpg", annotated, out jpeg, new ImageEncodingParam(ImwriteFlags.JpegQuality, _jpegQuality));
                File.WriteAllBytes(Path.Combine(_session.AlertsDir, snap), jpeg);
            }
            catch
            {
                // disk full / locked — the alert event is still logged and synced
            }
            _session.LogAlert(activePid, activeFrontS, frameMaxProb, snap, ActiveClipName, jpeg);
        }
        return (snap, ActiveClipName);
    }

    private void CloseClip()
    {
        _clipWriter?.Release();
        _clipWriter?.Dispose();
        _clipWriter = null;
        ActiveClipName = null;
    }

    public void Dispose()
    {
        _sessionWriter?.Release();
        _sessionWriter?.Dispose();
        _sessionWriter = null;
        CloseClip();
        while (_frameBuffer.Count > 0) _frameBuffer.Dequeue().Dispose();
    }

    // ───────────────────────── overlay ─────────────────────────

    private static Point P(double x, double y) => new((int)x, (int)y);

    public static void RenderAnnotations(Mat frame, List<TrackedFace> faces, CaptureResult det, SgSessionTracker session,
        string activePid, double activeFrontS, bool alertActive, int posStreak, int streakOn, double fps,
        double alertThresh, bool showPose, bool recordSession, SgGadgetHud gadgets)
    {
        int w = frame.Cols, h = frame.Rows;
        if (showPose) DrawPose(frame, det, w, h);

        foreach (var tr in faces)
        {
            var col = tr.IsPrimary ? new Scalar(255, 190, 40) : new Scalar(140, 150, 170);
            // Estimated distance from the webcam (face lock scale) so the detection area can be checked live.
            var dist = $" ~{SgDistance.FaceFracToCm(tr.HFrac):0}cm";
            var tag = tr.IsPrimary
                ? $"{tr.Pid}{dist} | {SgGeometry.FmtHms(tr.FrontS)}"
                : "OTHER" + dist + (tr.Sim is { } s ? $" (sim={s:0.00})" : "");
            Cv2.Rectangle(frame, P(tr.Box.X1, tr.Box.Y1), P(tr.Box.X2, tr.Box.Y2), col, tr.IsPrimary ? 3 : 1);
            Cv2.PutText(frame, tag, P(tr.Box.X1, Math.Max(56, tr.Box.Y1 - 8)), HersheyFonts.HersheySimplex,
                tr.IsPrimary ? 0.56 : 0.46, col, tr.IsPrimary ? 2 : 1);
        }

        for (var i = 0; i < det.Mobiles.Count; i++)
        {
            var b = det.Mobiles[i];
            var o = det.Outcomes[i];
            Scalar col;
            string lbl;
            if (o.Status == "PHONE")
            {
                // v3.1 merged phone class: red while the alert is on, orange while the streak builds.
                col = alertActive ? new Scalar(40, 40, 245) : new Scalar(0, 180, 255);
                lbl = $"PHONE {o.P:0.00} ({Math.Min(posStreak, streakOn)}/{streakOn})";
            }
            else if (o.Status == "ACTIVE")
            {
                col = alertActive ? new Scalar(40, 40, 245) : new Scalar(0, 180, 255);
                lbl = $"PHONE CAPTURE {o.P:0.00} ({Math.Min(posStreak, streakOn)}/{streakOn})";
            }
            else if (o.Status == "PASSIVE")
            {
                col = new Scalar(70, 210, 95);
                lbl = $"PHONE PASSIVE {o.P:0.00}";
            }
            else
            {
                col = new Scalar(180, 210, 90);
                lbl = o.Tag;
            }
            Cv2.Rectangle(frame, P(b.X1, b.Y1), P(b.X2, b.Y2), col, 3);
            Cv2.PutText(frame, lbl, P(b.X1, Math.Max(56, b.Y1 - 8)), HersheyFonts.HersheySimplex, 0.56, col, 2);
        }

        // Wristwatch (cyan) and earbuds (magenta), like v3.1 recorder.py.
        foreach (var b in det.Watches)
        {
            var col = gadgets.WatchActive ? new Scalar(255, 220, 0) : new Scalar(180, 190, 80);
            var lbl = gadgets.WatchEnabled
                ? $"WATCH {b.Conf:0.00} ({Math.Min(gadgets.WatchPos, gadgets.WatchOn)}/{gadgets.WatchOn})"
                : $"WATCH {b.Conf:0.00} [MUTED]";
            Cv2.Rectangle(frame, P(b.X1, b.Y1), P(b.X2, b.Y2), col, gadgets.WatchActive ? 3 : 2);
            Cv2.PutText(frame, lbl, P(b.X1, Math.Max(56, b.Y1 - 8)), HersheyFonts.HersheySimplex, 0.54, col, 2);
        }
        foreach (var b in det.Earbuds)
        {
            var col = gadgets.EarbudsActive ? new Scalar(230, 50, 240) : new Scalar(190, 120, 200);
            var lbl = gadgets.EarbudsEnabled
                ? $"EARBUDS {b.Conf:0.00} ({Math.Min(gadgets.EarbudsPos, gadgets.EarbudsOn)}/{gadgets.EarbudsOn})"
                : $"EARBUDS {b.Conf:0.00} [MUTED]";
            Cv2.Rectangle(frame, P(b.X1, b.Y1), P(b.X2, b.Y2), col, gadgets.EarbudsActive ? 3 : 2);
            Cv2.PutText(frame, lbl, P(b.X1, Math.Max(56, b.Y1 - 8)), HersheyFonts.HersheySimplex, 0.54, col, 2);
        }

        var active = new List<string>();
        if (alertActive) active.Add("PHONE");
        if (gadgets.WatchActive) active.Add("WATCH");
        if (gadgets.EarbudsActive) active.Add("EARBUDS");
        var banner = alertActive ? new Scalar(25, 25, 185)
            : gadgets.WatchActive || gadgets.EarbudsActive ? new Scalar(150, 40, 140)
            : session.State == "PRESENT" ? new Scalar(35, 95, 45) : new Scalar(60, 65, 85);
        var stateTxt = active.Count > 0 ? $"ALERT: {string.Join("+", active)}!" : session.State;
        var hud = $"{stateTxt} | {activePid} Front:{SgGeometry.FmtHms(activeFrontS)} | " +
                  $"Pres:{SgGeometry.FmtHms(session.PresentTotalS)} Abs:{SgGeometry.FmtHms(session.AbsentTotalS)} | " +
                  $"{fps:0.0}fps {det.ImgSz} tau={alertThresh:0.00} w={gadgets.WatchConf:0.00} | " +
                  $"[W]{(gadgets.WatchEnabled ? "ON" : "OFF")} [Z]{(gadgets.WristZoom ? "ZM" : "NO")} " +
                  $"[B]{(gadgets.EarbudsEnabled ? "ON" : "OFF")} [V]{(recordSession ? "REC" : "OFF")}";
        Cv2.Rectangle(frame, new Point(0, 0), new Point(w, 38), banner, -1);
        Cv2.PutText(frame, hud, new Point(8, 25), HersheyFonts.HersheySimplex, w < 900 ? 0.32 : 0.43,
            new Scalar(245, 248, 255), 1, LineTypes.AntiAlias);
    }

    /// <summary>Top banner with one message (ScreenGuard not analysing yet / paused).</summary>
    public static void DrawStatusBanner(Mat frame, string text, Scalar color)
    {
        Cv2.Rectangle(frame, new Point(0, 0), new Point(frame.Cols, 38), color, -1);
        Cv2.PutText(frame, text, new Point(8, 25), HersheyFonts.HersheySimplex, 0.5, new Scalar(245, 248, 255), 1, LineTypes.AntiAlias);
    }

    private static void DrawPose(Mat frame, CaptureResult det, int w, int h)
    {
        foreach (var p in det.Persons)
        {
            foreach (var (a, b) in SgGeometry.SkeletonLinks)
            {
                if (SgGeometry.KpPx(p, a, w, h) is { } pa && SgGeometry.KpPx(p, b, w, h) is { } pb)
                    Cv2.Line(frame, P(pa.X, pa.Y), P(pb.X, pb.Y), new Scalar(230, 210, 60), 2, LineTypes.AntiAlias);
            }
            foreach (var (name, kp) in p.Kps)
            {
                var wrist = name.Contains("wrist");
                Cv2.Circle(frame, P(kp.X * w, kp.Y * h), wrist ? 6 : 4,
                    wrist ? new Scalar(255, 80, 240) : new Scalar(60, 240, 230), -1, LineTypes.AntiAlias);
            }
        }

        foreach (var (idx, _) in det.KinDebug)
        {
            var box = det.Mobiles[idx];
            var person = SgGeometry.AssociatePerson(SgGeometry.ToXywhn(box, w, h), det.Persons, w, h);
            if (person is null) continue;
            var pc = (X: 0.5 * (box.X1 + box.X2), Y: 0.5 * (box.Y1 + box.Y2));
            var wrists = new[] { "left_wrist", "right_wrist" }
                .Select(n => SgGeometry.KpPx(person, n, w, h)).Where(x => x is not null).Select(x => x!.Value).ToList();
            if (wrists.Count == 0) continue;
            var wAct = wrists.MinBy(pt => SgGeometry.Hypot(pt.X - pc.X, pt.Y - pc.Y));
            Cv2.Line(frame, P(wAct.X, wAct.Y), P(pc.X, pc.Y), new Scalar(255, 80, 240), 2, LineTypes.AntiAlias);
        }

        if (det.KinDebug.Count == 0) return;
        var top = det.KinDebug.MaxBy(kv => kv.Value.P);
        var (pVal, kv) = top.Value;
        var lines = new[]
        {
            $"MLP 14-D Inputs (p={pVal:0.00}):",
            $"  face_d={kv[2]:0.00}  ar_px={kv[3]:0.00}  y_pos={kv[6]:0.00}",
            $"  wrist_d={kv[7]:0.00}  elev={kv[8]:+0.00;-0.00}  aim={kv[12]:+0.00;-0.00}",
            $"  elbow_L={kv[10]:0.00}  elbow_R={kv[11]:0.00}  pitch={kv[13]:+0.00;-0.00}",
        };
        int px0 = 10, py0 = Math.Max(44, h - 102), pwBox = 370, phBox = 92;
        using (var ov = frame.Clone())
        {
            Cv2.Rectangle(ov, new Point(px0, py0), new Point(px0 + pwBox, py0 + phBox), new Scalar(18, 22, 30), -1);
            Cv2.AddWeighted(ov, 0.72, frame, 0.28, 0, frame);
        }
        for (var li = 0; li < lines.Length; li++)
            Cv2.PutText(frame, lines[li], new Point(px0 + 8, py0 + 20 + li * 21), HersheyFonts.HersheySimplex, 0.48,
                new Scalar(220, 245, 255), 1, LineTypes.AntiAlias);
    }
}
