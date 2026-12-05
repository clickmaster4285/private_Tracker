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
        var set = SgModelSet.FromDir(sgModels);
        using var opts = new Microsoft.ML.OnnxRuntime.SessionOptions { IntraOpNumThreads = 4 };
        using var sg = new SgFaceIdentity(set.YuNet, set.SFace, new Size(640, 360), 0.6f, opts,
            Path.Combine(root, "models", "w600k_r50.onnx"));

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
