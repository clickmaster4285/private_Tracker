using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using client.Configuration;
using client.Core;
using OpenCvSharp;

namespace client.Services.VisionHost;

/// <summary>
/// <c>client.exe --vision-host --parent=&lt;service pid&gt;</c>: started by the DLP service as
/// LocalSystem in Session 0 at boot (pilot: <c>ALPHA_VISION_HOST</c>). It opens the webcam ONCE and
/// keeps it for as long as the PC runs, publishing every frame on the machine-wide channel
/// (<see cref="WebcamSharedMemory.GlobalMapName"/>). The Face Gate, the employee's tracker and the
/// face lock read that picture instead of opening the camera, so nothing re-opens the camera when
/// the gate signs the employee in (stage A of the "0-second sign-in" redesign).
///
/// Status for diagnostics: <c>%ProgramData%\AlphaAITracker\dlp\vision_host.json</c> + <c>vision-host.log</c>.
/// Exits when the service (parent) exits; the service restarts it.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class VisionHostRunner
{
    private static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppInfo.DataFolderName);
    private static string LogPath => Path.Combine(DataDir, "vision-host.log");
    private static string StatusPath => Path.Combine(DataDir, "dlp", "vision_host.json");

    private sealed record Status(string State, string Camera, int Width, int Height, int Fps,
        long Frames, string Error, int Pid, string Account, int Session, DateTime At,
        string SgState, string SgEmployee, string SgUser, string SgDevice, string SgError);

    private static readonly object FrameGate = new();
    private static Mat? _latest;
    private static VisionScreenGuard? _sg;

    /// <summary>A copy of the newest camera frame (caller disposes), for ScreenGuard.</summary>
    private static Mat? LatestFrame()
    {
        lock (FrameGate) return _latest?.Clone();
    }

    public static int Run(int parentPid)
    {
        if (!OperatingSystem.IsWindows()) return 1;
        var cfg = AppConfig.FromEnv();
        var fps = Math.Clamp(cfg.WebcamFps, 5, 30);
        var delayMs = Math.Max(20, 1000 / fps);
        var account = Environment.UserName;
        var session = Process.GetCurrentProcess().SessionId;
        Log($"start pid={Environment.ProcessId} account={account} session={session} parent={parentPid} fps={fps}");

        WebcamSharedMemoryWriter? writer = null;
        try
        {
            writer = new WebcamSharedMemoryWriter(global: true);
            if (!writer.IsReady) { Log("could not create the machine-wide frame channel"); WriteStatus("failed", "", 0, 0, fps, 0, "frame channel", account, session); return 2; }
        }
        catch (Exception ex) { Log("frame channel: " + ex.Message); return 2; }
        // Tell the Face Gate / face lock at once that the camera is coming from here: they start in the
        // same second after an update / restart, and without a fresh status they opened the camera
        // themselves (two owners → their picture stayed black).
        WriteStatus("starting", "", 0, 0, fps, 0, "", account, session);

        // ScreenGuard: models loaded once now, analysis whenever an employee is at the console.
        try { client.Services.FaceVerify.OrtNativeBootstrap.EnsureWindows(); }
        catch (Exception ex) { Log("ONNX runtime: " + ex.Message); }
        _sg = new VisionScreenGuard(cfg, LatestFrame, Log);
        var sgThread = new Thread(() => _sg.Run(() => ParentAlive(parentPid)))
        {
            IsBackground = true,
            Name = "vision-screenguard",
            Priority = ThreadPriority.BelowNormal,
        };
        sgThread.Start();

        long frames = 0;
        var openFails = 0;
        var readFails = 0;
        var lastStatus = 0L;
        string lastError = "";
        VideoCapture? cam = null;
        using var frame = new Mat();
        try
        {
            while (ParentAlive(parentPid))
            {
                if (cam == null || !cam.IsOpened())
                {
                    cam?.Dispose();
                    cam = Open(cfg, out lastError);
                    if (cam == null)
                    {
                        openFails++;
                        if (openFails == 1 || openFails % 30 == 0) Log($"camera not opened (attempt {openFails}): {lastError}");
                        WriteStatus("no_camera", "", 0, 0, fps, frames, lastError, account, session);
                        // Wait in short steps so a stopping service (update / uninstall) is noticed at once.
                        var until = Environment.TickCount64 + Math.Min(3_000, 1000 * openFails);
                        while (Environment.TickCount64 < until && ParentAlive(parentPid)) Thread.Sleep(500);
                        continue;
                    }
                    openFails = 0;
                    Log($"camera opened {(int)cam.Get(VideoCaptureProperties.FrameWidth)}x{(int)cam.Get(VideoCaptureProperties.FrameHeight)}"
                        + $" @ {cam.Get(VideoCaptureProperties.Fps):0.#} fps, format {FourCcText(cam.Get(VideoCaptureProperties.FourCC))}");
                }

                var sw = Stopwatch.StartNew();
                if (!cam.Read(frame) || frame.Empty())
                {
                    readFails++;
                    if (readFails >= 5) { Log("5 frame reads failed — reopening the camera"); cam.Dispose(); cam = null; }
                    Thread.Sleep(50);
                    continue;
                }
                readFails = 0;
                writer.WriteFrame(frame.Width, frame.Height, frame.Data, (int)frame.Step(), isBgra: false);
                frames++;
                // ScreenGuard analyses ~2 frames/s: keep a copy only that often (cheap).
                if (frames % Math.Max(1, fps / 4) == 0)
                {
                    var copy = frame.Clone();
                    lock (FrameGate) { _latest?.Dispose(); _latest = copy; }
                }

                if (Environment.TickCount64 - lastStatus > 5000)
                {
                    lastStatus = Environment.TickCount64;
                    WriteStatus("running", "open", frame.Width, frame.Height, fps, frames, "", account, session);
                }
                var rest = delayMs - (int)sw.ElapsedMilliseconds;
                if (rest > 0) Thread.Sleep(rest);
            }
            Log("parent service gone — exiting");
            return 0;
        }
        catch (Exception ex)
        {
            Log("crashed: " + ex);
            WriteStatus("crashed", "", 0, 0, fps, frames, ex.Message, account, session);
            return 3;
        }
        finally
        {
            cam?.Dispose();
            writer?.Dispose();
            WriteStatus("stopped", "", 0, 0, fps, frames, lastError, account, session);
        }
    }

    private static VideoCapture? Open(AppConfig cfg, out string error)
    {
        error = "";
        try
        {
            var w = cfg.WebcamWidth > 0 ? cfg.WebcamWidth : 1280;
            var h = cfg.WebcamHeight > 0 ? cfg.WebcamHeight : 720;
            // Above 720p most webcams give full speed only in MJPG (uncompressed drops to ~5 fps);
            // try it first and fall back to the driver's default format if it gives no picture.
            var cam = TryOpen(w, h, mjpg: w * h > 1280 * 720) ?? TryOpen(w, h, mjpg: false);
            if (cam != null) return cam;
            error = "camera opened but delivered no picture";
            return null;
        }
        catch (Exception ex) { error = ex.Message; return null; }
    }

    private static VideoCapture? TryOpen(int w, int h, bool mjpg)
    {
        var cam = new VideoCapture(0, VideoCaptureAPIs.DSHOW);
        if (!cam.IsOpened()) { cam.Dispose(); cam = new VideoCapture(0); }
        if (!cam.IsOpened()) { cam.Dispose(); throw new InvalidOperationException("Could not open webcam device 0"); }
        if (mjpg) cam.Set(VideoCaptureProperties.FourCC, VideoWriter.FourCC('M', 'J', 'P', 'G'));
        cam.Set(VideoCaptureProperties.FrameWidth, w);
        cam.Set(VideoCaptureProperties.FrameHeight, h);
        ImproveExposure(cam);
        using var probe = new Mat();
        for (var i = 0; i < 10; i++)
            if (cam.Read(probe) && !probe.Empty()) return cam;
        cam.Dispose();
        return null;
    }

    /// <summary>
    /// Picture quality only: automatic exposure + backlight compensation, so a person sitting in
    /// front of a bright window is not a dark shape. Brightness is NOT forced up (that washes a
    /// backlit picture out further). Drivers that do not support a property simply ignore it.
    /// </summary>
    private static void ImproveExposure(VideoCapture cam)
    {
        try { cam.Set(VideoCaptureProperties.AutoExposure, 0.75); } catch { }  // DirectShow: 0.75 = auto
        try { cam.Set(VideoCaptureProperties.BackLight, 1); } catch { }       // backlight compensation on
    }

    private static string FourCcText(double v)
    {
        var n = (int)v;
        if (n <= 0) return "default";
        var c = new[] { (char)(n & 0xFF), (char)((n >> 8) & 0xFF), (char)((n >> 16) & 0xFF), (char)((n >> 24) & 0xFF) };
        return c.All(ch => ch >= ' ' && ch < 127) ? new string(c) : n.ToString();
    }

    private static bool ParentAlive(int pid)
    {
        if (pid <= 0) return true;
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }

    private static void WriteStatus(string state, string camera, int w, int h, int fps, long frames,
        string error, string account, int session)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatusPath)!);
            var tmp = StatusPath + ".tmp";
            var sg = _sg;
            File.WriteAllText(tmp, JsonSerializer.Serialize(new Status(state, camera, w, h, fps, frames, error,
                Environment.ProcessId, account, session, DateTime.UtcNow,
                sg?.State ?? "", sg?.Employee ?? "", sg?.WindowsUser ?? "", sg?.Device ?? "", sg?.Error ?? "")));
            File.Move(tmp, StatusPath, overwrite: true);
        }
        catch { /* diagnostics only */ }
    }

    private static void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var fi = new FileInfo(LogPath);
            if (fi.Exists && fi.Length > 512 * 1024) File.Move(LogPath, LogPath + ".1", overwrite: true);
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}{Environment.NewLine}");
        }
        catch { /* ignore */ }
    }
}
