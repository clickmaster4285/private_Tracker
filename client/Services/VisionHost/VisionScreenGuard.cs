using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using client.Configuration;
using client.Core;
using client.Services.ScreenGuard;
using OpenCvSharp;

namespace client.Services.VisionHost;

/// <summary>
/// ScreenGuard inside the vision host (LocalSystem, Session 0). The models are loaded ONCE at boot;
/// when an employee's Windows session is at the console, a session starts for them with the Face
/// Gate's templates of that account (<c>%ProgramData%\AlphaAITracker\gate\faces.json</c>) — no
/// model is loaded at sign-in, so phone / person detection is already running when the desktop opens.
///
/// Every event is written to <see cref="EventsDir"/> (SYSTEM writes, users only read). The
/// employee's tracker picks them up and does what it always did: desktop screenshot, lock / face
/// lock, upload with the employee's token (ScreenGuardService "vision host mode").
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class VisionScreenGuard
{
    internal static string VisionDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppInfo.DataFolderName, "vision");
    internal static string EventsDir => Path.Combine(VisionDir, "events");
    private static string GateDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppInfo.DataFolderName, "gate");

    private static readonly string[] RequiredModels =
        { "detector_model.onnx", "pose_model.onnx", "fusion_model.onnx", "fusion_config.json" };

    private readonly AppConfig _cfg;
    private readonly Func<Mat?> _latestFrame;
    private readonly Action<string> _log;
    private SgEngine? _engine;
    private string _sessionEmployee = "";
    private string _sessionUser = "";

    public string State { get; private set; } = "starting";
    public string Employee => _sessionEmployee;
    public string WindowsUser => _sessionUser;
    public string Device { get; private set; } = "";
    public string Error { get; private set; } = "";

    public VisionScreenGuard(AppConfig cfg, Func<Mat?> latestFrame, Action<string> log)
    {
        _cfg = cfg;
        _latestFrame = latestFrame;
        _log = log;
        // Machine-wide copies: ScreenGuard models (downloaded by the service) and the gate's face models.
        ScreenGuardPaths.RootOverride = Path.Combine(VisionDir, "screenguard");
        FaceVerify.FacePaths.RootDirectoryOverride = Path.Combine(GateDir, "face");
    }

    public void Run(Func<bool> keepRunning)
    {
        var nextContext = 0L;
        var lastProcess = 0L;
        while (keepRunning())
        {
            try
            {
                if (Environment.TickCount64 >= nextContext)
                {
                    nextContext = Environment.TickCount64 + 2000;
                    UpdateContext();
                }

                if (_engine == null || _sessionEmployee.Length == 0)
                {
                    Thread.Sleep(500);
                    continue;
                }

                // Analysis rate (ALPHA_SCREENGUARD_FPS, default 2/s) — same as the tracker.
                var interval = (long)(1000 / Math.Max(0.2, _cfg.ScreenGuardFps));
                var wait = lastProcess + interval - Environment.TickCount64;
                if (wait > 0) { Thread.Sleep((int)Math.Min(wait, 500)); continue; }
                lastProcess = Environment.TickCount64;

                using var frame = _latestFrame();
                if (frame == null || frame.Empty()) continue;
                var (annotated, _) = _engine.ProcessFrame(frame);
                if (annotated is { IsDisposed: false } a && !a.Empty())
                {
                    // Live "ScreenGuard Detection" view for the admin (read by the tracker; memory only).
                    _guardOut ??= new WebcamSharedMemoryWriter(global: true, WebcamSharedMemory.GuardMapName);
                    if (a.IsContinuous()) _guardOut.WriteFrame(a.Cols, a.Rows, a.Data, (int)a.Step());
                }
                annotated?.Dispose();
            }
            catch (Exception ex)
            {
                Error = ex.Message;
                _log("ScreenGuard step failed: " + ex.Message);
                Thread.Sleep(2000);
            }
        }
        try { _engine?.Dispose(); } catch { /* ignore */ }
        try { _guardOut?.Dispose(); } catch { /* ignore */ }
    }

    private WebcamSharedMemoryWriter? _guardOut;

    private void UpdateContext()
    {
        if (!RuntimeFeatureFlags.ScreenGuard(_cfg) || !RuntimeFeatureFlags.Webcam(_cfg))
        {
            EndSession("ScreenGuard or webcam monitoring switched off");
            State = "off";
            return;
        }

        if (_engine == null)
        {
            var dir = ScreenGuardPaths.ModelsDir;
            var missing = RequiredModels.Where(n => !File.Exists(Path.Combine(dir, n))).ToList();
            if (!File.Exists(FaceVerify.FacePaths.DetPath)) missing.Add("det_10g.onnx");
            if (!File.Exists(FaceVerify.FacePaths.RecPath)) missing.Add("w600k_r50.onnx");
            if (missing.Count > 0)
            {
                State = "waiting_models";
                Error = "missing: " + string.Join(", ", missing);
                return;
            }
            State = "loading";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var warm = Path.Combine(ScreenGuardPaths.SessionsDir, "warmup");
            _engine = new SgEngine(SgModelSet.FromDir(dir), Options(Array.Empty<float[]>(), ""), warm,
                Guid.NewGuid().ToString(), null);
            _engine.Close(); // nothing is analysed until an employee signs in
            Device = $"face: {_engine.FaceDevice}; phone: {_engine.Accelerator}";
            Error = "";
            _log($"ScreenGuard models loaded in {sw.ElapsedMilliseconds} ms ({Device})");
        }

        var (user, employeeId, name, templates) = ConsoleEmployee();
        if (employeeId.Length > 0 && Paused(employeeId))
        {
            EndSession("restrictions removed on the web");
            State = "paused";
            return;
        }
        if (employeeId.Length == 0)
        {
            EndSession(user.Length == 0 ? "nobody signed in" : $"{user} is not an employee of this PC");
            State = "ready";
            return;
        }
        if (employeeId != _sessionEmployee)
        {
            EndSession("employee changed");
            var sessionId = Guid.NewGuid().ToString();
            var dir = Path.Combine(ScreenGuardPaths.SessionsDir, $"session_{DateTime.Now:yyyyMMdd_HHmmss}");
            var emp = employeeId;
            _engine!.BeginSession(dir, sessionId, ev => WriteEvent(ev, emp), templates, name);
            _engine.WatchAlertsEnabled = RuntimeFeatureFlags.ScreenGuardWatch(_cfg);
            _engine.EarbudsAlertsEnabled = RuntimeFeatureFlags.ScreenGuardEarbuds(_cfg);
            _sessionEmployee = employeeId;
            _sessionUser = user;
            _log($"ScreenGuard session started for {employeeId} ({user}, {templates.Count} face templates, identity {_engine.IdentitySource})");
        }
        else
        {
            _engine!.WatchAlertsEnabled = RuntimeFeatureFlags.ScreenGuardWatch(_cfg);
            _engine.EarbudsAlertsEnabled = RuntimeFeatureFlags.ScreenGuardEarbuds(_cfg);
        }
        State = "running";
    }

    private ScreenGuardOptions Options(IReadOnlyList<float[]> templates, string person) =>
        ScreenGuardOptions.FromConfig(_cfg) with
        {
            LoginTemplates = templates,
            LoginPersonId = person,
            RequireLoginFace = _cfg.ScreenGuardUseLoginFace,
            AsyncCapture = true,
            WatchEnabled = RuntimeFeatureFlags.ScreenGuardWatch(_cfg),
            EarbudsEnabled = RuntimeFeatureFlags.ScreenGuardEarbuds(_cfg),
        };

    private void EndSession(string why)
    {
        if (_sessionEmployee.Length == 0) return;
        try { _engine?.Close(); } catch { /* ignore */ }
        _log($"ScreenGuard session for {_sessionEmployee} ended ({why})");
        _sessionEmployee = "";
        _sessionUser = "";
    }

    /// <summary>Employees whose restrictions are removed on the web right now (written by the service).</summary>
    private static bool Paused(string employeeId)
    {
        try
        {
            var path = Path.Combine(VisionDir, "paused_employees.json");
            if (!File.Exists(path)) return false;
            var ids = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path)) ?? new();
            return ids.Contains(employeeId, StringComparer.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ── events for the employee's tracker ────────────────────────────────────

    private void WriteEvent(SgEvent ev, string employeeId)
    {
        try
        {
            Directory.CreateDirectory(EventsDir);
            var basePath = Path.Combine(EventsDir, $"{ev.Timestamp.UtcTicks:D19}_{ev.Id}");
            if (ev.SnapshotJpeg is { Length: > 0 } jpg) File.WriteAllBytes(basePath + ".jpg", jpg);
            if (ev.CleanJpeg is { Length: > 0 } clean) File.WriteAllBytes(basePath + ".clean.jpg", clean);
            var doc = new JsonObject
            {
                ["id"] = ev.Id,
                ["sessionId"] = ev.SessionId,
                ["event"] = ev.Event,
                ["timestamp"] = ev.Timestamp.ToString("O"),
                ["personId"] = ev.PersonId,
                ["frontS"] = ev.FrontS,
                ["presentTotalS"] = ev.PresentTotalS,
                ["absentTotalS"] = ev.AbsentTotalS,
                ["captureProb"] = ev.CaptureProb,
                ["employeeId"] = employeeId,
                ["payload"] = ev.Payload.DeepClone(),
            };
            var tmp = basePath + ".tmp";
            File.WriteAllText(tmp, doc.ToJsonString());
            File.Move(tmp, basePath + ".json", overwrite: true); // complete files only
            if (ev.Event.EndsWith("_ALERT", StringComparison.Ordinal))
                _log($"ScreenGuard {ev.Event} for {employeeId} → tracker");
            Prune();
        }
        catch (Exception ex) { _log("ScreenGuard event write failed: " + ex.Message); }
    }

    private static void Prune()
    {
        try
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(30);
            foreach (var f in Directory.EnumerateFiles(EventsDir))
                if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f);
        }
        catch { /* ignore */ }
    }

    // ── who is at the console ────────────────────────────────────────────────

    private (string User, string EmployeeId, string Name, List<float[]> Templates) ConsoleEmployee()
    {
        var user = ConsoleUser();
        if (user.Length == 0 || string.Equals(user, "AlphaGate", StringComparison.OrdinalIgnoreCase))
            return ("", "", "", new());
        try
        {
            var path = Path.Combine(GateDir, "faces.json");
            if (!File.Exists(path)) return (user, "", "", new());
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!TryGet(doc.RootElement, "employees", out var emps) || emps.ValueKind != JsonValueKind.Array)
                return (user, "", "", new());
            foreach (var e in emps.EnumerateArray())
            {
                var win = Str(e, "windowsUser");
                if (!string.Equals(win, user, StringComparison.OrdinalIgnoreCase)) continue;
                var list = new List<float[]>();
                if (TryGet(e, "templates", out var ts) && ts.ValueKind == JsonValueKind.Array)
                    foreach (var t in ts.EnumerateArray())
                        if (TryGet(t, "vector", out var v) && v.ValueKind == JsonValueKind.Array)
                            list.Add(v.EnumerateArray().Select(x => x.GetSingle()).ToArray());
                var name = Str(e, "name");
                return (user, Str(e, "employeeId"), name.Length > 0 ? name : user, list);
            }
        }
        catch (Exception ex) { Error = "faces.json: " + ex.Message; }
        return (user, "", "", new());
    }

    private static bool TryGet(JsonElement e, string name, out JsonElement value)
    {
        foreach (var p in e.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        value = default;
        return false;
    }

    private static string Str(JsonElement e, string name) =>
        TryGet(e, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint session, int infoClass, out IntPtr buffer, out uint bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr memory);
    private const int WTSUserName = 5;

    internal static string ConsoleUser()
    {
        var session = WTSGetActiveConsoleSessionId();
        if (session == 0xFFFFFFFF) return "";
        if (!WTSQuerySessionInformationW(IntPtr.Zero, session, WTSUserName, out var buf, out _)) return "";
        try { return Marshal.PtrToStringUni(buf) ?? ""; }
        finally { WTSFreeMemory(buf); }
    }
}
