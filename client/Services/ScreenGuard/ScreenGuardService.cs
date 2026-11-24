using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using client.Configuration;
using client.Core;
using client.Core.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace client.Services.ScreenGuard;

/// <summary>
/// ScreenGuard on the employee PC. Reads the shift webcam frames that
/// <see cref="WebcamCaptureService"/> already captures (no second camera open), runs the full
/// flow (P01 face session + Stage 1→2→3 capture detection + 3-frame alert) at
/// ALPHA_SCREENGUARD_FPS, keeps the session folder locally and queues every event for upload.
///
/// One session = one continuous webcam run: it starts on the first frame and ends (SESSION_END,
/// CSV/JSON finalized) when frames stop for ALPHA_SCREENGUARD_SESSION_IDLE_SEC (shift over,
/// camera off), the employee changes, or the tracker stops.
/// </summary>
public sealed class ScreenGuardService : BackgroundService
{
    private readonly AppConfig _config;
    private readonly ILogStore _store;
    private readonly WebcamCaptureService _webcam;
    private readonly HttpClient _http;
    private readonly ILogger<ScreenGuardService> _logger;

    private SgEngine? _engine;
    private string? _sessionEmployee;
    private long _lastFrameTs;
    private DateTime _lastFrameAtUtc;
    private DateTime _nextModelCheckUtc = DateTime.MinValue;
    private bool _modelsReady;
    private volatile string _liveStatus = "SCREENGUARD: waiting for login";
    private DateTime _nextLockPollUtc = DateTime.MinValue;

    public ScreenGuardService(AppConfig config, ILogStore store, WebcamCaptureService webcam,
        HttpClient http, ILogger<ScreenGuardService> logger)
    {
        _config = config;
        _store = store;
        _webcam = webcam;
        _http = http;
        _logger = logger;
    }

    /// <summary>
    /// Live view for the "ScreenGuard Detection" stream source: the newest webcam frame with the
    /// latest detection drawn on it (or a banner saying why ScreenGuard is not analysing).
    /// Runs at the stream rate; the analysis itself stays at ALPHA_SCREENGUARD_FPS.
    /// </summary>
    public ScreenFrame? GetLiveFrame()
    {
        var frame = _webcam.GetLatestFrame();
        if (frame is null) return null;
        using var bgr = ToBgr(frame);
        var engine = _engine;
        try
        {
            if (engine is not null) engine.DrawLive(bgr);
            else SgRecorder.DrawStatusBanner(bgr, _liveStatus, new Scalar(60, 65, 85));
        }
        catch
        {
            SgRecorder.DrawStatusBanner(bgr, "SCREENGUARD: session restarting…", new Scalar(60, 65, 85));
        }
        using var bgra = new Mat();
        Cv2.CvtColor(bgr, bgra, ColorConversionCodes.BGR2BGRA);
        var bytes = new byte[bgra.Rows * bgra.Cols * 4];
        Marshal.Copy(bgra.Data, bytes, 0, bytes.Length);
        return new ScreenFrame { Bgra = bytes, Width = bgra.Cols, Height = bgra.Rows, TimestampMs = frame.TimestampMs };
    }

    /// <summary>Latest per-frame status (same shape as the Python status JSON).</summary>
    public JsonObject? LastStatus => _engine?.LastStatus;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || ClientProcessMode.ParkTrackingWork ||
            !_config.ScreenGuardEnabled || !_config.WebcamEnabled)
        {
            _liveStatus = "SCREENGUARD: off on this PC (ALPHA_SCREENGUARD_ENABLED=false)";
            _logger.LogInformation("ScreenGuardService parked (windows={Win} enabled={En} webcam={Cam})",
                OperatingSystem.IsWindows(), _config.ScreenGuardEnabled, _config.WebcamEnabled);
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return;
        }

        _logger.LogInformation("ScreenGuardService started (fps={Fps} cocoFallback={Coco} threshold={Tau})",
            _config.ScreenGuardFps, _config.ScreenGuardCocoFallback, _config.ScreenGuardThreshold);
        var intervalMs = (int)Math.Max(100, 1000.0 / _config.ScreenGuardFps);
        // OpenCV's own pool defaults to every core (YuNet, resize, colour); one thread is plenty here and
        // leaves the cores to the live-stream encoder and the employee's apps.
        try { Cv2.SetNumThreads(Math.Clamp(_config.ScreenGuardOpenCvThreads, 1, 8)); } catch { /* best-effort */ }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var waitMs = intervalMs;
                try
                {
                    waitMs = await TickAsync(intervalMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "ScreenGuard: frame processing failed — restarting the session");
                    CloseSession("error");
                    waitMs = 5000;
                }
                await Task.Delay(waitMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            CloseSession("tracker_stopping");
        }
    }

    private async Task<int> TickAsync(int intervalMs, CancellationToken ct)
    {
        var emp = await _store.GetEmployeeInfoAsync(ct).ConfigureAwait(false);
        if (emp is null || string.IsNullOrWhiteSpace(emp.EmployeeId) || string.IsNullOrWhiteSpace(emp.DeviceToken))
        {
            CloseSession("no_employee");
            _liveStatus = "SCREENGUARD: waiting for employee login";
            return 5000;
        }
        if (_sessionEmployee is not null && _sessionEmployee != emp.EmployeeId)
            CloseSession("employee_changed");

        // Capture lock: keep the warning on screen and ask the server whether an admin unlocked it.
        await HandleLockAsync(emp.DeviceToken!, ct).ConfigureAwait(false);

        // The face lock runs: give it the CPU (it reads the same camera via shared memory).
        if (FaceVerifyYield.ShouldYield)
        {
            _liveStatus = "SCREENGUARD: paused while the face lock runs";
            return 2000;
        }

        if (!_modelsReady || DateTime.UtcNow >= _nextModelCheckUtc)
        {
            var downloader = new ScreenGuardModelDownloader(_config, _http, _logger);
            var ok = await downloader.EnsureAsync(emp.DeviceToken!, ct).ConfigureAwait(false);
            if (downloader.Downloaded > 0 && _engine is not null)
            {
                // A model changed on the server (e.g. a new Stage 1): reopen the session with it.
                _logger.LogInformation("ScreenGuard: {N} model(s) updated - reloading", downloader.Downloaded);
                CloseSession("models_updated");
            }
            if (ok != _modelsReady)
                _logger.LogInformation("ScreenGuard models {State}", ok ? "ready" : "not available yet");
            if (!ok && _modelsReady)
                ok = ScreenGuardModelDownloader.AllPresent(_config.ScreenGuardCocoFallback);
            _modelsReady = ok;
            _nextModelCheckUtc = DateTime.UtcNow + (ok ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(5));
            if (!ok)
            {
                _liveStatus = "SCREENGUARD: models not available yet (downloading from the server)";
                return 30_000;
            }
        }

        var frame = _webcam.GetLatestFrame();
        if (frame is null || frame.TimestampMs == _lastFrameTs)
        {
            if (_engine is not null && (DateTime.UtcNow - _lastFrameAtUtc).TotalSeconds > _config.ScreenGuardSessionIdleSec)
                CloseSession("webcam_off");
            if (frame is null) _liveStatus = "SCREENGUARD: webcam is off (outside shift?)";
            return frame is null ? 2000 : 100;
        }
        _lastFrameTs = frame.TimestampMs;
        _lastFrameAtUtc = DateTime.UtcNow;

        if (_engine is null)
            OpenSession(emp.EmployeeId, await LoadLoginTemplatesAsync(emp.EmployeeId, ct).ConfigureAwait(false));

        using var bgr = ToBgr(frame);
        var started = Environment.TickCount64;
        var (annotated, status) = _engine!.ProcessFrame(bgr);
        annotated.Dispose();
        var spent = (int)(Environment.TickCount64 - started);

        if (status["alert_active"]?.GetValue<bool>() == true)
            _logger.LogInformation("ScreenGuard ALERT: capture p={P} ({Pid} front {Front})",
                status["capture_prob"], status["primary_id"], status["front_time_hms"]);

        // CPU budget: after a frame that took `spent` ms, rest long enough that ScreenGuard uses at most
        // ALPHA_SCREENGUARD_MAX_CPU_DUTY of its threads' time (default 50 %), whatever the PC's speed.
        var duty = Math.Clamp(_config.ScreenGuardMaxCpuDuty, 0.1, 1.0);
        var minRest = (int)(spent * (1.0 / duty - 1.0));
        return Math.Max(Math.Max(50, minRest), intervalMs - spent);
    }

    private static Mat ToBgr(ScreenFrame frame)
    {
        // Copy the BGRA bytes out first: the webcam loop reuses its buffer for the next frame.
        var copy = new byte[frame.Width * frame.Height * 4];
        Buffer.BlockCopy(frame.Bgra, 0, copy, 0, Math.Min(copy.Length, frame.Bgra.Length));
        using var bgra = new Mat(frame.Height, frame.Width, MatType.CV_8UC4);
        Marshal.Copy(copy, 0, bgra.Data, copy.Length);
        var bgr = new Mat();
        Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
        return bgr;
    }

    /// <summary>
    /// The employee's enrolled login face templates (what the face lock unlocks with), read from
    /// LocalAppData faceiometric.db. Only buffalo_l 512-D templates are usable; anything else = none.
    /// </summary>
    private async Task<IReadOnlyList<float[]>> LoadLoginTemplatesAsync(string employeeId, CancellationToken ct)
    {
        if (!_config.ScreenGuardUseLoginFace) return Array.Empty<float[]>();
        if (!File.Exists(client.Services.FaceVerify.FacePaths.RecPath))
        {
            _logger.LogInformation("ScreenGuard: login face model not on this PC yet — P01 = first face in front");
            return Array.Empty<float[]>();
        }
        try
        {
            using var store = new client.Services.FaceVerify.FaceBiometricStore();
            await store.InitializeAsync(ct).ConfigureAwait(false);
            var templates = await store.GetTemplatesAsync(employeeId, ct).ConfigureAwait(false);
            var usable = templates
                .Where(t => t.Vector.Length == 512 &&
                            string.Equals(t.ModelId, client.Services.FaceVerify.FaceModelIds.BuffaloL, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Vector)
                .ToList();
            _logger.LogInformation("ScreenGuard: {Count} enrolled login face template(s) for {Emp}{Note}",
                usable.Count, employeeId, usable.Count == 0 ? " — P01 = first face in front" : "");
            return usable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "ScreenGuard: could not read login face templates — P01 = first face in front");
            return Array.Empty<float[]>();
        }
    }

    /// <summary>
    /// First capture alert while unlocked: lock the screen at once (works offline) and flag the alert
    /// (payload.lock = true) so its upload creates the server-side lock an admin can release.
    /// </summary>
    private void TryLockOnAlert(SgEvent ev, string employeeId)
    {
        if (!_config.ScreenGuardLockOnAlert || ScreenGuardLock.IsLocked) return;
        try
        {
            ev.Payload["lock"] = true;
            ScreenGuardLock.Write(new ScreenGuardLockState
            {
                EventId = ev.Id,
                EmployeeId = employeeId,
                LockedAt = ev.Timestamp,
                CaptureProb = ev.CaptureProb,
            });
            ScreenGuardLock.LaunchWindow();
            _nextLockPollUtc = DateTime.UtcNow.AddSeconds(10);
            _logger.LogWarning("ScreenGuard: screen capture detected (p={P}) — PC locked until an administrator unlocks it (ref {Id})",
                ev.CaptureProb, ev.Id);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ScreenGuard: could not lock the screen");
        }
    }

    private async Task HandleLockAsync(string deviceToken, CancellationToken ct)
    {
        var state = ScreenGuardLock.Read();
        if (state is null) return;

        // The warning must stay up: relaunch it if it was closed/killed or after a restart.
        if (!ScreenGuardLock.IsWindowRunning()) ScreenGuardLock.LaunchWindow();

        if (DateTime.UtcNow < _nextLockPollUtc || string.IsNullOrEmpty(state.EventId)) return;
        _nextLockPollUtc = DateTime.UtcNow.AddSeconds(5);
        var baseUrl = (_config.ServerUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl)) return;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/screen-guard/lock/{state.EventId}");
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Device", deviceToken);
            ClientIdentityHeaders.Apply(req);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return;
            using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var st = doc.RootElement.TryGetProperty("state", out var v) ? v.GetString() : null;
            if (st == "unlocked")
            {
                string Str(string name) => doc.RootElement.TryGetProperty(name, out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String
                    ? p.GetString() ?? "" : "";
                ScreenGuardLock.WriteUnlockMessage(new ScreenGuardUnlockMessage
                {
                    UnlockedBy = Str("unlockedBy"),
                    Note = Str("unlockNote"),
                    UnlockedAt = DateTimeOffset.UtcNow,
                });
                ScreenGuardLock.Clear(); // the lock window turns into the admin's unlock message, then closes
                ScreenGuardLock.LaunchWindow(); // shows the message if the lock window was not running
                _logger.LogInformation("ScreenGuard: PC unlocked by an administrator (ref {Id})", state.EventId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "ScreenGuard: lock status check failed (offline?) — staying locked");
        }
    }

    private void OpenSession(string employeeId, IReadOnlyList<float[]> loginTemplates)
    {
        ScreenGuardPaths.EnsureDirs();
        ScreenGuardPendingStore.PruneSessions(_config.ScreenGuardLocalRetentionDays, null);
        var sessionId = Guid.NewGuid().ToString();
        var dir = Path.Combine(ScreenGuardPaths.SessionsDir, $"session_{DateTime.Now:yyyyMMdd_HHmmss}");
        var machineId = _config.ClientId;
        _engine = new SgEngine(
            SgModelSet.FromDir(ScreenGuardPaths.ModelsDir),
            ScreenGuardOptions.FromConfig(_config) with
            {
                LoginTemplates = loginTemplates,
                LoginRecognizerPath = client.Services.FaceVerify.FacePaths.RecPath,
                LoginPersonId = employeeId,
            },
            dir, sessionId,
            ev =>
            {
                if (ev.Event == "CAPTURE_ALERT") TryLockOnAlert(ev, employeeId);
                ScreenGuardPendingStore.Enqueue(ev, employeeId, machineId);
            });
        _sessionEmployee = employeeId;
        _logger.LogInformation("ScreenGuard session started for {Emp} → {Dir} (identity: {Src})",
            employeeId, dir, _engine.IdentitySource);
    }

    private void CloseSession(string reason)
    {
        if (_engine is null) return;
        try
        {
            var summary = _engine.Close();
            _logger.LogInformation("ScreenGuard session ended ({Reason}): {Summary}", reason, summary?.ToJsonString());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ScreenGuard: session finalize failed");
        }
        finally
        {
            _engine.Dispose();
            _engine = null;
            _sessionEmployee = null;
        }
    }
}
