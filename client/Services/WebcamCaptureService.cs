using System.Diagnostics;
using System.Runtime.InteropServices;
using client.Configuration;
using client.Core;
using client.Core.Abstractions;
using client.Core.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace client.Services;

/// <summary>
/// Keeps the employee's webcam active and capturing while they are logged in according
/// to their shift (mirrored by ShiftSource / ShiftUnlockGate). The camera hardware and
/// sensor LED remain ON for the shift duration, providing continuous presence awareness
/// and feeding real-time webcam frames into live-stream WebRTC viewers.
///
/// It is the single camera owner: every frame is also published to shared memory
/// (<see cref="WebcamSharedMemory"/>) so the face check reads it without opening the camera.
/// It releases the camera only for a silent update or when the face check asks for it
/// directly (<see cref="FaceCameraHandoff"/>, fallback when shared frames are unavailable). Turns off when the employee is outside their shift, logs out,
/// or during application shutdown.
/// </summary>
public sealed class WebcamCaptureService : BackgroundService
{
    private readonly ILogStore _store;
    private readonly AppConfig _config;
    private readonly ILogger<WebcamCaptureService> _logger;

    private VideoCapture? _cam;
    private WebcamSharedMemoryWriter? _shmWriter;
    private DateTime? _hostWaitSince;
    private int _consecutiveReadFails;
    private volatile bool _isWebcamActive;
    private volatile bool _isWebcamAvailable;
    private readonly object _frameGate = new();
    private ScreenFrame? _latestFrame;
    private int _frameWidth = 640;
    private int _frameHeight = 480;
    private long _framesCaptured;
    private string? _lastError;

    public WebcamCaptureService(
        ILogStore store,
        AppConfig config,
        ILogger<WebcamCaptureService> logger)
    {
        _store = store;
        _config = config;
        _logger = logger;
    }

    /// <summary>Whether a webcam device is detected and available.</summary>
    public bool IsAvailable => _isWebcamAvailable;

    /// <summary>Whether the camera is currently open and capturing frames.</summary>
    public bool IsActive => _isWebcamActive;

    /// <summary>
    /// True once this service runs its capture loop (not parked). It then owns the camera and
    /// shares every frame, so the away lock only reads those frames and never opens the camera.
    /// </summary>
    public bool IsCameraOwner { get; private set; }

    public int FrameWidth => _frameWidth;
    public int FrameHeight => _frameHeight;
    public long FramesCaptured => Interlocked.Read(ref _framesCaptured);
    public string? LastError => _lastError;

    /// <summary>
    /// Gets the most recent webcam frame formatted as BGRA for WebRTC encoding.
    /// Returns null if the webcam is not capturing.
    /// </summary>
    public ScreenFrame? GetLatestFrame(int maxWidth = 0)
    {
        lock (_frameGate)
        {
            if (_latestFrame == null) return null;
            // Native webcam is typically 640x480 or 1280x720. If maxWidth downscale is needed:
            if (maxWidth > 0 && _latestFrame.Width > maxWidth)
            {
                var scale = (double)maxWidth / _latestFrame.Width;
                var targetH = (int)(_latestFrame.Height * scale);
                // Return original if scaling not feasible or small
                return _latestFrame;
            }
            return _latestFrame;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            _logger.LogInformation("WebcamCaptureService parked: Windows-only feature");
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return;
        }

        if (client.Core.ClientProcessMode.ParkTrackingWork)
        {
            _logger.LogInformation("WebcamCaptureService parked (GUI agent)");
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return;
        }

        // Webcam monitoring off (Settings → Runtime Policies / env): wait instead of stopping for
        // good, so switching it on in the web starts the camera without restarting the tracker
        // (and ScreenGuard / live view / the away lock get their picture).
        if (!RuntimeFeatureFlags.Webcam(_config))
        {
            _logger.LogInformation("WebcamCaptureService: webcam monitoring off — waiting for it to be switched on");
            while (!RuntimeFeatureFlags.Webcam(_config))
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { return; }
            }
        }

        _logger.LogInformation("WebcamCaptureService started (fps={Fps})", _config.WebcamFps);
        IsCameraOwner = true;

        while (!ct.IsCancellationRequested)
        {
            // 0. Switched off in the web while running → free the camera and wait (no restart).
            if (!RuntimeFeatureFlags.Webcam(_config))
            {
                if (_isWebcamActive)
                    CloseCamera("webcam_switched_off");
                IsCameraOwner = false;
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
                continue;
            }
            IsCameraOwner = true;

            // 1. Camera hand-off to the face check (fallback when shared frames are unavailable).
            // FaceVerifyYield is intentionally NOT a camera kill trigger anymore because
            // the soft-lock process consumes frames from shared memory without opening the camera.
            // Also release it when the face check could not use shared frames and asked for
            // the camera directly (FaceCameraHandoff) — otherwise both would fight for it.
            // A pending update keeps the camera on (the install restarts the tracker anyway).
            if (FaceCameraHandoff.IsRequested)
            {
                if (_isWebcamActive)
                    CloseCamera("face_check_direct_camera");
                try { await Task.Delay(500, ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            // 2. Check employee login
            EmployeeInfo? emp = null;
            try
            {
                emp = await _store.GetEmployeeInfoAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WebcamCaptureService: employee info query failed");
            }

            if (emp == null || string.IsNullOrWhiteSpace(emp.EmployeeId))
            {
                if (_isWebcamActive)
                    CloseCamera("no_employee_logged_in");
                try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            // 3. Shift gate check: webcam only remains on while inside the employee's shift
            var inShift = false;
            if (RuntimeFeatureFlags.WebcamAlwaysOn(_config))
            {
                inShift = true; // 24/7: on whenever an employee is logged in
            }
            else
            try
            {
                var source = await ShiftSource.LoadAsync(emp.EmployeeId, _config, ct);
                var decision = ShiftUnlockGate.Evaluate(DateTimeOffset.UtcNow, source.Schedule, _config.FaceShiftEarlyMinutes);
                inShift = decision.Allowed;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WebcamCaptureService: shift evaluation failed (defaulting to open)");
                inShift = true; // fail-open on transient DB error
            }

            if (!inShift)
            {
                // Soft-lock face verification actively needs the camera even before shift unlock
                if (!FaceVerifyYield.ShouldYield)
                {
                    if (_isWebcamActive)
                        CloseCamera("outside_shift");
                    try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { break; }
                    continue;
                }
            }

            // 4a. Vision host (LocalSystem) owns the camera from boot: use its picture, never open
            // the camera here (no camera off/on at sign-in). Falls back below if the host stops.
            if (WebcamSharedMemoryReader.IsVisionHostActive())
            {
                if (_cam != null) CloseCamera("vision_host");
                await RunVisionHostLoopAsync(emp.EmployeeId, ct);
                continue;
            }

            // 4. Employee is logged in according to shift -> Webcam must remain ON!
            if (_cam == null || !_cam.IsOpened())
            {
                // The vision host is running but has not got the camera yet: leave it the camera
                // (up to 30 s), otherwise it could never take it from us.
                if (VisionHostStatus.Starting())
                {
                    _hostWaitSince ??= DateTime.UtcNow;
                    if (DateTime.UtcNow - _hostWaitSince < TimeSpan.FromSeconds(30))
                    {
                        try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
                        continue;
                    }
                }
                _hostWaitSince = null;
                if (!TryOpenCamera())
                {
                    // Camera not available or unplugged; wait before retry
                    try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
                    continue;
                }
            }

            // 5. Run active capture loop while conditions hold
            await RunCaptureLoopAsync(emp.EmployeeId, ct);
        }

        CloseCamera("service_stopping");
    }

    /// <summary>
    /// Asks the camera for each size from 1920x1080 down and keeps the first one it really delivers
    /// (a picture of that size). 4K is not asked: it would cost a lot of CPU for every reader.
    /// </summary>
    private void SelectLargestSize(VideoCapture cam)
    {
        var sizes = new (int W, int H)[] { (1920, 1080), (1600, 1200), (1600, 900), (1280, 960), (1280, 720), (640, 480) };
        using var probe = new Mat();
        foreach (var (w, h) in sizes)
        {
            try
            {
                cam.Set(VideoCaptureProperties.FrameWidth, w);
                cam.Set(VideoCaptureProperties.FrameHeight, h);
                var ok = false;
                for (var i = 0; i < 5 && !ok; i++) ok = cam.Read(probe) && !probe.Empty();
                if (ok && probe.Width >= w && probe.Height >= h)
                {
                    _logger.LogInformation("WebcamCaptureService: largest camera size {W}x{H}", probe.Width, probe.Height);
                    return;
                }
            }
            catch (Exception ex) { _logger.LogDebug(ex, "WebcamCaptureService: size {W}x{H} not accepted", w, h); }
        }
    }

    private bool TryOpenCamera()
    {
        try
        {
            _cam?.Dispose();
            _cam = new VideoCapture(0, VideoCaptureAPIs.DSHOW);
            if (!_cam.IsOpened())
            {
                _cam.Dispose();
                _cam = new VideoCapture(0);
            }

            if (_cam == null || !_cam.IsOpened())
            {
                _cam?.Dispose();
                _cam = null;
                _isWebcamActive = false;
                _isWebcamAvailable = false;
                _lastError = "Could not open webcam device 0";
                ClosedOnPurpose = false; // wanted it on but the camera is not there
                return false;
            }

            // Set capture dimensions. ScreenGuard v3.1 handover reads 1280x720 (small earbuds / watches need
            // the pixels). ALPHA_WEBCAM_WIDTH/HEIGHT = 0: the largest size this camera gives, up to 1080p.
            if (_config.WebcamWidth <= 0 || _config.WebcamHeight <= 0) SelectLargestSize(_cam);
            else
            {
                _cam.Set(VideoCaptureProperties.FrameWidth, _config.WebcamWidth);
                _cam.Set(VideoCaptureProperties.FrameHeight, _config.WebcamHeight);
            }
            TryBoostCameraLowLight(_cam);

            _isWebcamAvailable = true;
            _isWebcamActive = true;
            ClosedOnPurpose = false;
            _lastError = null;
            _logger.LogInformation("WebcamCaptureService: webcam opened successfully (DirectShow {W}x{H})", _cam.Get(VideoCaptureProperties.FrameWidth), _cam.Get(VideoCaptureProperties.FrameHeight));
            return true;
        }
        catch (Exception ex)
        {
            _cam?.Dispose();
            _cam = null;
            _isWebcamActive = false;
            _isWebcamAvailable = false;
            _lastError = ex.Message;
            ClosedOnPurpose = false;
            _logger.LogWarning(ex, "WebcamCaptureService: error opening webcam");
            return false;
        }
    }

    private async Task RunCaptureLoopAsync(string employeeId, CancellationToken ct)
    {
        var fps = Math.Clamp(_config.WebcamFps, 5, 30);
        var delayMs = Math.Max(20, 1000 / fps);
        var shiftRecheckInterval = 10_000L;
        var nextShiftCheckAt = Environment.TickCount64 + shiftRecheckInterval;

        using var frame = new Mat();
        using var bgra = new Mat();
        byte[]? bgraBuffer = null;

        while (!ct.IsCancellationRequested && _cam != null && _cam.IsOpened())
        {
            // Yield: silent update, or the face check asked for the camera directly.
            if (FaceCameraHandoff.IsRequested)
            {
                CloseCamera("face_check_direct_camera");
                return;
            }

            // Restrictions removed on the web for this Windows account: camera off at once (the outer
            // loop waits until they are back — RuntimeFeatureFlags.Webcam).
            if (client.Core.TrackingStop.Stopped)
            {
                CloseCamera("tracking_stopped");
                return;
            }

            // Periodic shift & session re-check
            if (Environment.TickCount64 >= nextShiftCheckAt)
            {
                nextShiftCheckAt = Environment.TickCount64 + shiftRecheckInterval;

                // Webcam monitoring switched off in the web → close; the outer loop waits.
                if (!RuntimeFeatureFlags.Webcam(_config))
                {
                    CloseCamera("webcam_switched_off");
                    return;
                }

                var curEmp = await _store.GetEmployeeInfoAsync(ct);
                if (curEmp == null || curEmp.EmployeeId != employeeId)
                {
                    CloseCamera("employee_changed_or_signed_out");
                    return;
                }

                // 24/7 mode (ALPHA_WEBCAM_ALWAYS_ON) or active soft-lock verification: keep camera active.
                if (!RuntimeFeatureFlags.WebcamAlwaysOn(_config) && !FaceVerifyYield.ShouldYield)
                {
                    var decision = ShiftUnlockGate.Evaluate(DateTimeOffset.UtcNow,
                        (await ShiftSource.LoadAsync(employeeId, _config, ct)).Schedule, _config.FaceShiftEarlyMinutes);
                    if (decision != null && !decision.Allowed)
                    {
                        _logger.LogInformation("WebcamCaptureService: shift ended for {EmpId} — turning off webcam", employeeId);
                        CloseCamera("shift_ended");
                        return;
                    }
                }
            }

            var sw = Stopwatch.StartNew();

            try
            {
                if (!_cam.Read(frame) || frame.Empty())
                {
                    _consecutiveReadFails++;
                    if (_consecutiveReadFails >= 5)
                    {
                        _logger.LogWarning("WebcamCaptureService: 5 consecutive frame read failures — reopening camera");
                        CloseCamera("frame_read_failed");
                        await Task.Delay(1000, ct);
                        return;
                    }
                    await Task.Delay(30, ct);
                    continue;
                }
                _consecutiveReadFails = 0;

                // 1. Publish to Shared Memory for out-of-process consumers (e.g. --face-verify)
                // Writes raw BGR frame from OpenCV in < 0.1ms without converting to BGRA first.
                _shmWriter ??= new WebcamSharedMemoryWriter();
                if (!_shmWriter.IsReady)
                {
                    // Mapping could not be created (rare): retry on a later frame, never crash capture.
                    _shmWriter.Dispose();
                    _shmWriter = null;
                }
                else
                {
                    _shmWriter.WriteFrame(frame.Width, frame.Height, frame.Data, (int)frame.Step(), isBgra: false);
                }

                // 2. Convert BGR (camera native) to BGRA (ScreenFrame / VP8 encoder format)
                Cv2.CvtColor(frame, bgra, ColorConversionCodes.BGR2BGRA);
                var w = bgra.Width;
                var h = bgra.Height;
                _frameWidth = w;
                _frameHeight = h;

                var byteCount = w * h * 4;
                if (bgraBuffer == null || bgraBuffer.Length != byteCount)
                    bgraBuffer = new byte[byteCount];

                Marshal.Copy(bgra.Data, bgraBuffer, 0, byteCount);

                var screenFrame = new ScreenFrame
                {
                    Bgra = bgraBuffer,
                    Width = w,
                    Height = h,
                    TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                };

                lock (_frameGate)
                {
                    _latestFrame = screenFrame;
                }
                Interlocked.Increment(ref _framesCaptured);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "WebcamCaptureService: exception in capture loop");
                CloseCamera("capture_exception");
                await Task.Delay(1000, ct);
                return;
            }

            sw.Stop();
            var remainingDelay = delayMs - (int)sw.ElapsedMilliseconds;
            if (remainingDelay > 0)
            {
                try { await Task.Delay(remainingDelay, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>
    /// Vision-host mode: copy the host's frames into <see cref="GetLatestFrame"/> (ScreenGuard, live
    /// view) at the configured rate. Returns when the employee / shift / switches say stop (the outer
    /// loop decides again) or when the host's picture is gone for 3 s (the outer loop then opens the
    /// camera itself). Same-session readers already read the host's channel directly.
    /// </summary>
    private async Task RunVisionHostLoopAsync(string employeeId, CancellationToken ct)
    {
        var fps = Math.Clamp(_config.WebcamFps, 5, 30);
        var delayMs = Math.Max(20, 1000 / fps);
        var nextCheckAt = Environment.TickCount64 + 10_000;
        var lastFrameAt = Environment.TickCount64;
        using var reader = new WebcamSharedMemoryReader();
        using var bgra = new Mat();
        byte[]? buffer = null;
        _logger.LogInformation("WebcamCaptureService: using the vision host's camera picture");
        _isWebcamAvailable = true;
        ClosedOnPurpose = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (client.Core.TrackingStop.Stopped) { CloseCamera("tracking_stopped"); return; }
                if (Environment.TickCount64 >= nextCheckAt)
                {
                    nextCheckAt = Environment.TickCount64 + 10_000;
                    if (!RuntimeFeatureFlags.Webcam(_config)) { CloseCamera("webcam_switched_off"); return; }
                    var curEmp = await _store.GetEmployeeInfoAsync(ct);
                    if (curEmp == null || curEmp.EmployeeId != employeeId) { CloseCamera("employee_changed_or_signed_out"); return; }
                    if (!RuntimeFeatureFlags.WebcamAlwaysOn(_config) && !FaceVerifyYield.ShouldYield)
                    {
                        var decision = ShiftUnlockGate.Evaluate(DateTimeOffset.UtcNow,
                            (await ShiftSource.LoadAsync(employeeId, _config, ct)).Schedule, _config.FaceShiftEarlyMinutes);
                        if (decision != null && !decision.Allowed) { CloseCamera("outside_shift"); return; }
                    }
                }

                var sw = Stopwatch.StartNew();
                if (reader.TryReadLatest(out var frame, 2000) && frame != null && reader.LastFromVisionHost)
                {
                    using (frame)
                    {
                        lastFrameAt = Environment.TickCount64;
                        Cv2.CvtColor(frame, bgra, ColorConversionCodes.BGR2BGRA);
                        var w = bgra.Width;
                        var h = bgra.Height;
                        _frameWidth = w;
                        _frameHeight = h;
                        var byteCount = w * h * 4;
                        if (buffer == null || buffer.Length != byteCount) buffer = new byte[byteCount];
                        Marshal.Copy(bgra.Data, buffer, 0, byteCount);
                        var screenFrame = new ScreenFrame
                        {
                            Bgra = buffer,
                            Width = w,
                            Height = h,
                            TimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        };
                        lock (_frameGate) _latestFrame = screenFrame;
                        _isWebcamActive = true;
                        Interlocked.Increment(ref _framesCaptured);
                    }
                }
                else
                {
                    frame?.Dispose();
                    if (Environment.TickCount64 - lastFrameAt > 3000)
                    {
                        _logger.LogWarning("WebcamCaptureService: the vision host's picture stopped — opening the camera here");
                        CloseCamera("vision_host_lost");
                        return;
                    }
                }

                var rest = delayMs - (int)sw.ElapsedMilliseconds;
                if (rest > 0) await Task.Delay(rest, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WebcamCaptureService: vision host frames failed");
            CloseCamera("capture_exception");
        }
    }

    /// <summary>Reasons this service closes the camera itself (everything else = the camera failed).</summary>
    private static readonly HashSet<string> OnPurposeReasons = new(StringComparer.Ordinal)
    {
        "no_employee_logged_in", "outside_shift", "employee_changed_or_signed_out", "webcam_switched_off",
        "face_check_direct_camera", "service_stopping", "service_disposed", "vision_host",
    };

    /// <summary>
    /// The camera is off because this service closed it on purpose (no employee, outside the shift,
    /// switched off in the web, handed to the face check, shutting down) — not because it failed.
    /// The away lock only raises a "camera turned off" alert when this is false.
    /// </summary>
    public bool ClosedOnPurpose { get; private set; } = true;

    private void CloseCamera(string reason)
    {
        ClosedOnPurpose = OnPurposeReasons.Contains(reason);
        lock (_frameGate)
        {
            _latestFrame = null;
        }

        _isWebcamActive = false;
        _shmWriter?.Dispose();
        _shmWriter = null;

        if (_cam != null)
        {
            try
            {
                _cam.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "WebcamCaptureService: exception disposing VideoCapture");
            }
            _cam = null;
            _logger.LogInformation("WebcamCaptureService: webcam closed ({Reason})", reason);
        }
    }

    public override void Dispose()
    {
        CloseCamera("service_disposed");
        base.Dispose();
    }

    private static void TryBoostCameraLowLight(VideoCapture cam)
    {
        try
        {
            cam.Set(VideoCaptureProperties.AutoExposure, 0.75);
            cam.Set(VideoCaptureProperties.Brightness, Math.Max(cam.Get(VideoCaptureProperties.Brightness), 0.55));
            cam.Set(VideoCaptureProperties.Gain, Math.Max(cam.Get(VideoCaptureProperties.Gain), 0.4));
            cam.Set(VideoCaptureProperties.Contrast, Math.Max(cam.Get(VideoCaptureProperties.Contrast), 0.45));
        }
        catch
        {
            // Ignore camera driver quirks
        }
    }
}
