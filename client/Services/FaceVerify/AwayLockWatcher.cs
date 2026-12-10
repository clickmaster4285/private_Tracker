using System.Runtime.InteropServices;
using client.Configuration;
using client.Core;
using client.Core.Abstractions;
using client.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace client.Services.FaceVerify;

/// <summary>
/// Away lock: the SIGNED-IN employee is not at the PC for <c>ALPHA_FACE_AWAY_LOCK_SEC</c> seconds
/// (web: PC detail page; default 60 on Face Gate PCs) → the face lock screen covers the desktop;
/// it opens again by itself as soon as that employee's face is recognised. Apps are NOT closed.
///
/// Once a second it checks WHO is at the camera (same model + CIIS face prints as the face lock):
///   • the employee's own face            → present
///   • a DIFFERENT face for ~6 seconds    → lock at once
///   • no face / unclear                  → counts towards the away time (keyboard / mouse use is
///                                          ignored: only the employee's face keeps the PC open).
///
/// One camera owner at a time (no camera off → on):
///   • webcam monitoring running → <see cref="WebcamCaptureService"/> owns the camera; this watcher
///     only reads its shared frames and simply waits while they are late. It never asks for the
///     camera, so the live view / ScreenGuard keep their picture.
///   • webcam monitoring off → this watcher opens the camera itself and shares the frames with
///     the face lock screen.
/// </summary>
public sealed class AwayLockWatcher : BackgroundService
{
    /// <summary>No shared frame for this long → "camera unreadable": never lock blindly.</summary>
    private static readonly TimeSpan FrameLiveFor = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The picture stopped this long while the camera should be on (unplugged, disabled, privacy
    /// switch, taken by another app) → lock the screen at once and raise a "camera off" alert.
    /// </summary>
    private static readonly TimeSpan CameraLostAfter = TimeSpan.FromSeconds(3);

    /// <summary>The employee's own face: same bar as the Face Gate / face lock.</summary>
    private const double OwnerThreshold = 0.6;
    /// <summary>Below this the face is clearly someone else (the employee's own frames score above ~0.4).</summary>
    private const double StrangerBelow = 0.35;
    /// <summary>Checks of a clearly different face before locking: 1 = lock on the first one, no wait.</summary>
    private const int StrangerChecks = 1;
    /// <summary>How often the camera picture is checked for who is there.</summary>
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMilliseconds(500);

    private enum Seen { NoFace, Owner, Stranger, Unknown }

    private DateTime _nextTemplateRetry = DateTime.MinValue;

    private readonly AppConfig _config;
    private readonly ILogStore _store;
    private readonly WebcamCaptureService _webcam;
    private readonly ILogger<AwayLockWatcher> _logger;

    public AwayLockWatcher(AppConfig config, ILogStore store, WebcamCaptureService webcam, ILogger<AwayLockWatcher> logger)
    {
        _config = config;
        _store = store;
        _webcam = webcam;
        _logger = logger;
    }

    /// <summary>The tracker's webcam monitoring holds the camera → only read its frames.</summary>
    private bool WebcamMonitoringOwnsCamera() => _webcam.IsCameraOwner && RuntimeFeatureFlags.Webcam(_config);

    /// <summary>Seconds without a face before locking; 0 = off.</summary>
    private static int AwaySeconds()
    {
        // Set in the web (PC detail page) → wins.
        if (RuntimeFeatureFlags.AwayLockSeconds is { } web) return web <= 0 ? 0 : Math.Clamp(web, 5, 3600);
        var env = Environment.GetEnvironmentVariable("ALPHA_FACE_AWAY_LOCK_SEC");
        if (int.TryParse(env, out var s)) return s <= 0 ? 0 : Math.Clamp(s, 15, 3600);
        return RuntimeFeatureFlags.FaceGateOn ? 60 : 0;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        // The --gui window process parks tracking work; the --background tracker runs the away
        // lock. Two watchers would fight over the camera.
        if (ClientProcessMode.ParkTrackingWork)
        {
            _logger.LogInformation("AwayLockWatcher parked (GUI agent)");
            return;
        }
        // Face lock after an update first (the update screen is waiting for it), then settle.
        for (var i = 0; i < 20 && !ct.IsCancellationRequested; i++)
        {
            await LockAfterUpdateAsync(ct);
            try { await Task.Delay(TimeSpan.FromSeconds(1), ct); } catch { return; }
        }

        FaceRecognitionEngine? engine = null;
        WebcamSharedMemoryWriter? writer = null;
        var engineSharedOnly = false;
        var lastFace = DateTime.UtcNow;
        var lastCheck = DateTime.MinValue;
        var lastFrameAt = DateTime.MinValue;
        var waitingLogged = false;
        var strangerStreak = 0;
        var identifies = false;       // employee's face prints loaded (else: any face counts)
        var engineEmployee = "";
        var engineAt = DateTime.MinValue;
        var forcedDirect = false;     // the shared picture never came → we opened the camera ourselves
        var forcedAt = DateTime.MinValue;
        var lastOwnerAt = DateTime.UtcNow; // the employee's OWN face last confirmed
        var cameraAlerted = false;         // this camera outage was already locked + reported
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Just updated on a Face Gate PC: the update screen is covering the desktop -
                // put the face lock up (once) so it can go away.
                await LockAfterUpdateAsync(ct);

                var limit = AwaySeconds();
                if (limit == 0 || !RuntimeFeatureFlags.FaceVerify(_config))
                {
                    WriteStatus(client.Core.TrackingStop.Stopped ? "off (restrictions removed by an administrator)"
                        : limit == 0 ? "off (0 seconds in the web)" : "off (face lock is off)");
                    Release(ref engine, ref writer); // away lock off → camera free
                    lastFace = DateTime.UtcNow;
                    await Delay(TimeSpan.FromSeconds(3), ct);
                    continue;
                }

                // Who owns the camera can change (webcam monitoring switched in the web): rebuild
                // the engine for the new owner instead of both holding it.
                if (forcedDirect && DateTime.UtcNow - forcedAt > TimeSpan.FromMinutes(10))
                    forcedDirect = false; // try the tracker's webcam picture again now and then
                var sharedOnly = WebcamMonitoringOwnsCamera() && !forcedDirect;
                if (engine != null && engineSharedOnly != sharedOnly)
                {
                    _logger.LogInformation("Away lock: camera owner changed — {Mode}",
                        sharedOnly ? "reading the tracker's webcam frames" : "opening the camera itself");
                    Release(ref engine, ref writer);
                    if (!sharedOnly) await Delay(TimeSpan.FromSeconds(2), ct); // let the tracker close it
                }

                // Another employee signed in, or their face prints arrived after the start → rebuild.
                if (DateTime.UtcNow >= _employeeCheckedUntil)
                {
                    _employeeId = await CurrentEmployeeAsync(ct);
                    _employeeCheckedUntil = DateTime.UtcNow.AddMinutes(1);
                }
                var employeeId = _employeeId;
                if (engine != null && employeeId != engineEmployee)
                {
                    Release(ref engine, ref writer);
                }
                else if (engine != null && !identifies && DateTime.UtcNow >= _nextTemplateRetry)
                {
                    _nextTemplateRetry = DateTime.UtcNow.AddMinutes(5);
                    if (await HasTemplatesAsync(employeeId, ct)) Release(ref engine, ref writer);
                }

                if (engine == null)
                {
                    (engine, identifies) = await TryCreateEngineAsync(sharedOnly, employeeId, ct);
                    engineEmployee = employeeId;
                    strangerStreak = 0;
                    engineSharedOnly = sharedOnly;
                    engineAt = DateTime.UtcNow;
                    lastFrameAt = DateTime.MinValue;
                    waitingLogged = false;
                    if (engine == null)
                    {
                        WriteStatus("not working: camera or face models not available (retrying every 30 s)");
                        lastFace = DateTime.UtcNow; // no camera / models → never lock blindly
                        await Delay(TimeSpan.FromSeconds(30), ct);
                        continue;
                    }
                }

                // Read the newest picture. When this watcher owns the camera it also shares it, so
                // the lock screen (another process) reads these frames instead of re-opening the
                // camera: no camera off / on when the screen locks or unlocks.
                if (PumpFrame(engine, ref writer))
                {
                    lastFrameAt = DateTime.UtcNow;
                    waitingLogged = false;
                }
                var frameLive = DateTime.UtcNow - lastFrameAt < FrameLiveFor;
                if (!frameLive && sharedOnly && !waitingLogged && lastFrameAt != DateTime.MinValue)
                {
                    waitingLogged = true;
                    _logger.LogInformation("Away lock: waiting for the tracker's webcam frames (not locking meanwhile)");
                }

                // Camera lost while the employee works (unplugged, disabled, privacy switch, another
                // app took it): lock at once + alert. Not before the first picture, not when the
                // tracker closed it on purpose (no employee, outside shift, switched off in the web,
                // handed to the face check) and not during an update.
                if (frameLive)
                {
                    cameraAlerted = false;
                }
                else if (!cameraAlerted && lastFrameAt != DateTime.MinValue
                         && DateTime.UtcNow - lastFrameAt >= CameraLostAfter
                         && !(engineSharedOnly && _webcam.ClosedOnPurpose)
                         && !UpdatePriority.ShouldYield)
                {
                    cameraAlerted = true;
                    var secs = (int)(DateTime.UtcNow - lastFrameAt).TotalSeconds;
                    _logger.LogWarning("Away lock: camera picture stopped for {Sec}s — locking the screen and raising an alert", secs);
                    WriteStatus("LOCKED — camera turned off", force: true);
                    await LockAsync(ct, trigger: "camera_off");
                    _ = ReportCameraOffAsync(employeeId,
                        $"The camera stopped while {(string.IsNullOrEmpty(employeeId) ? "an employee" : employeeId)} was signed in " +
                        $"(no picture for {secs} s{(engineSharedOnly && !string.IsNullOrEmpty(_webcam.LastError) ? "; " + _webcam.LastError : "")}). Screen locked.");
                }

                // The tracker's webcam picture is not coming (camera busy / failed to open): don't
                // wait forever without locking — open the camera ourselves.
                if (sharedOnly && !frameLive
                    && DateTime.UtcNow - (lastFrameAt > engineAt ? lastFrameAt : engineAt) > TimeSpan.FromSeconds(10))
                {
                    _logger.LogWarning("Away lock: no picture from the tracker's webcam for 10 s — opening the camera itself");
                    WriteStatus("tracker's webcam gave no picture — opening the camera directly");
                    Release(ref engine, ref writer);
                    forcedDirect = true;
                    forcedAt = DateTime.UtcNow;
                    await Delay(TimeSpan.FromSeconds(1), ct);
                    continue;
                }

                var paused = FaceVerifySession.IsVerifyProcessRunning()   // the lock screen is up
                             || IsDesktopLocked();                         // Windows lock screen
                if (paused)
                {
                    WriteStatus(FaceVerifySession.IsVerifyProcessRunning() ? "lock screen is up" : "Windows is locked");
                    lastFace = DateTime.UtcNow; // start counting again afterwards
                }
                else if (DateTime.UtcNow - lastCheck >= CheckEvery)
                {
                    var sinceLastCheck = lastCheck == DateTime.MinValue ? TimeSpan.Zero : DateTime.UtcNow - lastCheck;
                    lastCheck = DateTime.UtcNow;
                    // No lock screen up: a lock that died without restoring the taskbar → show it.
                    TaskbarControl.RestoreIfOrphaned();
                    var who = frameLive ? WhoIsThere(engine, identifies) : Seen.Unknown; // no live picture → can't tell
                    switch (who)
                    {
                        case Seen.Owner:
                            lastOwnerAt = DateTime.UtcNow;
                            lastFace = DateTime.UtcNow;
                            strangerStreak = 0;
                            break;
                        case Seen.Unknown:          // no fresh picture / check failed → never lock blindly,
                            // but PAUSE the away count instead of restarting it: a late picture or a slow
                            // face check used to reset the 10 s to zero every time, so a PC whose camera
                            // pictures arrive unevenly locked very late or never. (A real camera outage
                            // has its own lock above: "camera turned off".)
                            if (sinceLastCheck > TimeSpan.Zero && sinceLastCheck < TimeSpan.FromSeconds(30))
                                lastFace += sinceLastCheck;
                            else
                                lastFace = DateTime.UtcNow;
                            strangerStreak = 0;
                            break;
                        case Seen.Stranger:
                            strangerStreak++;
                            break;
                        default:                    // no face / unclear
                            strangerStreak = 0;
                            break;
                    }
                    // Face only: keyboard / mouse use does NOT keep the PC open.

                    var away = (int)(DateTime.UtcNow - lastFace).TotalSeconds;
                    var cam = engineSharedOnly ? "tracker's webcam" : "own camera";
                    WriteStatus(who switch
                    {
                        Seen.Owner => $"watching — employee at the PC ({cam})",
                        Seen.Unknown => $"waiting for a camera picture ({cam}) — not locking meanwhile",
                        Seen.Stranger => $"DIFFERENT PERSON {strangerStreak}/{StrangerChecks} ({cam})",
                        _ => $"watching — no employee face for {away}/{limit} s ({cam})",
                    } + (identifies ? "" : " [no face prints yet: any face counts]"));

                    if (strangerStreak >= StrangerChecks)
                    {
                        WriteStatus("LOCKED — different person at the PC", force: true);
                        _logger.LogWarning("Away lock: a different person is at the PC — locking until the employee is back");
                        await LockAsync(ct, trigger: "stranger");
                        _ = ReportAlertAsync("unknown_person", "high", employeeId,
                            "A different person was at the PC (not the signed-in employee). Screen locked with the face lock.");
                        lastFace = DateTime.UtcNow;
                        strangerStreak = 0;
                    }
                    else if (DateTime.UtcNow - lastFace >= TimeSpan.FromSeconds(limit))
                    {
                        _logger.LogInformation("Away lock: employee not at the PC for {Sec}s — locking until they are back", limit);
                        WriteStatus($"LOCKED — employee away for {limit} s", force: true);
                        await LockAsync(ct);
                        _ = ReportAlertAsync("screen_locked", "low", employeeId,
                            $"Nobody at the PC for {limit} s. Screen locked with the face lock.");
                        lastFace = DateTime.UtcNow;
                    }
                }

                await Delay(TimeSpan.FromMilliseconds(80), ct); // ~12 frames a second for the lock screen
            }
        }
        finally
        {
            Release(ref engine, ref writer);
        }
    }

    /// <summary>Read the newest camera frame (true = got one); publish it when we own the camera.</summary>
    private static bool PumpFrame(FaceRecognitionEngine engine, ref WebcamSharedMemoryWriter? writer)
    {
        try
        {
            if (!engine.TryGrabPreview(out var m) || m == null) return false;
            using (m)
            {
                if (m.Empty()) return false;
                if (engine.UsingSharedFrames) return true;
                writer ??= new WebcamSharedMemoryWriter();
                if (!writer.IsReady)
                {
                    writer.Dispose();
                    writer = null;
                    return true;
                }
                writer.WriteFrame(m.Width, m.Height, m.Data, (int)m.Step(), isBgra: false);
                return true;
            }
        }
        catch
        {
            return false; // next frame
        }
    }

    private static void Release(ref FaceRecognitionEngine? engine, ref WebcamSharedMemoryWriter? writer)
    {
        try { writer?.Dispose(); } catch { /* ignore */ }
        writer = null;
        DisposeEngine(ref engine);
    }

    private string _updateMarkerHandled = "";
    private string _employeeId = "";
    private DateTime _employeeCheckedUntil = DateTime.MinValue;

    private string _lastStatus = "";
    private DateTime _lastStatusAt = DateTime.MinValue;

    /// <summary>
    /// %LocalAppData%\AlphaAITracker\away_lock_status.json — the DLP service reads it and sends it
    /// to the server with the PC status (PC detail page), so the away lock can be checked remotely.
    /// </summary>
    internal static string StatusPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlphaAITracker", "away_lock_status.json");

    private void WriteStatus(string state, bool force = false)
    {
        // Counters change every second: write on a real change of state, or every 10 s.
        var key = new string(state.Where(ch => !char.IsDigit(ch)).ToArray());
        if (!force && key == _lastStatus && DateTime.UtcNow - _lastStatusAt < TimeSpan.FromSeconds(10)) return;
        _lastStatus = key;
        _lastStatusAt = DateTime.UtcNow;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatusPath)!);
            var json = System.Text.Json.JsonSerializer.Serialize(new { state, at = DateTimeOffset.UtcNow });
            File.WriteAllText(StatusPath + ".tmp", json);
            File.Move(StatusPath + ".tmp", StatusPath, overwrite: true);
        }
        catch { /* best effort */ }
    }

    /// <summary>
    /// The service writes dlp\update_cover.on ("time|windows user") before an update on Face Gate
    /// PCs. The new tracker of that user opens the face lock once ("update").
    /// </summary>
    private async Task LockAfterUpdateAsync(CancellationToken ct)
    {
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(RuntimeFeatureFlags.FlagsFilePath)!, "update_cover.on");
            if (!File.Exists(path)) return;
            var text = File.ReadAllText(path).Trim();
            if (text == _updateMarkerHandled) return;
            var parts = text.Split('|');
            if (parts.Length < 2 || !string.Equals(parts[1], Environment.UserName, StringComparison.OrdinalIgnoreCase))
            {
                _updateMarkerHandled = text;
                return;
            }
            if (!RuntimeFeatureFlags.FaceVerify(_config)) { _updateMarkerHandled = text; return; }
            if (FaceVerifySession.IsVerifyProcessRunning()) { _updateMarkerHandled = text; return; }
            var info = await _store.GetEmployeeInfoAsync(ct);
            if (info == null || string.IsNullOrWhiteSpace(info.EmployeeId)) return; // retry: not signed in yet
            _updateMarkerHandled = text;
            _logger.LogInformation("Updated: opening the face lock before the update screen goes away");
            FaceVerifyLauncher.TryLaunchOnSessionStart(_config, info, trigger: "update");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Face lock after update skipped");
        }
    }

    private async Task LockAsync(CancellationToken ct, string trigger = "away")
    {
        try
        {
            var info = await _store.GetEmployeeInfoAsync(ct);
            if (info == null || string.IsNullOrWhiteSpace(info.EmployeeId)) return;
            FaceVerifyLauncher.TryLaunchOnSessionStart(_config, info, trigger: trigger);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Away lock: could not show the face lock");
        }
    }

    /// <summary>
    /// "Camera turned off" alert → the DLP service, which posts it with the PC's own token
    /// (works whoever is signed in). It shows in the web under Security &amp; DLP → DLP Alerts.
    /// </summary>
    private Task ReportCameraOffAsync(string employeeId, string detail) =>
        ReportAlertAsync("camera_off", "high", employeeId, detail, _logger);

    /// <summary>Any security alert → the DLP service, which posts it with the PC's own token.</summary>
    internal static async Task ReportAlertAsync(string type, string severity, string employeeId, string detail, ILogger? logger = null)
    {
        // Restrictions removed on the web for this Windows account: no alerts from this session.
        if (client.Core.TrackingStop.Stopped) return;
        try
        {
            var (ok, body) = await DlpPipeClient.SendAsync(
                new { op = "SecurityAlert", type, severity, employeeId, detail },
                connectTimeoutMs: 3_000, responseTimeoutMs: 10_000);
            if (!ok || !body.Contains("\"ok\":true", StringComparison.Ordinal))
                logger?.LogWarning("{Type} alert not accepted by the DLP service: {Body}", type, body);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "{Type} alert could not be sent", type);
        }
    }

    /// <summary>Who is at the camera now.</summary>
    private static Seen WhoIsThere(FaceRecognitionEngine engine, bool identifies)
    {
        try
        {
            var r = engine.CompareLatest(); // frames are pumped continuously
            r.PreviewBgr?.Dispose();
            var d = r.Detail ?? "";
            if (d == "no_face") return Seen.NoFace;
            if (d is "camera_frame_empty" or "engine_not_ready" || d.StartsWith("detect_error", StringComparison.Ordinal))
                return Seen.Unknown;
            if (!identifies) return Seen.Owner; // no face prints on this PC yet: any face counts
            if (r.Score >= OwnerThreshold) return Seen.Owner;
            if (d == "failed" && r.Score > 0 && r.Score < StrangerBelow) return Seen.Stranger;
            return Seen.NoFace; // several faces, blurred, turned away, in between → not confirmed
        }
        catch
        {
            return Seen.Unknown;
        }
    }

    private async Task<string> CurrentEmployeeAsync(CancellationToken ct)
    {
        try { return (await _store.GetEmployeeInfoAsync(ct))?.EmployeeId ?? ""; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return ""; }
    }

    private static async Task<List<LocalFaceTemplate>> LoadTemplatesAsync(string employeeId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(employeeId)) return new List<LocalFaceTemplate>();
        try
        {
            using var store = new FaceBiometricStore();
            await store.InitializeAsync(ct); // opens faceiometric.db (without this: always empty)
            return (await store.GetTemplatesAsync(employeeId, ct))
                .Where(t => t.Vector is { Length: > 0 }).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new List<LocalFaceTemplate>();
        }
    }

    private static async Task<bool> HasTemplatesAsync(string employeeId, CancellationToken ct) =>
        (await LoadTemplatesAsync(employeeId, ct)).Count > 0;

    /// <param name="sharedOnly">true: never open the camera, only read the tracker's frames.</param>
    /// <returns>The engine, and whether it knows the employee's face (else presence only).</returns>
    private async Task<(FaceRecognitionEngine?, bool)> TryCreateEngineAsync(bool sharedOnly, string employeeId, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(FacePaths.DetPath) || !File.Exists(FacePaths.RecPath)) return (null, false);
            var templates = await LoadTemplatesAsync(employeeId, ct);
            var identifies = templates.Count > 0;
            if (!identifies)
            {
                _logger.LogInformation("Away lock: no face prints for {Emp} on this PC yet — any face counts until they sync", employeeId);
                _nextTemplateRetry = DateTime.UtcNow.AddMinutes(5);
                templates = new List<LocalFaceTemplate>
                {
                    new() { EmployeeId = "", PoseId = null, Vector = Enumerable.Repeat(1f, 512).ToArray() },
                };
            }
            var e = new FaceRecognitionEngine { SharedFramesOnly = sharedOnly, IgnoreDistance = true };
            await Task.Run(() => e.Initialize(templates, OwnerThreshold, floor: OwnerThreshold, ownerMargin: 0), ct);
            return (e, identifies);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Away lock: camera / face models not ready");
            return (null, false);
        }
    }

    private static void DisposeEngine(ref FaceRecognitionEngine? engine)
    {
        try { engine?.Dispose(); } catch { /* ignore */ }
        engine = null;
    }

    private static async Task Delay(TimeSpan t, CancellationToken ct)
    {
        try { await Task.Delay(t, ct); } catch (OperationCanceledException) { }
    }

    // ── Keyboard / mouse activity in this Windows session ──

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);

    private static double SecondsSinceInput()
    {
        var lii = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref lii)) return double.MaxValue;
        return unchecked((uint)Environment.TickCount - lii.dwTime) / 1000.0;
    }

    // ── Windows lock screen detection: the input desktop is not "Default" while locked ──

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex, char[] pvInfo, int nLength, out int lpnLengthNeeded);

    private const uint DesktopReadObjects = 0x0001;
    private const int UoiName = 2;

    private static bool IsDesktopLocked()
    {
        var h = OpenInputDesktop(0, false, DesktopReadObjects);
        if (h == IntPtr.Zero) return true; // Winlogon / secure desktop
        try
        {
            var buf = new char[256];
            if (!GetUserObjectInformation(h, UoiName, buf, buf.Length * 2, out _)) return false;
            var name = new string(buf).TrimEnd('\0');
            return !string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(h);
        }
    }
}
