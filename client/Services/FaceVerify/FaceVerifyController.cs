using client.Configuration;
using client.Core;
using Microsoft.Data.Sqlite;
using OpenCvSharp;

namespace client.Services.FaceVerify;

/// <summary>
/// Avalonia-free verification controller for the WinForms soft-locker.
/// Local-only for camera match; downloads ONNX models only when missing (with ETA).
/// First-mode never enqueues verify events.
/// </summary>
public sealed class FaceVerifyController : IDisposable
{
    public const int FirstPoseSkipAfterFails = 10;

    private readonly CancellationTokenSource _cts = new();
    private FaceBiometricStore? _store;
    private FaceRecognitionEngine? _engine;
    private FaceVerifySession? _session;
    private string _mode = "simple";
    private IReadOnlyList<string> _poseQueue = Array.Empty<string>();
    private int _poseIndex;
    private int _poseFailStreak;
    private bool _requireHeadTurn;
    private string _challengeGesture = ""; // "left" | "right" | "nod", chosen at random per unlock

    /// <summary>Directional liveness prompt for the chosen random gesture.</summary>
    private string GesturePrompt() => _challengeGesture switch
    {
        "left" => "Liveness check: slowly turn your head to your LEFT.",
        "right" => "Liveness check: slowly turn your head to your RIGHT.",
        "nod" => "Liveness check: slowly nod your head down, then up.",
        _ => "Look at the camera and slowly turn your head left, then right.",
    };
    private bool _frontVerifiedThisRun;
    private double _effectiveThreshold = 0.8;
    private const double FaceGateUnlockThreshold = 0.6;
    private IReadOnlyList<LocalFaceSample> _samples = Array.Empty<LocalFaceSample>();
    private bool _allowClose;
    /// <summary>When the camera picture went missing (null = picture is there).</summary>
    private DateTime? _noPictureSince;
    private bool _running;

    public string StatusTitle { get; private set; } = "Face verification";
    public string StatusDetail { get; private set; } = "Preparing the face check.";
    public string ReferenceImagePath { get; private set; } = "";

    /// <summary>Why this lock opened (banner at the top of the lock screen). Empty = no banner.</summary>
    public string ReasonTitle { get; private set; } = "";
    public string ReasonDetail { get; private set; } = "";
    /// <summary>Warning (red) vs. routine (blue) banner.</summary>
    public bool ReasonIsWarning { get; private set; }
    /// <summary>true while <see cref="StatusDetail"/> describes a face-check problem (more than one person, too far, not matched…).</summary>
    public bool StatusIsProblem { get; private set; }

    /// <summary>Banner text for each way the face lock can be opened (FaceVerifySession.Trigger).</summary>
    internal static (string Title, string Detail, bool Warning) DescribeTrigger(string? trigger) => (trigger ?? "") switch
    {
        "multiple_persons" => ("MORE THAN ONE PERSON DETECTED",
            "More than one person was in front of this screen. Only you may be at the camera. "
            + "The screen unlocks once only your face is visible to the camera.", true),
        "stranger" => ("UNKNOWN PERSON DETECTED",
            "Someone who is not the signed-in officer was in front of this screen. "
            + "The screen unlocks once the camera recognises your face.", true),
        "away" => ("YOU LEFT THE PC",
            "Your face was not seen for a while, so the screen was locked. Look at the camera to continue.", false),
        "camera_off" => ("CAMERA NOT AVAILABLE",
            "The camera stopped sending a picture, so the screen was locked. Make sure the camera is connected, "
            + "switched on and not covered.", true),
        "update" => ("FACE CHECK AFTER UPDATE",
            "The tracker was just updated. Look at the camera to confirm it is you.", false),
        "unlock" => ("WELCOME BACK",
            "The PC was unlocked. Look at the camera to confirm it is you.", false),
        "login" or "boot" or "supervisor" => ("CAU SECURE LOGIN",
            "Every sign-in is confirmed with your face. Look at the camera.", false),
        _ => ("FACE CHECK REQUIRED", "Look at the camera to confirm it is you.", false),
    };
    public bool AllowClose => _allowClose;
    public string Mode => _mode;
    public double EffectiveThreshold => _effectiveThreshold;

    /// <summary>True while ONNX packages are downloading.</summary>
    public bool ShowDownloadProgress { get; private set; }
    public double DownloadFraction { get; private set; }
    public string DownloadMeta { get; private set; } = "";
    public bool DownloadIndeterminate { get; private set; } = true;

    public event Action? Changed;
    public event Action? Completed;
    /// <summary>Match-cycle result (status / streak). Preview UI should use <see cref="PreviewFrame"/>.</summary>
    public event Action<FaceMatchResult>? FrameProcessed;
    /// <summary>Smooth camera frames (~15 fps). Subscriber owns and must Dispose the Mat.</summary>
    public event Action<Mat>? PreviewFrame;

    public async Task StartAsync()
    {
        if (_running) return;
        _running = true;
        // Restrictions removed on the web for this Windows account → close (no verification).
        _ = Task.Run(WatchTrackingStopAsync);
        try
        {
            StatusTitle = "Face verification";
            StatusDetail = "Loading your face data.";
            RaiseChanged();

            FaceLockLog.Write("lock opened");

            _session = FaceVerifySession.TryRead();
            (ReasonTitle, ReasonDetail, ReasonIsWarning) = DescribeTrigger(_session?.Trigger);
            FaceLockLog.Write($"session employee={_session?.EmployeeId} trigger={_session?.Trigger}");
            if (_session == null || string.IsNullOrWhiteSpace(_session.EmployeeId))
            {
                StatusTitle = "Cannot verify";
                StatusDetail = "Missing login session. Sign in again.";
                RaiseChanged();
                return;
            }

            // Shift gate: outside the employee's shift the camera never starts and the PC
            // stays locked until the shift opens (re-checked every 30 s).
            await WaitForShiftWindowAsync(_session.EmployeeId, _cts.Token);
            FaceLockLog.Write("shift ok");
            // Live camera picture at once (vision host / tracker frames — no model is needed to show
            // it). Everything below loads behind the picture; the face check starts when ready.
            StartEarlyPreview();

            _store = new FaceBiometricStore();
            await _store.InitializeAsync(_cts.Token);

            if (!File.Exists(FacePaths.DetPath) || !File.Exists(FacePaths.RecPath)
                || new FileInfo(FacePaths.DetPath).Length < 100_000
                || new FileInfo(FacePaths.RecPath).Length <= 1_000_000)
            {
                if (!await EnsureModelsDownloadedAsync(_session, _cts.Token))
                    return;
            }

            var templates = (await _store.GetTemplatesAsync(_session.EmployeeId, _cts.Token)).ToList();
            _samples = await _store.GetSamplesAsync(_session.EmployeeId, _cts.Token);
            var profile = await _store.GetProfileAsync(_session.EmployeeId, _cts.Token);
            var modelStale = profile != null
                && !string.IsNullOrWhiteSpace(profile.ModelId)
                && !string.Equals(profile.ModelId, FaceModelIds.BuffaloL, StringComparison.OrdinalIgnoreCase);
            if (templates.Count == 0 || modelStale)
            {
                // Zero-network locker: ask tracker to re-fetch embeddings, then reload.
                StatusTitle = "Syncing face data";
                StatusDetail = modelStale
                    ? "Your face data is being updated to the current version. Please wait."
                    : "Your face data is being downloaded to this PC. Please wait.";
                RaiseChanged();
                FaceEmbeddingRequest.Write(_session.EmployeeId, reason: modelStale ? "stale_model" : "missing");
                templates = await WaitForTemplatesAsync(_session.EmployeeId, _cts.Token);
                _samples = await _store.GetSamplesAsync(_session.EmployeeId, _cts.Token);
                if (templates.Count == 0)
                {
                    StatusTitle = "No local face data";
                    StatusDetail = "Meet HR to enroll, then keep this PC online once to sync.";
                    RaiseChanged();
                    return;
                }
            }

            var firstDone = await _store.IsFirstVerifyCompleteAsync(_session.EmployeeId, _cts.Token);
            if (!firstDone)
            {
                _mode = "first";
                _poseQueue = FacePoseCatalog.OrderedPoseIds(templates.Select(t => t.PoseId));
                if (_poseQueue.Count == 0)
                    _poseQueue = new[] { "front" };
                _poseIndex = 0;
                StatusTitle = "First-time face check (local only)";
                StatusDetail = $"Step 1 of {_poseQueue.Count}: {FacePoseCatalog.Label(_poseQueue[0])}";
            }
            else
            {
                _mode = "simple";
                _poseQueue = Array.Empty<string>();
                StatusTitle = "Look at the camera";
                StatusDetail = "Sit 50 to 70 cm away and keep your face centered.";
            }

            // Same floor for first-local and simple verify (no first-mode +0.05 bump).
            // Face Gate PCs: same bar as the gate (real CIIS enrolments score 0.6–0.8 for the
            // right person and ~0.1–0.3 for others; 0.8 kept the employee locked out).
            _effectiveThreshold = RuntimeFeatureFlags.FaceGateOn
                ? FaceGateUnlockThreshold
                : Math.Max(0.8, _session.MatchThreshold);

            StatusDetail += $" (threshold {_effectiveThreshold:0.00})";
            UpdateReferencePath();
            RaiseChanged();

            // Order at sign-in / tracker restart: 1) this lock is up, 2) everything loads (camera,
            // phone + person detection), 3) only then the face check — so the PC never opens with
            // protection still starting. The face models load AT THE SAME TIME as step 2 (they used
            // to wait for it), so the face check can start the moment the tracker is ready.
            await EnsureOrtLoadableAsync(_cts.Token);
            FaceLockLog.Write("onnx ok");

            // Webcam monitoring on: the tracker owns the camera and shares its picture. Never take
            // the camera from it (that switched the camera off and on right after sign-in) — wait
            // for its picture; the screen stays locked meanwhile.
            bool trackerOwnsCamera;
            try { trackerOwnsCamera = RuntimeFeatureFlags.Webcam(AppConfig.FromEnv()); }
            catch { trackerOwnsCamera = false; }
            // Liveness: require a real left+right head turn to unlock (same anti-spoof as the Face
            // Gate), not just motion — a moving photo / video replay cannot turn a head in 3D.
            // ALPHA_FACE_REQUIRE_HEAD_TURN=false falls back to the old motion-only check.
            _requireHeadTurn = Environment.GetEnvironmentVariable("ALPHA_FACE_REQUIRE_HEAD_TURN")
                is not ("0" or "false" or "False" or "FALSE");
            // Pick a RANDOM gesture per unlock (simple mode only): a pre-recorded replay cannot know
            // which gesture will be demanded, so it fails. The multi-pose "first" wizard turns the
            // head on its own, so it keeps the both-turns check.
            _challengeGesture = (_requireHeadTurn && _mode != "first")
                ? new[] { "left", "right", "nod" }[Random.Shared.Next(3)]
                : "";
            _engine = new FaceRecognitionEngine
            {
                SharedFramesOnly = trackerOwnsCamera,
                RequireHeadTurn = _requireHeadTurn,
                RequiredGesture = _challengeGesture,
            };
            var engine = _engine;
            var initTask = Task.Run(() =>
            {
                engine.Initialize(templates, _effectiveThreshold,
                    floor: Math.Min(0.8, _effectiveThreshold), ownerMargin: 0);
                FaceLockLog.Write("face models loaded");
            }, _cts.Token);

            await WaitTrackerReadyAsync(_cts.Token);
            FaceLockLog.Write("tracker ready");

            StatusTitle = _mode == "first" ? "First-time face check (local only)" : "Look at the camera";
            StatusDetail = "Getting the face check ready.";
            RaiseChanged();
            await initTask;

            // The engine's own preview takes over from the early picture (same frames, no gap).
            await StopEarlyPreviewAsync();
            FaceLockLog.Write("face check started");

            StatusDetail = _mode == "first"
                ? $"Step {_poseIndex + 1} of {_poseQueue.Count}: {FacePoseCatalog.Label(CurrentPoseId() ?? "front")}"
                : _requireHeadTurn
                    ? GesturePrompt()
                    : "Keep looking at the camera.";
            RaiseChanged();

            await RunPreviewAndMatchAsync(_cts.Token);
        }
        catch (OperationCanceledException) { /* shutdown */ }
        catch (Exception ex)
        {
            StatusTitle = "Face check error";
            StatusDetail = FormatOrtLoadError(ex);
            RaiseChanged();
        }
        finally
        {
            _running = false;
        }
    }

    /// <summary>
    /// Blocks until the employee's shift is open. No shift assigned → the PC stays locked with
    /// "Go to HR and update your shift" (re-checked every few seconds, so it unlocks as soon as
    /// HR assigns one). A shift that cannot be loaded at all is treated the same way — the PC
    /// never unlocks without a known shift. Toggle with <c>ALPHA_FACE_SHIFT_GATE</c>; allow
    /// early unlock with <c>ALPHA_FACE_SHIFT_EARLY_MIN</c>.
    /// </summary>
    private async Task WaitForShiftWindowAsync(string employeeId, CancellationToken ct)
    {
        AppConfig config;
        try { config = AppConfig.FromEnv(); }
        catch { return; }
        if (!config.FaceShiftGate) return;
        // Face Gate PCs: the face alone decides (no shift rule for now).
        if (RuntimeFeatureFlags.FaceGateOn) return;

        // A just-logged-in tracker pulls the schedule within seconds; give it up to ~60 s.
        var source = await ShiftSource.LoadAsync(employeeId, config, ct);
        for (var i = 0; source.Schedule == null && !source.NoShift && i < 12 && !ct.IsCancellationRequested; i++)
        {
            StatusTitle = "Checking your shift";
            StatusDetail = "Loading your shift schedule.";
            RaiseChanged();
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            source = await ShiftSource.LoadAsync(employeeId, config, ct);
        }

        var checks = 0;
        var schedule = source.Schedule;
        while (!ct.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            if (source.NoShift || !ShiftUnlockGate.HasShift(schedule))
            {
                StatusTitle = ShiftUnlockGate.NoShiftTitle;
                StatusDetail = source.NoShift || schedule != null
                    ? ShiftUnlockGate.NoShiftMessage
                    : "Your shift could not be loaded. " + ShiftUnlockGate.NoShiftMessage;
                RaiseChanged();
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            else
            {
                var decision = ShiftUnlockGate.Evaluate(now, schedule, config.FaceShiftEarlyMinutes);
                if (decision.Allowed) return;

                StatusTitle = "Outside your shift: PC locked";
                StatusDetail = ShiftUnlockGate.Describe(decision, now);
                RaiseChanged();
                // Right after sign-in the tracker is downloading the latest shift (the admin may
                // have just moved this employee to another shift): re-check every 3 s for the
                // first ~30 s, then every 30 s.
                await Task.Delay(TimeSpan.FromSeconds(checks++ < 10 ? 3 : 30), ct);
            }

            // Admin may have changed the shift; the service / tracker re-mirrors it, so re-read.
            // A "no shift" answer replaces the old copy; only an unreachable source keeps it.
            source = await ShiftSource.LoadAsync(employeeId, config, ct);
            if (source.NoShift) schedule = null;
            else if (source.Schedule != null) schedule = source.Schedule;
        }
    }

    /// <summary>
    /// Smooth webcam UI (~15 fps) independent of ORT match cadence (~2/sec by default).
    /// </summary>
    private async Task RunPreviewAndMatchAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var previewTask = PreviewLoopAsync(linked.Token);
        try
        {
            await MatchLoopAsync(linked.Token);
        }
        finally
        {
            linked.Cancel();
            try { await previewTask; }
            catch (OperationCanceledException) { /* expected */ }
            catch { /* ignore preview teardown */ }
        }
    }

    private async Task PreviewLoopAsync(CancellationToken ct)
    {
        var delayMs = ResolvePreviewDelayMs();
        while (!ct.IsCancellationRequested && !_allowClose)
        {
            try
            {
                if (_engine != null && _engine.TryGrabPreview(out var mat) && mat != null)
                {
                    var handlers = PreviewFrame;
                    if (handlers == null)
                    {
                        mat.Dispose();
                    }
                    else
                    {
                        try { handlers.Invoke(mat); }
                        catch { mat.Dispose(); }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { /* drop bad frames */ }

            try { await Task.Delay(delayMs, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private CancellationTokenSource? _earlyPreviewCts;
    private Task? _earlyPreview;
    private bool _earlyFirstFrameLogged;

    /// <summary>
    /// Live camera picture from the moment the lock opens: reads the frames the vision host (or the
    /// tracker) already publishes — no camera open, no model. Stopped when the face check's own
    /// preview takes over. Waits quietly while no frames are published yet.
    /// </summary>
    private void StartEarlyPreview()
    {
        if (_earlyPreview != null || !OperatingSystem.IsWindows()) return;
        _earlyPreviewCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var ct = _earlyPreviewCts.Token;
        _earlyPreview = Task.Run(async () =>
        {
            WebcamSharedMemoryReader? reader = null;
            var delayMs = ResolvePreviewDelayMs();
            try
            {
                while (!ct.IsCancellationRequested && !_allowClose)
                {
                    try
                    {
                        if (reader == null && (WebcamSharedMemoryReader.IsVisionHostActive()
                                               || WebcamSharedMemoryReader.IsProducerActive()))
                            reader = new WebcamSharedMemoryReader();
                        if (reader != null && reader.TryReadLatest(out var frame) && frame != null)
                        {
                            if (!_earlyFirstFrameLogged)
                            {
                                _earlyFirstFrameLogged = true;
                                FaceLockLog.Write("camera picture shown");
                            }
                            var handlers = PreviewFrame;
                            if (handlers == null) frame.Dispose();
                            else
                            {
                                try { handlers.Invoke(frame); }
                                catch { frame.Dispose(); }
                            }
                        }
                    }
                    catch { /* next frame */ }
                    await Task.Delay(delayMs, ct);
                }
            }
            catch (OperationCanceledException) { /* handed over */ }
            finally { reader?.Dispose(); }
        });
    }

    private async Task StopEarlyPreviewAsync()
    {
        var task = _earlyPreview;
        if (task == null) return;
        try { _earlyPreviewCts?.Cancel(); } catch { /* disposed */ }
        try { await task; } catch { /* ignore */ }
        _earlyPreview = null;
        _earlyPreviewCts?.Dispose();
        _earlyPreviewCts = null;
    }

    /// <summary>Default 15 fps preview. <c>ALPHA_FACE_PREVIEW_FPS</c> (5–30).</summary>
    internal static int ResolvePreviewDelayMs()
    {
        var fps = 15;
        try
        {
            var env = Environment.GetEnvironmentVariable("ALPHA_FACE_PREVIEW_FPS");
            if (int.TryParse(env, out var n) && n > 0)
                fps = Math.Clamp(n, 5, 30);
        }
        catch { /* defaults */ }
        return Math.Max(33, 1000 / fps);
    }

    /// <summary>
    /// Probe ORT before touching its types (a failed <c>NativeMethods</c> type init is cached
    /// for the process). When antivirus is the likely cause, ask the LocalSystem DLP service
    /// to re-apply product exclusions and restore our quarantined files, then probe again.
    /// </summary>
    private async Task EnsureOrtLoadableAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;

        var probe = OrtNativeBootstrap.ProbeWindowsLoadError(out var avSuspected);
        if (probe is null || !avSuspected) return;

        var title = StatusTitle;
        var detail = StatusDetail;
        StatusTitle = "Repairing antivirus access";
        StatusDetail = "Antivirus blocked the face engine. The tracker's own files are being restored.";
        RaiseChanged();

        for (var attempt = 0; attempt < 2 && probe is not null; attempt++)
        {
            await DlpPipeClient.SendAsync(
                new { op = "EnsureAvSelfProtection" },
                connectTimeoutMs: 5_000,
                responseTimeoutMs: 120_000,
                ct: ct);

            // Defender restores asynchronously; give the file a moment to reappear.
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            OrtNativeBootstrap.ResetForRetry();
            probe = OrtNativeBootstrap.ProbeWindowsLoadError(out _);
        }

        if (probe is not null)
            throw new InvalidOperationException(probe);

        StatusTitle = title;
        StatusDetail = detail;
        RaiseChanged();
    }

    private static string FormatOrtLoadError(Exception ex)
    {
        var probe = OrtNativeBootstrap.ProbeWindowsLoadError();
        if (!string.IsNullOrWhiteSpace(probe))
            return probe!;

        if (ex is TypeInitializationException tie)
        {
            var inner = tie.InnerException;
            while (inner != null)
            {
                if (inner is DllNotFoundException or BadImageFormatException)
                    return inner.Message;
                if (!string.IsNullOrWhiteSpace(inner.Message))
                    return inner.Message;
                inner = inner.InnerException;
            }
        }

        return ex.InnerException?.Message ?? ex.Message;
    }

    private async Task MatchLoopAsync(CancellationToken ct)
    {
        if (_engine == null || _session == null || _store == null) return;
        _poseFailStreak = 0;
        _frontVerifiedThisRun = false;

        // Let the preview loop stash at least one frame before first ORT pass.
        await Task.Delay(120, ct);

        while (!ct.IsCancellationRequested)
        {
            var poseFilter = _mode == "first" && _poseIndex < _poseQueue.Count
                ? _poseQueue[_poseIndex]
                : null;
            var result = await Task.Run(() => _engine.CompareLatest(poseFilter), ct);
            FrameProcessed?.Invoke(result);

            // No camera picture yet (starting after sign-in) or any more (camera off): stay
            // locked and say so. Not recorded as a failed face check.
            if (result.Detail is "camera_frame_empty" or "engine_not_ready")
            {
                _noPictureSince ??= DateTime.UtcNow;
                var waited = DateTime.UtcNow - _noPictureSince.Value;
                StatusIsProblem = waited >= TimeSpan.FromSeconds(15);
                StatusDetail = waited < TimeSpan.FromSeconds(15)
                    ? "The camera is starting. The screen stays locked until your face is checked."
                    : "The camera is not available. Check that it is connected and switched on. The screen stays locked.";
                RaiseChanged();
                await Task.Delay(ResolveLoopDelayMs(), ct);
                continue;
            }
            if (_noPictureSince != null)
            {
                _noPictureSince = null;
                StatusIsProblem = false;
                StatusDetail = "Keep looking at the camera.";
                RaiseChanged();
            }

            if (result.Matched)
            {
                var poseId = CurrentPoseId();
                if (IsFrontPose(poseId) || _mode == "simple")
                    _frontVerifiedThisRun = true;
                await RecordLocalAsync(result, "verified", poseId, ct);
                _engine.ResetMatchStreak();
                _poseFailStreak = 0;

                if (_mode == "first")
                {
                    if (await AdvanceFirstOrFinishAsync(ct))
                        return;
                    continue;
                }

                await WaitTrackerReadyAsync(ct);
                StatusTitle = "Verified";
                StatusIsProblem = false;
                StatusDetail = $"Welcome. Score {result.Score:0.000}";
                _allowClose = true;
                FaceVerifySuccessGate.MarkSuccess(_session.EmployeeId);
                RaiseChanged();
                Completed?.Invoke();
                return;
            }

            if (result.Detail is "no_face" or "multiple_faces" or "low_quality" or "pad_static" or "failed"
                or "align_failed" or "no_templates" or "too_far" or "too_close" or "turn_head"
                || result.Detail.StartsWith("detect_error", StringComparison.Ordinal))
            {
                if (result.Detail == "turn_head")
                {
                    // Face recognised; now the liveness gesture. Guidance, not an error.
                    StatusIsProblem = false;
                    StatusDetail = GesturePrompt();
                }
                else if (result.Detail.StartsWith("streak_", StringComparison.Ordinal)
                    || result.Detail == "spacing")
                {
                    StatusIsProblem = false;
                    StatusDetail = $"Confirming your face: check {result.MatchStreak} of 3 (score {result.Score:0.000}).";
                }
                else
                {
                    StatusIsProblem = true;
                    StatusDetail = result.Detail switch
                    {
                        "no_face" => "No face detected. Please center your face in the camera.",
                        "multiple_faces" => "More than one person is in front of the camera. Only you may be in view. "
                            + "The screen unlocks once only your face is visible.",
                        "pad_static" => _requireHeadTurn
                            ? GesturePrompt()
                            : "Please move slightly. A static image was rejected.",
                        "low_quality" => "Please move closer or improve the lighting.",
                        "too_far" => "Too far. Please sit 50 to 70 cm from the camera.",
                        "too_close" => "Too close. Please sit 50 to 70 cm from the camera.",
                        _ =>
                            $"Not matched (score {result.Score:0.000}). {(_mode == "first" ? FacePoseCatalog.Label(CurrentPoseId() ?? "front") : "Keep looking.")}",
                    };
                }

                RaiseChanged();

                if (result.Detail is "failed" or "no_face" or "align_failed" or "no_templates"
                    or "pad_static" or "multiple_faces" or "low_quality" or "too_far" or "too_close")
                {
                    _poseFailStreak++;
                    await RecordLocalAsync(result, result.Detail, CurrentPoseId(), ct);

                    if (_mode == "first"
                        && _frontVerifiedThisRun
                        && _poseFailStreak >= FirstPoseSkipAfterFails
                        && !IsFrontPose(CurrentPoseId()))
                    {
                        StatusIsProblem = false;
                        StatusDetail = $"Skipping difficult angle ({FacePoseCatalog.Label(CurrentPoseId() ?? "")}).";
                        RaiseChanged();
                        if (await AdvanceFirstOrFinishAsync(ct))
                            return;
                        continue;
                    }
                }
            }
            else if (result.Detail.StartsWith("streak_", StringComparison.Ordinal)
                     || result.Detail == "spacing")
            {
                StatusIsProblem = false;
                StatusDetail = $"Confirming your face: check {result.MatchStreak} of 3 (score {result.Score:0.000}).";
                RaiseChanged();
            }

            await Task.Delay(ResolveLoopDelayMs(), ct);
        }
    }

    /// <summary>
    /// Face verified: keep the PC locked until the tracker is fully up (signed in, camera running,
    /// ScreenGuard models present), so the desktop is never usable while protection is starting.
    /// Safety cap of 5 minutes so a broken tracker cannot lock the employee out for good.
    /// </summary>
    private async Task WaitTrackerReadyAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMinutes(5);
        while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline)
        {
            var (ready, waiting) = TrackerReadySignal.Read();
            if (ready) return;
            StatusTitle = "PC locked: starting protection";
            StatusDetail = $"Please wait: waiting for {waiting}. The face check starts as soon as everything runs.";
            RaiseChanged();
            await Task.Delay(500, ct);
        }
    }

    /// <summary>
    /// Pause between camera match attempts. Default 500 ms (~2/sec) so weak
    /// CPUs are not pinned; was 250 ms (~4/sec). <c>ALPHA_FACE_VERIFY_LOOP_MS</c>.
    /// </summary>
    internal static int ResolveLoopDelayMs()
    {
        const int fallback = 500;
        try
        {
            var env = Environment.GetEnvironmentVariable("ALPHA_FACE_VERIFY_LOOP_MS");
            if (int.TryParse(env, out var ms) && ms > 0)
                return Math.Clamp(ms, 250, 2000);
        }
        catch { /* defaults */ }
        return fallback;
    }

    private async Task<bool> AdvanceFirstOrFinishAsync(CancellationToken ct)
    {
        if (_session == null || _store == null) return false;
        _poseIndex++;
        _poseFailStreak = 0;
        _engine?.ResetMatchStreak();
        if (_poseIndex < _poseQueue.Count)
        {
            StatusTitle = "First-time face check (local only)";
            StatusDetail =
                $"Step {_poseIndex + 1} of {_poseQueue.Count}: {FacePoseCatalog.Label(_poseQueue[_poseIndex])}";
            UpdateReferencePath();
            RaiseChanged();
            await Task.Delay(500, ct);
            return false;
        }

        if (!_frontVerifiedThisRun)
        {
            StatusTitle = "Front angle required";
            StatusDetail = "Could not verify front pose. Look straight at the camera and retry.";
            RaiseChanged();
            return true;
        }

        await _store.MarkFirstVerifyCompleteAsync(_session.EmployeeId, ct);
        await WaitTrackerReadyAsync(ct);
        StatusTitle = "Verified";
        StatusDetail = "First local test saved on this PC only.";
        _allowClose = true;
        FaceVerifySuccessGate.MarkSuccess(_session.EmployeeId);
        RaiseChanged();
        Completed?.Invoke();
        return true;
    }

    private async Task RecordLocalAsync(
        FaceMatchResult result,
        string resultCode,
        string? poseId,
        CancellationToken ct)
    {
        if (_store == null || _session == null) return;
        try
        {
            await _store.MarkVerifyAsync(
                _session.EmployeeId,
                resultCode,
                failed: resultCode is not "verified",
                ct);
        }
        catch { /* local only */ }

        // First-mode: never enqueue for server sync.
        if (_mode == "first")
            return;

        try
        {
            await _store.EnqueueVerifyEventAsync(new LocalFaceVerifyEvent
            {
                Id = Guid.NewGuid().ToString(),
                EmployeeId = _session.EmployeeId,
                MachineId = _session.MachineId,
                Mode = _mode,
                Trigger = string.IsNullOrWhiteSpace(_session.Trigger) ? "boot" : _session.Trigger,
                PoseId = poseId ?? "",
                Result = resultCode == "verified" ? "verified" : "failed",
                Score = result.Score,
                Threshold = _effectiveThreshold,
                Detail = result.Detail,
                CreatedAt = DateTime.UtcNow.ToString("O"),
            }, ct);
        }
        catch { /* local queue */ }
    }

    private string? CurrentPoseId() =>
        _mode == "first" && _poseIndex < _poseQueue.Count ? _poseQueue[_poseIndex] : null;

    private void UpdateReferencePath()
    {
        ReferenceImagePath = "";
        var pose = CurrentPoseId();
        if (string.IsNullOrWhiteSpace(pose)) return;
        var sample = _samples.FirstOrDefault(s =>
            string.Equals(s.PoseId, pose, StringComparison.OrdinalIgnoreCase)
            && File.Exists(s.LocalPath));
        if (sample != null)
            ReferenceImagePath = sample.LocalPath;
    }

    private static bool IsFrontPose(string? poseId) =>
        string.Equals(poseId, "front", StringComparison.OrdinalIgnoreCase)
        || string.Equals(poseId, "front_return", StringComparison.OrdinalIgnoreCase);

    private void RaiseChanged() => Changed?.Invoke();

    /// <summary>
    /// The web removed the restrictions for this Windows account (client.Core.TrackingStop): close without a
    /// verification — never MarkSuccess. The face lock comes back once they are re-added.
    /// </summary>
    public void ReleaseForTrackingStop()
    {
        if (_allowClose) return;
        StatusTitle = "Restrictions removed";
        StatusDetail = "An administrator removed the restrictions for you on this PC.";
        _allowClose = true;
        try { _cts.Cancel(); } catch { /* already closing */ }
        RaiseChanged();
        Completed?.Invoke();
    }

    private async Task WatchTrackingStopAsync()
    {
        try
        {
            while (!_allowClose && !_cts.IsCancellationRequested)
            {
                if (client.Core.TrackingStop.Stopped)
                {
                    ReleaseForTrackingStop();
                    return;
                }
                await Task.Delay(1000, _cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            /* closing */
        }
    }

    /// <summary>
    /// Soft-lock path: download missing ONNX packages with progress + ETA, then continue verify.
    /// Credentials come from tracker SQLite + AppConfig (session deliberately omits the token).
    /// </summary>
    private async Task<bool> EnsureModelsDownloadedAsync(FaceVerifySession session, CancellationToken ct)
    {
        StatusTitle = "Downloading face models";
        StatusDetail = "Preparing the download.";
        ShowDownloadProgress = true;
        DownloadIndeterminate = true;
        DownloadFraction = 0;
        DownloadMeta = "";
        RaiseChanged();

        if (!TryResolveDownloadCreds(session, out var apiBase, out var token, out var recUrl))
        {
            StatusTitle = "Models not ready";
            StatusDetail = "Keep the tracker online once so models sync, then retry.";
            ShowDownloadProgress = false;
            RaiseChanged();
            return false;
        }

        try
        {
            using var api = new FaceApiClient(apiBase, token);
            var downloadSession = new FaceVerifySession
            {
                EmployeeId = session.EmployeeId,
                EmployeeName = session.EmployeeName,
                DeviceToken = token,
                ApiBase = apiBase,
                MachineId = session.MachineId,
                MatchThreshold = session.MatchThreshold,
                RecModelUrl = recUrl,
            };
            var progress = new Progress<FaceDownloadProgress>(p =>
            {
                StatusDetail = p.Step;
                DownloadMeta = string.IsNullOrEmpty(p.EtaText)
                    ? p.MbLine
                    : (string.IsNullOrEmpty(p.MbLine) ? p.EtaText! : $"{p.MbLine}  ·  {p.EtaText}");
                if (p.Fraction is { } f)
                {
                    DownloadFraction = Math.Clamp(f, 0, 1);
                    DownloadIndeterminate = false;
                }
                if (p.IsFailed)
                {
                    StatusTitle = "Download failed";
                    StatusDetail = p.Error ?? p.Step;
                }
                RaiseChanged();
            });
            var downloader = new FaceModelDownloader();
            await downloader.EnsureModelsAsync(downloadSession, api, progress, ct);

            ShowDownloadProgress = false;
            DownloadFraction = 1;
            DownloadIndeterminate = false;
            StatusDetail = "Face models ready";
            RaiseChanged();
            return File.Exists(FacePaths.DetPath) && File.Exists(FacePaths.RecPath);
        }
        catch (Exception ex)
        {
            StatusTitle = "Download failed";
            StatusDetail = ex.Message;
            ShowDownloadProgress = false;
            RaiseChanged();
            return false;
        }
    }

    private static bool TryResolveDownloadCreds(
        FaceVerifySession session,
        out string apiBase,
        out string token,
        out string? recUrl)
    {
        apiBase = "";
        token = "";
        recUrl = session.RecModelUrl;

        if (!string.IsNullOrWhiteSpace(session.DeviceToken) && !string.IsNullOrWhiteSpace(session.ApiBase))
        {
            apiBase = session.ApiBase.TrimEnd('/');
            token = session.DeviceToken;
            return true;
        }

        try
        {
            var config = AppConfig.FromEnv();
            apiBase = (config.ServerUrl ?? "").TrimEnd('/');
            recUrl ??= config.FaceBuffaloRecUrl;

            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var paths = TrackerDeviceTokenReader.CandidatePaths(local, profile, config.DbPath);
            if (TrackerDeviceTokenReader.TryPickNewest(paths, out var tok, out _, out var sourcePath, out _)
                && !string.IsNullOrWhiteSpace(tok)
                && !string.IsNullOrWhiteSpace(sourcePath))
            {
                token = tok!;
                // Prefer device_token column when present.
                try
                {
                    using var conn = new SqliteConnection($"Data Source={sourcePath};Mode=ReadOnly");
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        "SELECT COALESCE(device_token, token) FROM employee_info " +
                        "WHERE length(COALESCE(device_token, token, '')) > 0 LIMIT 1";
                    var v = cmd.ExecuteScalar() as string;
                    if (!string.IsNullOrWhiteSpace(v)) token = v!;
                }
                catch { /* keep tok */ }
            }

            return !string.IsNullOrWhiteSpace(apiBase) && !string.IsNullOrWhiteSpace(token);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Poll local biometric.db until tracker fulfills <see cref="FaceEmbeddingRequest"/> or timeout.
    /// </summary>
    private async Task<List<LocalFaceTemplate>> WaitForTemplatesAsync(string employeeId, CancellationToken ct)
    {
        if (_store == null) return new List<LocalFaceTemplate>();
        for (var i = 0; i < 60 && !ct.IsCancellationRequested; i++)
        {
            await Task.Delay(1000, ct);
            var templates = (await _store.GetTemplatesAsync(employeeId, ct)).ToList();
            var profile = await _store.GetProfileAsync(employeeId, ct);
            var modelOk = profile == null
                || string.IsNullOrWhiteSpace(profile.ModelId)
                || string.Equals(profile.ModelId, FaceModelIds.BuffaloL, StringComparison.OrdinalIgnoreCase);
            if (templates.Count > 0 && modelOk)
            {
                FaceEmbeddingRequest.TryConsume(out _, out _); // clear leftover request
                return templates.Where(t =>
                    string.IsNullOrWhiteSpace(t.ModelId)
                    || string.Equals(t.ModelId, FaceModelIds.BuffaloL, StringComparison.OrdinalIgnoreCase)
                ).ToList();
            }
            // Keep request file alive so tracker can pick it up after late login.
            if (!FaceEmbeddingRequest.IsPending())
                FaceEmbeddingRequest.Write(employeeId, reason: "missing_retry");
            StatusDetail = $"Waiting for your face data to sync ({i + 1} s).";
            RaiseChanged();
        }
        return (await _store.GetTemplatesAsync(employeeId, ct)).ToList();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _engine?.Dispose();
        _store?.Dispose();
    }
}

/// <summary>Supervisor-visible success marker (fail-closed if missing).</summary>
public static class FaceVerifySuccessGate
{
    public static string SuccessPath => Path.Combine(FacePaths.RootDirectory, "last-success.json");

    public static void MarkSuccess(string employeeId)
    {
        try
        {
            FacePaths.EnsureDirectories();
            var json =
                $"{{\"employeeId\":\"{employeeId}\",\"at\":\"{DateTime.UtcNow:O}\",\"ok\":true}}";
            var tmp = SuccessPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, SuccessPath, overwrite: true);
        }
        catch { /* best-effort */ }
    }

    public static void Clear()
    {
        try { if (File.Exists(SuccessPath)) File.Delete(SuccessPath); } catch { /* ignore */ }
    }

    public static bool HasRecentSuccess(string employeeId, TimeSpan maxAge)
    {
        try
        {
            if (!File.Exists(SuccessPath)) return false;
            var text = File.ReadAllText(SuccessPath);
            if (!text.Contains(employeeId, StringComparison.OrdinalIgnoreCase)) return false;
            var info = new FileInfo(SuccessPath);
            return DateTime.UtcNow - info.LastWriteTimeUtc <= maxAge;
        }
        catch
        {
            return false;
        }
    }
}
