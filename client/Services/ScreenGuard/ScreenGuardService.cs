using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using client.Configuration;
using client.Core;
using client.Core.Abstractions;
using client.Services;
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
    // ScreenCaptureService depends on this service (live "ScreenGuard Detection" source), so it is
    // resolved lazily on the first alert instead of being constructor-injected (DI cycle).
    private readonly IServiceProvider _services;

    private SgEngine? _engine;
    private string? _sessionEmployee;
    private long _lastFrameTs;
    private DateTime _lastFrameAtUtc;
    private DateTime _nextModelCheckUtc = DateTime.MinValue;
    private bool _modelsReady;
    private volatile string _liveStatus = "SCREENGUARD: waiting for login";
    private GuardFrameReader? _guardIn;
    private DateTime _nextLockPollUtc = DateTime.MinValue;
    private DateTime _nextStandbyCheckUtc = DateTime.MinValue;
    private volatile bool _warmedUp;

    /// <summary>
    /// Phone + person detection are running: models loaded, session open, first frame analysed.
    /// The sign-in face lock does not open the desktop before this (TrackerReadySignal).
    /// </summary>
    public bool IsLoaded => (_engine is not null && _warmedUp) || _hostMode;

    /// <summary>
    /// Vision host mode: phone / person detection runs in the vision host (LocalSystem, models
    /// loaded since boot) for this employee. This service loads no model; it takes the host's events
    /// and does the same as for its own: desktop screenshot, lock / face lock, upload.
    /// </summary>
    private volatile bool _hostMode;

    public ScreenGuardService(AppConfig config, ILogStore store, WebcamCaptureService webcam,
        HttpClient http, ILogger<ScreenGuardService> logger, IServiceProvider services)
    {
        _services = services;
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
        // ScreenGuard runs in the vision host: show ITS analysed frame with the detection drawn on it.
        if (_engine is null && GuardFrameReader.IsActive())
        {
            try
            {
                _guardIn ??= new GuardFrameReader();
                if (_guardIn.TryRead(out var guardBgr) && guardBgr is not null)
                {
                    using (guardBgr)
                    using (var gBgra = new Mat())
                    {
                        Cv2.CvtColor(guardBgr, gBgra, ColorConversionCodes.BGR2BGRA);
                        var gBytes = new byte[gBgra.Rows * gBgra.Cols * 4];
                        Marshal.Copy(gBgra.Data, gBytes, 0, gBytes.Length);
                        return new ScreenFrame { Bgra = gBytes, Width = gBgra.Cols, Height = gBgra.Rows,
                            TimestampMs = Environment.TickCount64 };
                    }
                }
            }
            catch { /* fall back to the plain webcam picture below */ }
        }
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
        if (!OperatingSystem.IsWindows() || ClientProcessMode.ParkTrackingWork)
        {
            _liveStatus = "SCREENGUARD: off on this PC";
            _logger.LogInformation("ScreenGuardService parked (windows={Win} guiAgent={Gui})",
                OperatingSystem.IsWindows(), ClientProcessMode.ParkTrackingWork);
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return;
        }

        // ScreenGuard / webcam monitoring off: wait for both to be switched on in the web instead
        // of stopping until the tracker restarts.
        if (!SwitchedOn())
        {
            _liveStatus = "SCREENGUARD: off (needs ScreenGuard and Webcam monitoring on)";
            _logger.LogInformation("ScreenGuardService waiting (enabled={En} webcam={Cam})",
                RuntimeFeatureFlags.ScreenGuard(_config), RuntimeFeatureFlags.Webcam(_config));
            while (!SwitchedOn())
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { return; }
            }
        }

        _logger.LogInformation("ScreenGuardService started (v3.1 fps={Fps} threshold={Tau} mouseVeto={Veto} wristZoom={Zoom})",
            _config.ScreenGuardFps, _config.ScreenGuardThreshold, _config.ScreenGuardMouseVeto, _config.ScreenGuardWristZoom);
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

    /// <summary>ScreenGuard needs both its own switch and webcam monitoring (it reads those frames).</summary>
    private bool SwitchedOn() => RuntimeFeatureFlags.ScreenGuard(_config) && RuntimeFeatureFlags.Webcam(_config);

    private async Task<int> TickAsync(int intervalMs, CancellationToken ct)
    {
        // Switched off in the web while running → end the session and idle (no restart needed).
        if (!SwitchedOn())
        {
            CloseSession("switched_off");
            _hostMode = false;
            _liveStatus = "SCREENGUARD: off (needs ScreenGuard and Webcam monitoring on)";
            return 5000;
        }

        var emp = await _store.GetEmployeeInfoAsync(ct).ConfigureAwait(false);
        if (emp is null || string.IsNullOrWhiteSpace(emp.EmployeeId) || string.IsNullOrWhiteSpace(emp.DeviceToken))
        {
            CloseSession("no_employee");
            _hostMode = false;
            _liveStatus = "SCREENGUARD: waiting for employee login";
            return 5000;
        }
        if (_sessionEmployee is not null && _sessionEmployee != emp.EmployeeId)
            CloseSession("employee_changed");

        // Capture lock: keep the warning on screen and ask the server whether an admin unlocked it.
        await HandleLockAsync(emp.DeviceToken!, ct).ConfigureAwait(false);

        // Keep the warning window pre-loaded so a lock shows at once (not after a cold start).
        if (_config.ScreenGuardLockOnAlert && DateTime.UtcNow >= _nextStandbyCheckUtc)
        {
            _nextStandbyCheckUtc = DateTime.UtcNow.AddSeconds(10);
            ScreenGuardLock.EnsureStandby();
        }

        var hostReady = VisionHostEvents.ReadyFor(emp.EmployeeId);
        if (!hostReady)
        {
            // USB plug-ins come from the service, not from the camera: act on them in every mode.
            var usbName = string.IsNullOrWhiteSpace(emp.Name) ? emp.EmployeeId : emp.Name.Trim();
            foreach (var ev in VisionHostEvents.TakeNew(emp.EmployeeId, usbOnly: true))
                HandleEngineEvent(ev, emp.EmployeeId, usbName, _config.ClientId,
                    act: DateTimeOffset.UtcNow - ev.Timestamp < TimeSpan.FromSeconds(60));
        }

        if (hostReady)
        {
            if (_engine is not null) CloseSession("vision_host");
            if (!_hostMode)
            {
                _hostMode = true;
                _logger.LogInformation("ScreenGuard: running in the vision host (models loaded since boot) — taking its events");
            }
            _liveStatus = "SCREENGUARD: running in the vision host";
            var name = string.IsNullOrWhiteSpace(emp.Name) ? emp.EmployeeId : emp.Name.Trim();
            foreach (var ev in VisionHostEvents.TakeNew(emp.EmployeeId))
            {
                // Act only on fresh alerts (a lock for something a minute ago helps nobody); older
                // ones (tracker just started) are still uploaded as evidence.
                var fresh = DateTimeOffset.UtcNow - ev.Timestamp < TimeSpan.FromSeconds(60);
                if (ev.Event != "USB_ALERT") _hostLast = ev;
                HandleEngineEvent(ev, emp.EmployeeId, name, _config.ClientId, act: fresh);
            }
            var hostFrame = _webcam.GetLatestFrame();
            if (hostFrame is not null && hostFrame.TimestampMs != _lastFrameTs)
            {
                _lastFrameTs = hostFrame.TimestampMs;
                using var hostBgr = ToBgr(hostFrame);
                if (CheckCameraBlocked(hostBgr, FaceVerifyYield.ShouldYield, emp.EmployeeId, name)) return 300;
            }
            return 300;
        }
        if (_hostMode)
        {
            _hostMode = false;
            _logger.LogWarning("ScreenGuard: the vision host stopped analysing — loading ScreenGuard here");
        }

        // The face lock runs: ScreenGuard still LOADS (models, session, one warm-up frame) so phone +
        // person detection are running before the desktop opens — the sign-in lock waits for this
        // (TrackerReadySignal). Only the continuous frame analysis waits, leaving the CPU to the
        // face check.
        var yielding = FaceVerifyYield.ShouldYield;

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
                ok = ScreenGuardModelDownloader.AllPresent();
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
        {
            // Faces are found and recognised with the face lock's own models (SCRFD det_10g + w600k_r50).
            if (!await EnsureFaceModelsAsync(emp.DeviceToken!, ct).ConfigureAwait(false))
            {
                _liveStatus = "SCREENGUARD: face models not available yet (downloading from the server)";
                return 120_000;
            }
            var templates = await LoadLoginTemplatesAsync(emp.EmployeeId, emp.DeviceToken!, ct).ConfigureAwait(false);
            OpenSession(emp.EmployeeId, string.IsNullOrWhiteSpace(emp.Name) ? emp.EmployeeId : emp.Name.Trim(), templates);
            _sessionHasFaceData = templates.Count > 0;
            // Model missing (download failed / offline): retry soon; not enrolled yet: every 30 min.
            _nextFaceDataRetryUtc = DateTime.UtcNow.AddMinutes(
                File.Exists(client.Services.FaceVerify.FacePaths.RecPath) ? 30 : 2);
        }
        else if (!_sessionHasFaceData && _config.ScreenGuardUseLoginFace && DateTime.UtcNow >= _nextFaceDataRetryUtc)
        {
            // No enrolled face data yet (not enrolled / offline): reopen the session to fetch it again.
            CloseSession("face_data_retry");
            return 100;
        }

        using var bgr = ToBgr(frame);

        // Camera covered (hand / tape / paper on the lens): lock at once, only an admin unlocks.
        // Checked before the face-lock pause and the phone check - a covered camera blinds both.
        if (CheckCameraBlocked(bgr, yielding, emp.EmployeeId, emp.Name ?? ""))
            return 500;

        // ScreenGuard runs 24/7: it keeps detecting phones / people through the face lock and the
        // Face Gate too, with no pause. The 50% CPU-duty budget below still protects the face check
        // on weak PCs. ALPHA_SCREENGUARD_DURING_FACELOCK=false restores the old "wait for the lock".
        if (yielding && _warmedUp && !_config.ScreenGuardDuringFaceLock)
        {
            _liveStatus = "SCREENGUARD: loaded — waiting for the face lock to finish";
            return 2000;
        }

        // Web Runtime Policies: wristwatch / earbuds alerts can be switched off without a restart.
        _engine!.WatchAlertsEnabled = RuntimeFeatureFlags.ScreenGuardWatch(_config);
        _engine.EarbudsAlertsEnabled = RuntimeFeatureFlags.ScreenGuardEarbuds(_config);

        var started = Environment.TickCount64;
        var (annotated, status) = _engine.ProcessFrame(bgr);
        annotated.Dispose();
        var spent = (int)(Environment.TickCount64 - started);
        if (!_warmedUp)
        {
            _warmedUp = true; // models in memory, first frame analysed: phone + person checks are live
            _logger.LogInformation("ScreenGuard loaded and running ({Ms} ms first frame)", spent);
        }

        if (status["alert_active"]?.GetValue<bool>() == true)
            _logger.LogInformation("ScreenGuard ALERT: {Alerts} capture p={P} watch={W} earbuds={E} ({Pid} front {Front})",
                status["active_alerts"]?.ToJsonString(), status["capture_prob"], status["watch_max_conf"],
                status["earbuds_max_conf"], status["primary_id"], status["front_time_hms"]);

        // CPU budget: after a frame that took `spent` ms, rest long enough that ScreenGuard uses at most
        // ALPHA_SCREENGUARD_MAX_CPU_DUTY of its threads' time (default 50 %), whatever the PC's speed.
        var duty = Math.Clamp(_config.ScreenGuardMaxCpuDuty, 0.1, 1.0);
        var minRest = (int)(spent * (1.0 / duty - 1.0));
        return Math.Max(Math.Max(50, minRest), intervalMs - spent);
    }

    /// <summary>Primary-monitor screenshot as JPEG (≤ 1920 px wide, q90), or null when capture fails.</summary>
    private byte[]? CaptureDesktopJpeg()
    {
        try
        {
            var capture = _services.GetService(typeof(ScreenCaptureService)) as ScreenCaptureService;
            var frame = capture?.CaptureStill(1920); // evidence: full HD (was 1600)
            if (frame is null || frame.Width <= 0 || frame.Height <= 0) return null;
            using var bgr = ToBgr(frame);
            Cv2.ImEncode(".jpg", bgr, out var jpeg, new ImageEncodingParam(ImwriteFlags.JpegQuality, 90)); // was 75
            return jpeg;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ScreenGuard: desktop screenshot for the alert failed");
            return null;
        }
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
    /// SCRFD det_10g + w600k_r50 (the face lock's models, shared LocalAppData cache): downloaded from
    /// <c>/face-models/packages/buffalo-l-det|rec</c> when missing. False = still missing (retry later).
    /// </summary>
    private async Task<bool> EnsureFaceModelsAsync(string deviceToken, CancellationToken ct)
    {
        var detPath = client.Services.FaceVerify.FacePaths.DetPath;
        var recPath = client.Services.FaceVerify.FacePaths.RecPath;
        static bool Ok(string p, long min) => File.Exists(p) && new FileInfo(p).Length >= min;
        var verified = client.Services.FaceVerify.ModelIntegrity.AlreadyVerified(detPath) &&
                       client.Services.FaceVerify.ModelIntegrity.AlreadyVerified(recPath);
        if (verified && Ok(detPath, 100_000) && Ok(recPath, 1_000_000)) return true;

        var baseUrl = (_config.ServerUrl ?? "").Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl)) return Ok(detPath, 100_000) && Ok(recPath, 1_000_000);
        client.Services.FaceVerify.FacePaths.EnsureDirectories();
        var api = new client.Services.FaceVerify.FaceApiClient(baseUrl, deviceToken);
        try
        {
            // Damaged cached copy (right size, wrong content) → deleted here and downloaded again below.
            if (!await api.VerifyCachedPackageAsync(client.Services.FaceVerify.FaceApiClient.PackageBuffaloDet, detPath, ct).ConfigureAwait(false))
                _logger.LogWarning("ScreenGuard: cached face detector was damaged — downloading it again");
            if (!await api.VerifyCachedPackageAsync(client.Services.FaceVerify.FaceApiClient.PackageBuffaloRec, recPath, ct).ConfigureAwait(false))
                _logger.LogWarning("ScreenGuard: cached face recognition model was damaged — downloading it again");
            var none = new Progress<client.Services.FaceVerify.FaceDownloadProgress>(_ => { });
            if (!Ok(detPath, 100_000))
            {
                _liveStatus = "SCREENGUARD: downloading the face detector (SCRFD det_10g)";
                _logger.LogInformation("ScreenGuard: downloading the face detector (det_10g) from the API");
                await api.DownloadDetPackageAsync(detPath, none, ct).ConfigureAwait(false);
            }
            if (!Ok(recPath, 1_000_000))
            {
                _liveStatus = "SCREENGUARD: downloading the face recognition model (w600k_r50)";
                _logger.LogInformation("ScreenGuard: downloading the face recognition model (w600k_r50) from the API");
                await api.DownloadRecPackageAsync(recPath, none, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "ScreenGuard: face model download failed — retrying later");
        }
        finally
        {
            api.Dispose();
        }
        return Ok(detPath, 100_000) && Ok(recPath, 1_000_000);
    }

    /// <summary>
    /// The employee's face as enrolled by the admin (server <c>employee_face_embeddings</c>, buffalo_l 512-D),
    /// fetched with DeviceAuth <c>GET /face-profiles/me/embeddings</c>; the face lock's recognition model
    /// (<c>w600k_r50.onnx</c>) is downloaded from <c>/face-models/packages/buffalo-l-rec</c> when missing.
    /// Server answer wins (an admin who removes the face removes it here too). Offline: the face lock's
    /// local templates, then ScreenGuard's own DPAPI copy of the last server answer. None = nobody tracked.
    /// </summary>
    private async Task<IReadOnlyList<float[]>> LoadLoginTemplatesAsync(string employeeId, string deviceToken, CancellationToken ct)
    {
        if (!_config.ScreenGuardUseLoginFace) return Array.Empty<float[]>();
        var recPath = client.Services.FaceVerify.FacePaths.RecPath;
        var baseUrl = (_config.ServerUrl ?? "").Trim().TrimEnd('/');
        client.Services.FaceVerify.FaceApiClient? api = null;
        try
        {
            if (!string.IsNullOrEmpty(baseUrl))
                api = new client.Services.FaceVerify.FaceApiClient(baseUrl, deviceToken);

            if (!File.Exists(recPath))
            {
                _logger.LogInformation("ScreenGuard: no face recognition model — nobody is tracked as the employee");
                return Array.Empty<float[]>();
            }

            if (api is not null)
            {
                try
                {
                    var resp = await api.GetEmbeddingsAsync(ct).ConfigureAwait(false);
                    var fromServer = (resp.Embeddings ?? new())
                        .Where(e => e.Vector is { Length: 512 } &&
                                    string.Equals(e.ModelId, client.Services.FaceVerify.FaceModelIds.BuffaloL, StringComparison.OrdinalIgnoreCase))
                        .Select(e => e.Vector!)
                        .ToList();
                    SaveFaceCache(employeeId, fromServer);
                    _logger.LogInformation("ScreenGuard: {Count} admin-enrolled face embedding(s) for {Emp} from the server{Note}",
                        fromServer.Count, employeeId, fromServer.Count == 0 ? " — not enrolled: nobody is tracked" : "");
                    return fromServer;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogInformation("ScreenGuard: face embeddings not reachable ({Msg}) — using the local copy", ex.Message);
                }
            }

            var local = await ReadFaceLockTemplatesAsync(employeeId, ct).ConfigureAwait(false);
            if (local.Count == 0) local = LoadFaceCache(employeeId);
            _logger.LogInformation("ScreenGuard: {Count} local face template(s) for {Emp}{Note}",
                local.Count, employeeId, local.Count == 0 ? " — nobody is tracked" : "");
            return local;
        }
        finally
        {
            api?.Dispose();
        }
    }

    private static async Task<List<float[]>> ReadFaceLockTemplatesAsync(string employeeId, CancellationToken ct)
    {
        try
        {
            using var store = new client.Services.FaceVerify.FaceBiometricStore();
            await store.InitializeAsync(ct).ConfigureAwait(false);
            var templates = await store.GetTemplatesAsync(employeeId, ct).ConfigureAwait(false);
            return templates
                .Where(t => t.Vector.Length == 512 &&
                            string.Equals(t.ModelId, client.Services.FaceVerify.FaceModelIds.BuffaloL, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Vector)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new List<float[]>();
        }
    }

    // ScreenGuard's own copy of the server embeddings (DPAPI CurrentUser, like the face lock's biometric.db).
    private static string FaceCachePath(string employeeId) =>
        Path.Combine(ScreenGuardPaths.Root, $"face_{string.Concat(employeeId.Where(char.IsLetterOrDigit))}.bin");

    private void SaveFaceCache(string employeeId, List<float[]> vectors)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var path = FaceCachePath(employeeId);
            if (vectors.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            ScreenGuardPaths.EnsureDirs();
            var plain = new byte[vectors.Count * 512 * sizeof(float)];
            for (var i = 0; i < vectors.Count; i++)
                Buffer.BlockCopy(vectors[i], 0, plain, i * 512 * sizeof(float), 512 * sizeof(float));
            File.WriteAllBytes(path, client.Services.FaceVerify.FaceDpapi.Protect(plain));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ScreenGuard: could not cache face embeddings");
        }
    }

    private static List<float[]> LoadFaceCache(string employeeId)
    {
        var list = new List<float[]>();
        if (!OperatingSystem.IsWindows()) return list;
        try
        {
            var path = FaceCachePath(employeeId);
            if (!File.Exists(path)) return list;
            var plain = client.Services.FaceVerify.FaceDpapi.Unprotect(File.ReadAllBytes(path));
            var per = 512 * sizeof(float);
            for (var off = 0; off + per <= plain.Length; off += per)
            {
                var v = new float[512];
                Buffer.BlockCopy(plain, off, v, 0, per);
                list.Add(v);
            }
        }
        catch { /* unreadable: treat as none */ }
        return list;
    }

    private DateTime? _coveredSinceUtc;
    private bool _blockedArmed = true;
    private DateTime _nextCoverLogUtc = DateTime.MinValue;

    /// <summary>
    /// True while the camera picture is covered. Covered = very dark, or almost no detail (a hand
    /// pressed on the lens is one smooth, blurry colour). After ALPHA_SCREENGUARD_CAMERA_BLOCKED_SEC
    /// of that: PERSON_ALERT reason "camera_blocked" -> ScreenGuard lock (admin unlock) + alert with
    /// the picture and the desktop. Fires once; re-arms when the camera sees again.
    /// </summary>
    private bool CheckCameraBlocked(Mat bgr, bool faceLockOpen, string employeeId, string employeeName)
    {
        // In vision-host mode this process has no engine of its own (_engine is null): the check must
        // still run, on the host's picture. It silently did nothing there before 0.0.97.
        if (!_config.ScreenGuardLockOnCameraBlocked || (_engine is null && !_hostMode)) return false;
        double mean, detail;
        try
        {
            using var gray = new Mat();
            Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
            using var small = new Mat();
            Cv2.Resize(gray, small, new OpenCvSharp.Size(160, 120), 0, 0, InterpolationFlags.Area);
            mean = Cv2.Mean(small).Val0;
            using var lap = new Mat();
            Cv2.Laplacian(small, lap, MatType.CV_64F);
            Cv2.MeanStdDev(lap, out _, out var lapStd);
            detail = lapStd.Val0 * lapStd.Val0 / 10.0; // Laplacian variance, scaled down
        }
        catch
        {
            return false;
        }

        var covered = mean < _config.ScreenGuardCameraDarkMean || detail < _config.ScreenGuardCameraBlurMax;
        if (DateTime.UtcNow >= _nextCoverLogUtc && (covered || detail < _config.ScreenGuardCameraBlurMax * 3))
        {
            _nextCoverLogUtc = DateTime.UtcNow.AddSeconds(5);
            _logger.LogInformation("ScreenGuard camera picture: brightness={Mean:F0} detail={Detail:F1} covered={Covered}",
                mean, detail, covered);
        }
        if (!covered)
        {
            _coveredSinceUtc = null;
            _blockedArmed = true;
            return false;
        }
        _coveredSinceUtc ??= DateTime.UtcNow;
        _liveStatus = "SCREENGUARD: camera covered";
        // While the face lock is open the desktop is already covered and the camera may be just
        // starting (first frames can be black) - lock only once it has stayed covered a while.
        var needSec = faceLockOpen ? Math.Max(5, _config.ScreenGuardCameraBlockedSec) : _config.ScreenGuardCameraBlockedSec;
        if (!_blockedArmed || (DateTime.UtcNow - _coveredSinceUtc.Value).TotalSeconds < needSec)
            return true;

        _blockedArmed = false;
        byte[]? jpeg = null;
        try { Cv2.ImEncode(".jpg", bgr, out jpeg, new ImageEncodingParam(ImwriteFlags.JpegQuality, 92)); }
        catch { /* the alert still goes out without the picture */ }
        _logger.LogWarning("ScreenGuard: camera covered (brightness {Mean:F0}, detail {Detail:F1}) - locking the PC", mean, detail);
        var coveredS = (DateTime.UtcNow - _coveredSinceUtc.Value).TotalSeconds;
        if (_engine is not null)
        {
            _engine.Session.LogPersonAlert("camera_blocked", 0, "", 0, jpeg, new Dictionary<string, double>
            {
                ["brightness"] = mean,
                ["detail"] = detail,
                ["covered_s"] = coveredS,
            });
            return true;
        }
        HandleEngineEvent(CameraBlockedEvent(_hostLast, jpeg, mean, detail, coveredS),
            employeeId, employeeName, _config.ClientId, act: true);
        return true;
    }

    /// <summary>Newest event of the vision host's session (its session id and presence totals).</summary>
    private SgEvent? _hostLast;
    private static readonly string FallbackSessionId = Guid.NewGuid().ToString();

    /// <summary>
    /// Same event as SgSessionTracker.LogPersonAlert("camera_blocked"), for the vision-host mode. It joins
    /// the host's session with that session's own totals, so the web's presence figures stay right.
    /// </summary>
    internal static SgEvent CameraBlockedEvent(SgEvent? hostLast, byte[]? jpeg, double mean, double detail, double coveredS) => new()
    {
        SessionId = hostLast?.SessionId is { Length: > 0 } sid ? sid : FallbackSessionId,
        Event = "PERSON_ALERT",
        PersonId = "UNKNOWN",
        FrontS = 0,
        PresentTotalS = hostLast?.PresentTotalS ?? 0,
        AbsentTotalS = hostLast?.AbsentTotalS ?? 0,
        SnapshotJpeg = jpeg,
        Payload = new System.Text.Json.Nodes.JsonObject
        {
            ["reason"] = "camera_blocked",
            ["face_count"] = 0,
            ["person_id"] = "UNKNOWN",
            ["brightness"] = Math.Round(mean, 2),
            ["detail"] = Math.Round(detail, 2),
            ["covered_s"] = Math.Round(coveredS, 2),
        },
    };

    /// <summary>Lock screen reason for an alert that locks the PC (administrator unlock).</summary>
    internal static string LockReasonFor(SgEvent ev) => ev.Event switch
    {
        "PERSON_ALERT" => ev.Payload["reason"]?.ToString() ?? "multiple_persons",
        "WRISTWATCH_ALERT" => "wristwatch",
        "EARBUDS_ALERT" => "earbuds",
        "USB_ALERT" => "usb",
        _ => "capture",
    };

    /// <summary>The newest webcam picture as JPEG (evidence for an alert the camera did not raise).</summary>
    private byte[]? LatestWebcamJpeg()
    {
        try
        {
            if (_webcam.GetLatestFrame() is not { } f) return null;
            using var bgr = ToBgr(f);
            Cv2.ImEncode(".jpg", bgr, out var jpeg, new ImageEncodingParam(ImwriteFlags.JpegQuality, 92));
            return jpeg;
        }
        catch { return null; }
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
                Reason = LockReasonFor(ev),
            });
            ScreenGuardLock.LaunchWindow();
            _nextLockPollUtc = DateTime.UtcNow.AddSeconds(10);
            _logger.LogWarning("ScreenGuard: {What} (p={P}) — PC locked until an administrator unlocks it (ref {Id})",
                LockReasonFor(ev), ev.CaptureProb, ev.Id);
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

        // The warning must stay up: relaunch it if it was closed/killed or after a restart. A killed
        // warning left the taskbar hidden: show it (only if no other lock still holds it).
        if (!ScreenGuardLock.IsWindowRunning())
        {
            client.Services.FaceVerify.TaskbarControl.RestoreIfOrphaned();
            ScreenGuardLock.LaunchWindow();
        }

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
                _ = ConfirmUnlockAsync(baseUrl, deviceToken, state.EventId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "ScreenGuard: lock status check failed (offline?) — staying locked");
        }
    }

    /// <summary>
    /// Tell the server the lock screen is gone, so the web shows "Unlocked on the PC". Best effort
    /// (3 tries): without it the web still shows "Delivered" from the answer this PC just received.
    /// An older server answers 404 / 405 and is not asked again.
    /// </summary>
    private async Task ConfirmUnlockAsync(string baseUrl, string deviceToken, string eventId)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/screen-guard/lock/{eventId}/ack");
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Device", deviceToken);
                ClientIdentityHeaders.Apply(req);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var resp = await _http.SendAsync(req, timeout.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode || (int)resp.StatusCode is >= 400 and < 500) return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "ScreenGuard: unlock confirmation not sent (try {Try})", attempt + 1);
            }
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
    }

    private bool _sessionHasFaceData;
    private DateTime _nextFaceDataRetryUtc = DateTime.MinValue;

    private void OpenSession(string employeeId, string employeeName, IReadOnlyList<float[]> loginTemplates)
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
                LoginPersonId = employeeName,
                RequireLoginFace = _config.ScreenGuardUseLoginFace,
                AsyncCapture = true,
                WatchEnabled = RuntimeFeatureFlags.ScreenGuardWatch(_config),
                EarbudsEnabled = RuntimeFeatureFlags.ScreenGuardEarbuds(_config),
            },
            dir, sessionId,
            ev => HandleEngineEvent(ev, employeeId, employeeName, machineId, act: true));
        _sessionEmployee = employeeId;
        _logger.LogInformation("ScreenGuard session started for {Emp} → {Dir} (identity: {Src}; face models on {Face}; phone models on {Phone})",
            employeeId, dir, _engine.IdentitySource, _engine.FaceDevice, _engine.Accelerator);
    }

    /// <summary>One ScreenGuard event (own engine or the vision host): desktop screenshot, lock /
    /// face lock (when <paramref name="act"/>), queue for upload.</summary>
    private void HandleEngineEvent(SgEvent ev, string employeeId, string employeeName, string machineId, bool act)
    {
        byte[]? screen = null;
        if (!act) { /* older event (tracker just started): upload only */ }
        else if (ev.Event is "WRISTWATCH_ALERT" or "EARBUDS_ALERT" or "USB_ALERT")
        {
            // Office policy: no watch, no earbuds, no USB stick at the PC. Desktop picture first
            // (before the lock covers it), then the administrator-unlock screen, like a phone.
            screen = CaptureDesktopJpeg();
            ev.SnapshotJpeg ??= LatestWebcamJpeg(); // a USB alert comes without a camera picture
            _logger.LogWarning("ScreenGuard: {What} at the PC (conf {Conf}) — locking", LockReasonFor(ev),
                ev.Payload["conf"]?.ToJsonString());
            TryLockOnAlert(ev, employeeId);
        }
        else if (ev.Event is "CAPTURE_ALERT" or "PERSON_ALERT")
        {
            // Grab the desktop BEFORE the lock window covers it: this is what was on screen
            // when the phone was pointed at it / the other person was looking.
            screen = CaptureDesktopJpeg();
            var personReason = ev.Event == "PERSON_ALERT" ? ev.Payload["reason"]?.ToString() : null;
            if (personReason is "unknown_person" or "multiple_persons"
                && OpenFaceLock(employeeId, employeeName, personReason))
            {
                // Someone who is not the signed-in employee, or more than one person: no
                // admin-only warning — the face lock opens at once and unlocks only when the
                // signed-in employee ALONE is in front of the camera (one face, matched).
                // The event is still sent to the server below.
            }
            else
            {
                TryLockOnAlert(ev, employeeId);
            }
        }
        ScreenGuardPendingStore.Enqueue(ev, employeeId, machineId, screen);
    }

    /// <summary>
    /// Unknown person / more than one person at the PC → the face lock, immediately. It unlocks only
    /// when exactly one face is in view and it is the signed-in employee (3 matching checks).
    /// Returns false when the face lock is off in Runtime Policies: an unknown person is then not
    /// locked (as before); more than one person falls back to the admin-unlock red screen.
    /// </summary>
    private bool OpenFaceLock(string employeeId, string employeeName, string reason)
    {
        try
        {
            if (!RuntimeFeatureFlags.FaceVerify(_config))
            {
                _logger.LogWarning("ScreenGuard: {Reason}, but face lock is off in Runtime Policies{Then}", reason,
                    reason == "multiple_persons" ? " — using the admin-unlock lock instead" : " — not locking");
                return reason != "multiple_persons";
            }
            _logger.LogWarning("ScreenGuard: {Reason} at the PC — opening the face lock", reason);
            client.Services.FaceVerify.FaceVerifyLauncher.TryLaunchOnSessionStart(_config,
                new client.Core.Models.EmployeeInfo { EmployeeId = employeeId, Name = employeeName },
                trigger: reason == "multiple_persons" ? "multiple_persons" : "stranger");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ScreenGuard: could not open the face lock");
            return reason != "multiple_persons";
        }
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
            _warmedUp = false; // the next session loads + warms up again
        }
    }
}
