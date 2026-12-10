using Microsoft.ML.OnnxRuntime;
using System.Text.Json.Nodes;
using client.Configuration;
using OpenCvSharp;

namespace client.Services.ScreenGuard;

/// <summary>
/// Headless check of the ScreenGuard flow on still images (no camera, no server):
///   client.exe --screenguard-analyze &lt;modelsDir&gt; &lt;out.jsonl&gt; &lt;image&gt; [image …]
/// Each image is one frame (0.5 s apart). Writes one JSON line per frame (status + "detections":
/// faces, phones with their mouse / Stage 2 / Stage 3 outcome, wristwatches, earbuds) and keeps the
/// session folder (events incl. WRISTWATCH_ALERT / EARBUDS_ALERT, CSV, summary, alerts) next to the
/// output file — used to compare with the Python v3.1 handover (ALPHA_SCREENGUARD_CLI_PARITY=1).
/// </summary>
public static class ScreenGuardCli
{
    /// <summary>
    /// --screenguard-identity &lt;faceModelsDir with det_10g + w600k_r50&gt; &lt;sgModelsDir&gt; &lt;image&gt; [image …]
    /// For each photo: face code from the face lock pipeline (SCRFD + w600k) vs ScreenGuard's
    /// (YuNet + w600k). Prints same-photo cosine and every cross-photo cosine for both pipelines.
    /// </summary>
    public static int RunIdentity(string[] args)
    {
        var i = Array.IndexOf(args, "--screenguard-identity");
        var faceModels = args[i + 1];
        var sgModels = args[i + 2];
        var images = args.Skip(i + 3).ToList();
        var root = Path.Combine(Path.GetTempPath(), "sg_identity_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "models"));
        foreach (var f in new[] { "det_10g.onnx", "w600k_r50.onnx" })
            File.Copy(Path.Combine(faceModels, f), Path.Combine(root, "models", f), true);
        client.Services.FaceVerify.FacePaths.RootDirectoryOverride = root;

        using var lockEngine = new client.Services.FaceVerify.FaceRecognitionEngine();
        _ = sgModels; // kept for the old argument order
        using var opts = new Microsoft.ML.OnnxRuntime.SessionOptions { IntraOpNumThreads = 4 };
        using var sg = new SgFaceIdentity(Path.Combine(root, "models", "det_10g.onnx"),
            Path.Combine(root, "models", "w600k_r50.onnx"), 0.5f, opts);

        var lockVecs = new List<float[]?>();
        var sgVecs = new List<float[]?>();
        foreach (var img in images)
        {
            var a = lockEngine.EmbedImageFile(img);
            using var bgr = Cv2.ImRead(img, ImreadModes.Color);
            var faces = sg.Detect(bgr);
            var best = faces.OrderByDescending(f => f.Box.Width * f.Box.Height).FirstOrDefault();
            var b = best is null ? null : sg.Embed(bgr, best.Row);
            lockVecs.Add(a);
            sgVecs.Add(b);
            Console.WriteLine($"{Path.GetFileName(img)}: lock={(a is null ? "no face" : "ok")} screenguard={(b is null ? "no face" : "ok")} same-photo cosine={SgFaceIdentity.CosineSim(a, b):0.000}");
        }
        for (var x = 0; x < images.Count; x++)
        for (var y = x + 1; y < images.Count; y++)
            Console.WriteLine($"photo {x} vs {y}: lock-vs-lock={SgFaceIdentity.CosineSim(lockVecs[x], lockVecs[y]):0.000}  screenguard-vs-lock={SgFaceIdentity.CosineSim(sgVecs[x], lockVecs[y]):0.000}");
        try { Directory.Delete(root, true); } catch { }
        return 0;
    }

    /// <summary>
    /// --screenguard-facebench &lt;faceModelsDir with det_10g + w600k_r50&gt; &lt;threads&gt; [yunet.onnx|-] &lt;image&gt; [image …]
    /// Speed of ScreenGuard's face check on this PC: SCRFD det_10g at 640 / 480 / 320, w600k_r50 face
    /// code, and (when a yunet.onnx path is given) the old YuNet detector for comparison.
    /// </summary>
    public static int RunFaceBench(string[] args)
    {
        var i = Array.IndexOf(args, "--screenguard-facebench");
        if (i < 0 || args.Length < i + 5)
        {
            Console.Error.WriteLine("usage: --screenguard-facebench <faceModelsDir> <threads> <yunet.onnx|-> <image> [image ...]");
            return 2;
        }
        var dir = args[i + 1];
        var threads = int.TryParse(args[i + 2], out var t) && t > 0 ? t : Math.Max(1, Environment.ProcessorCount / 2);
        var yunetPath = args[i + 3];
        var images = args.Skip(i + 4).Select(p => Cv2.ImRead(p, ImreadModes.Color)).Where(m => !m.Empty()).ToList();
        if (images.Count == 0) { Console.Error.WriteLine("no readable images"); return 2; }
        Cv2.SetNumThreads(1);
        using var opts = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            IntraOpNumThreads = threads, InterOpNumThreads = 1,
            GraphOptimizationLevel = Microsoft.ML.OnnxRuntime.GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        opts.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        Console.WriteLine($"CPU threads: {threads} of {Environment.ProcessorCount} | frames: {images.Count} (each run 20x)");

        double Time(Action a, int n = 20)
        {
            a(); // warm-up
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (var k = 0; k < n; k++) a();
            return sw.Elapsed.TotalMilliseconds / n;
        }

        using var det = new client.Services.FaceVerify.ScrfdDetector(Path.Combine(dir, "det_10g.onnx"), opts);
        using var rec = new client.Services.FaceVerify.ArcFaceRecognizer(Path.Combine(dir, "w600k_r50.onnx"), opts);
        foreach (var size in new[] { 640, 480, 320 })
        {
            var faces = 0;
            var ms = images.Average(img => Time(() => faces = det.Detect(img, 0.5f, size).Count));
            Console.WriteLine($"SCRFD det_10g @{size}: {ms,7:0.0} ms/frame  (faces in last image: {faces})");
        }
        var embedMs = images.Average(img =>
        {
            var f = det.Detect(img, 0.5f).OrderByDescending(d => (d.X2 - d.X1) * (d.Y2 - d.Y1)).FirstOrDefault();
            return f is null ? double.NaN : Time(() => rec.Embed(img, f.Kps));
        });
        Console.WriteLine($"w600k_r50 face code:  {embedMs,7:0.0} ms/face");

        // Same models on the graphics card (what the tracker now uses), + how close the face codes are to the CPU's.
        using var gdet = client.Services.FaceVerify.ScrfdDetector.CreateAccelerated(Path.Combine(dir, "det_10g.onnx"), opts);
        using var grec = client.Services.FaceVerify.ArcFaceRecognizer.CreateAccelerated(Path.Combine(dir, "w600k_r50.onnx"), opts);
        Console.WriteLine($"-- accelerated: det on {gdet.Device}, rec on {grec.Device}");
        foreach (var size in new[] { 640, 320 })
        {
            var faces = 0;
            var ms = images.Average(img => Time(() => faces = gdet.Detect(img, 0.5f, size).Count));
            Console.WriteLine($"SCRFD det_10g @{size}: {ms,7:0.0} ms/frame  (faces in last image: {faces})");
        }
        var gEmbedMs = images.Average(img =>
        {
            var f = gdet.Detect(img, 0.5f).OrderByDescending(d => (d.X2 - d.X1) * (d.Y2 - d.Y1)).FirstOrDefault();
            return f is null ? double.NaN : Time(() => grec.Embed(img, f.Kps));
        });
        Console.WriteLine($"w600k_r50 face code:  {gEmbedMs,7:0.0} ms/face");
        foreach (var img in images)
        {
            var f = det.Detect(img, 0.5f).OrderByDescending(d => (d.X2 - d.X1) * (d.Y2 - d.Y1)).FirstOrDefault();
            if (f is null) continue;
            Console.WriteLine($"   face code card vs CPU cosine: {SgFaceIdentity.CosineSim(rec.Embed(img, f.Kps), grec.Embed(img, f.Kps)):0.00000}");
        }

        if (yunetPath != "-" && File.Exists(yunetPath))
        {
            var size = new Size(640, 360);
            using var yn = FaceDetectorYN.Create(yunetPath, "", size, 0.6f, 0.3f, 5000);
            var ms = images.Average(img => Time(() =>
            {
                using var small = new Mat();
                Cv2.Resize(img, small, size);
                using var o = new Mat();
                yn.Detect(small, o);
            }));
            Console.WriteLine($"YuNet (old) @640x360: {ms,7:0.0} ms/frame");
        }
        foreach (var m in images) m.Dispose();
        return 0;
    }

    /// <summary>
    /// --accel-probe &lt;dir with the .onnx models&gt; [runs]
    /// For every model: time per run on CPU, DirectML graphics card (DXGI 0) and DirectML NPU
    /// (device_filter=npu, strict: no CPU fallback). Shows which models the NPU can run and how fast.
    /// </summary>
    public static int RunAccelProbe(string[] args)
    {
        var i = Array.IndexOf(args, "--accel-probe");
        if (i < 0 || args.Length < i + 2) { Console.Error.WriteLine("usage: --accel-probe <modelsDir> [runs]"); return 2; }
        var dir = args[i + 1];
        var runs = args.Length > i + 2 && int.TryParse(args[i + 2], out var r) && r > 0 ? r : 10;
        client.Services.FaceVerify.OrtNativeBootstrap.EnsureWindows();
        var models = new[] { "det_10g.onnx", "w600k_r50.onnx", "detector_model.onnx", "pose_model.onnx", "mouse_model.onnx", "fusion_model.onnx" }
            .Select(n => Path.Combine(dir, n)).Where(File.Exists).ToList();
        var targets = new (string Name, Func<SessionOptions> Make)[]
        {
            ("CPU (4 threads)", () =>
            {
                var o = new SessionOptions { IntraOpNumThreads = 4, InterOpNumThreads = 1, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
                o.AppendExecutionProvider_CPU();
                return o;
            }),
            ("GPU (DirectML adapter 0)", () => client.Services.FaceVerify.OrtAccel.DirectMlOptions(gpuIndex: 0, npu: false, strict: true)),
            ("NPU (DirectML device_filter=npu)", () => client.Services.FaceVerify.OrtAccel.DirectMlOptions(gpuIndex: 0, npu: true, strict: true)),
        };
        foreach (var model in models)
        {
            Console.WriteLine($"== {Path.GetFileName(model)}");
            foreach (var (name, make) in targets)
            {
                SessionOptions? o = null;
                try
                {
                    o = make();
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    using var s = new InferenceSession(model, o);
                    var loadMs = sw.ElapsedMilliseconds;
                    var inputs = client.Services.FaceVerify.OrtAccel.DummyInputs(s);
                    using (s.Run(inputs)) { } // warm-up
                    sw.Restart();
                    for (var k = 0; k < runs; k++) using (s.Run(inputs)) { }
                    Console.WriteLine($"   {name,-34} {sw.Elapsed.TotalMilliseconds / runs,8:0.0} ms/run   (load {loadMs} ms)");
                }
                catch (Exception ex)
                {
                    var msg = ex.Message.Replace('\n', ' ');
                    Console.WriteLine($"   {name,-34} FAILED: {msg.Substring(0, Math.Min(220, msg.Length))}");
                }
                finally { o?.Dispose(); }
            }
        }
        return 0;
    }

    public static int Run(string[] args)
    {
        var i = Array.IndexOf(args, "--screenguard-analyze");
        if (i < 0 || args.Length < i + 4)
        {
            Console.Error.WriteLine("usage: --screenguard-analyze <modelsDir> <out.jsonl> <image> [image ...]");
            return 2;
        }
        var modelsDir = args[i + 1];
        var outPath = Path.GetFullPath(args[i + 2]);
        var images = args.Skip(i + 3).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();

        var cfg = AppConfig.FromEnv();
        // ALPHA_SCREENGUARD_CLI_REALTIME=1: like the tracker (background phone check, real clock, a frame every
        // ALPHA_SCREENGUARD_CLI_FRAME_SEC) to measure how long alerts take; prints the time of every event.
        var realtime = Environment.GetEnvironmentVariable("ALPHA_SCREENGUARD_CLI_REALTIME") == "1";
        var opt = ScreenGuardOptions.FromConfig(cfg) with { AsyncCapture = realtime && Environment.GetEnvironmentVariable("ALPHA_SCREENGUARD_CLI_ASYNC") != "0" };
        // ALPHA_SCREENGUARD_CLI_PARITY=1: exact screenguard_v3_handover config.yaml detection settings, no
        // detection area (Python has none), CPU only — for a side-by-side check with detector.py. Set in
        // code because the .env loaded above overwrites the process environment.
        if (Environment.GetEnvironmentVariable("ALPHA_SCREENGUARD_CLI_PARITY") == "1")
        {
            Environment.SetEnvironmentVariable("ALPHA_SCREENGUARD_GPU", "false");
            opt = opt with
            {
                Stage1MinConf = 0.10, FaceConf = 0.28, PhoneConf = 0.28, WatchConf = 0.20, EarbudsConf = 0.25,
                PoseKptConf = 0.25, MouseVeto = true, MouseVetoConf = 0.25, WristZoom = true, WristZoomConf = 0.25,
                Threshold = 0.50, MinDistanceCm = 0, MaxDistanceCm = 0, ShowPoseOverlay = true,
                WatchEnabled = true, EarbudsEnabled = true, MotionThreshold = 0,
            };
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var sessionDir = Path.Combine(Path.GetDirectoryName(outPath)!, "cs_session");
        if (Directory.Exists(sessionDir)) Directory.Delete(sessionDir, true);

        var events = new List<JsonNode>();
        using var engine = new SgEngine(SgModelSet.FromDir(modelsDir), opt, sessionDir, Guid.NewGuid().ToString(),
            ev =>
            {
                events.Add(ev.Payload.DeepClone());
                if (realtime) Console.WriteLine($"EVENT {clock.Elapsed.TotalSeconds:0.0}s {ev.Event} {ev.Payload["reason"]}");
            });
        using var writer = new StreamWriter(outPath);
        // ALPHA_SCREENGUARD_CLI_FRAME_SEC: simulated seconds between frames (default 0.5).
        var step = double.TryParse(Environment.GetEnvironmentVariable("ALPHA_SCREENGUARD_CLI_FRAME_SEC"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var st) ? st : 0.5;
        var mono = 0.0;
        foreach (var img in images)
        {
            using var frame = Cv2.ImRead(img, ImreadModes.Color);
            if (frame.Empty())
            {
                Console.Error.WriteLine($"cannot read {img}");
                continue;
            }
            mono += step;
            if (realtime) Console.WriteLine($"FRAME {clock.Elapsed.TotalSeconds:0.0}s {Path.GetFileName(img)}");
            var (annotated, status) = realtime ? engine.ProcessFrame(frame) : engine.ProcessFrame(frame, mono);
            if (realtime) Thread.Sleep(TimeSpan.FromSeconds(step));
            using (annotated)
                Cv2.ImWrite(Path.Combine(sessionDir, Path.GetFileNameWithoutExtension(img) + "_annotated.jpg"), annotated);
            status["image"] = Path.GetFileName(img);
            writer.WriteLine(status.ToJsonString());
            Console.WriteLine(status.ToJsonString());
        }
        var summary = engine.Close();
        File.WriteAllText(Path.Combine(sessionDir, "events_seen.json"), new JsonArray(events.ToArray()).ToJsonString());
        Console.WriteLine("SUMMARY " + summary?.ToJsonString());
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        Console.WriteLine($"CPU_SECONDS {proc.TotalProcessorTime.TotalSeconds:0.0} STATS {engine.Stats().ToJsonString()}");
        return 0;
    }
}
