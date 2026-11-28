using System.Net.Http.Headers;
using System.Text.Json;

namespace AlphaAITracker.Service;

/// <summary>
/// Asks the server <c>GET /api/v1/camera-attendance/me/gate</c> whether a CCTV camera has
/// seen this PC's employee in the current shift, and opens / closes the camera gate
/// (<see cref="CameraGateState"/>). A change wakes <see cref="EnforceWorker"/>, which switches
/// the firewall between server-only and the normal lockdown allowlist.
/// <list type="bullet">
/// <item>Polls every 15 s while closed (the server also pushes <c>policy_changed</c> to the
/// employee's PC on a detection → pipe <c>RequestPolicyPull</c> → immediate check), every
/// <c>ALPHA_DLP_CAMERA_GATE_POLL_SEC</c> (60) while open.</item>
/// <item>The question is asked about the employee at the keyboard: the active console session's
/// Windows user and the tracker login in that profile (<see cref="ActiveEmployeeProbe"/>), with
/// that profile's own device token. On a shared shift PC a coworker who was seen never opens the
/// internet for someone else; a user switch closes the gate within ~3 s.</item>
/// <item>Nobody active / no tracker login / 404 → closed. Unreachable server / other error → the
/// last answer stays, but only if it belongs to the same employee (closed when unknown).</item>
/// <item>Open = the published allowlist only (EnforceWorker keeps lockdown on even when it is
/// published off or paused).</item>
/// <item>There is no manual unlock. Only a camera detection (or the server-wide
/// <c>CAMERA_ATTENDANCE_GATE_ENABLED=false</c>) opens the gate.</item>
/// </list>
/// Local switch <c>ALPHA_DLP_CAMERA_GATE</c> (default true).
/// </summary>
public sealed class CameraGateWorker : BackgroundService
{
    private readonly DlpConfig _cfg;
    private readonly PolicyStore _store;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<CameraGateWorker> _logger;

    public CameraGateWorker(DlpConfig cfg, PolicyStore store, IHttpClientFactory httpFactory, ILogger<CameraGateWorker> logger)
    {
        _cfg = cfg;
        _store = store;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    /// <summary>How often the employee at the keyboard is re-checked locally (no network).</summary>
    private static readonly TimeSpan IdentityTick = TimeSpan.FromSeconds(3);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_cfg.Enabled)
        {
            _logger.LogInformation("CameraGateWorker parked (ALPHA_DLP_ENABLED=false)");
            return;
        }
        await _store.InitializeAsync(stoppingToken);
        var s0 = CameraGateState.Current;
        _logger.LogInformation(
            "Camera gate start: switch={Switch} open={Open} reason={Reason} employee={Emp}",
            _cfg.CameraGate, s0.Open, s0.Reason, s0.EmployeeId);

        var nextServerCheck = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            var signalled = false;
            try
            {
                // Cheap local check every tick: a user switch closes the internet within ~3 s.
                var identityChanged = TrackActiveEmployee();
                if (identityChanged || DateTimeOffset.UtcNow >= nextServerCheck)
                {
                    await CheckOnceAsync(stoppingToken);
                    nextServerCheck = DateTimeOffset.UtcNow + ServerInterval();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Camera gate check failed (keeping last state)");
                nextServerCheck = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
            }

            try { signalled = await DlpSignals.WaitCameraGateAsync(IdentityTick, stoppingToken); }
            catch (OperationCanceledException) { break; }
            if (signalled)
                nextServerCheck = DateTimeOffset.MinValue; // detection push → ask the server now
        }
    }

    /// <summary>Next server poll: 15 s while closed, the open interval while open, and right at
    /// the end of the shift window an open gate was granted for.</summary>
    private TimeSpan ServerInterval()
    {
        var closed = CameraGateState.IsClosed(_cfg);
        var wait = closed
            ? TimeSpan.FromSeconds(15)
            : TimeSpan.FromSeconds(Math.Max(15, _cfg.CameraGatePollSec));
        if (!closed && CameraGateState.Current.WindowEnd is { } end)
        {
            var untilEnd = end - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
            if (untilEnd > TimeSpan.Zero && untilEnd < wait)
                wait = untilEnd;
        }
        return wait;
    }

    private ActiveEmployeeProbe.ActiveEmployee? _active;

    /// <summary>
    /// Re-read who is at the keyboard. Returns true when the employee changed; an open gate
    /// granted to someone else is closed at once (before any network call).
    /// </summary>
    private bool TrackActiveEmployee()
    {
        var now = ActiveEmployeeProbe.Current();
        var prevId = _active?.EmployeeId ?? "";
        var nowId = now?.EmployeeId ?? "";
        _active = now;
        CameraGateState.ActiveEmployeeId = nowId;
        if (string.Equals(prevId, nowId, StringComparison.OrdinalIgnoreCase))
            return false;

        _logger.LogInformation("Camera gate: employee at the keyboard {Prev} → {Now} ({Account})",
            prevId.Length > 0 ? prevId : "-", nowId.Length > 0 ? nowId : "-", now?.Account ?? "nobody");
        var before = CameraGateState.Current;
        if (before.Open && !CameraGateState.IsOpenFor(before, nowId))
            Apply(before with { Open = false, Reason = "user_switched", CheckedAt = DateTimeOffset.UtcNow });
        else
            DlpSignals.RequestEnforce(); // EnforceWorker re-evaluates with the new identity
        return true;
    }

    private async Task CheckOnceAsync(CancellationToken ct)
    {
        var before = CameraGateState.Current;
        if (!_cfg.CameraGate)
        {
            // Switch off: EnforceWorker ignores the gate; keep the file honest.
            if (before.Reason != "disabled_local")
                Apply(new CameraGateState.Snapshot { Open = true, Reason = "disabled_local", CheckedAt = DateTimeOffset.UtcNow });
            return;
        }

        _cfg.RefreshCredentials();
        var active = _active;
        if (string.IsNullOrWhiteSpace(_cfg.ServerUrl) || active is null)
        {
            // Nobody signed in / active, or that user has no tracker login — server only
            // (the tracker login itself still reaches the server).
            if (before.Open || before.Reason != "no_login")
                Apply(new CameraGateState.Snapshot { Open = false, Reason = "no_login", CheckedAt = DateTimeOffset.UtcNow });
            return;
        }
        var me = active.Value;

        var client = _httpFactory.CreateClient("dlp");
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_cfg.ServerUrl.TrimEnd('/')}/api/v1/camera-attendance/me/gate");
        // The ACTIVE user's own device token — never the newest token on the PC (a coworker).
        req.Headers.Authorization = new AuthenticationHeaderValue("Device", me.DeviceToken);
        req.Headers.TryAddWithoutValidation("X-Client-Platform", "windows");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var resp = await client.SendAsync(req, timeout.Token);
        var body = await resp.Content.ReadAsStringAsync(timeout.Token);
        if ((int)resp.StatusCode == 404)
        {
            // Strict: a missing / misrouted route never opens the internet.
            if (before.Open || before.Reason != "server_unsupported")
                Apply(new CameraGateState.Snapshot
                {
                    Open = false, Reason = "server_unsupported", EmployeeId = me.EmployeeId, CheckedAt = DateTimeOffset.UtcNow,
                });
            return;
        }
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogDebug("Camera gate HTTP {Status} for {Emp}: {Body}", (int)resp.StatusCode, me.EmployeeId, body);
            // Keep the last answer only when it belongs to this employee.
            if (before.Open && !CameraGateState.IsOpenFor(before, me.EmployeeId))
                Apply(before with { Open = false, Reason = "user_switched", CheckedAt = DateTimeOffset.UtcNow });
            return;
        }

        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        var allowed = r.TryGetProperty("allowed", out var a) && a.ValueKind == JsonValueKind.True;
        var serverEmp = Str(r, "employeeId", "");
        var next = new CameraGateState.Snapshot
        {
            Open = allowed,
            Reason = Str(r, "reason", allowed ? "seen" : "not_seen"),
            // Bound to the employee we asked about (the token's owner).
            EmployeeId = serverEmp.Length > 0 ? serverEmp : me.EmployeeId,
            WorkDate = Str(r, "workDate", ""),
            WindowEnd = Time(r, "windowEnd"),
            SeenAt = Time(r, "seenAt"),
            CameraName = Str(r, "cameraName", ""),
            CheckedAt = DateTimeOffset.UtcNow,
        };
        // A "disabled" server gate has no window — keep it open until the server says otherwise.
        if (next.Reason == "disabled")
            next = next with { WindowEnd = null };
        Apply(next);
    }
    private void Apply(CameraGateState.Snapshot next)
    {
        var before = CameraGateState.Current;
        var changed = CameraGateState.Set(next);
        if (!changed && before.Reason == next.Reason)
            return;
        if (changed)
        {
            _logger.LogWarning(
                "Camera gate {State} (reason={Reason}, employee={Emp}, camera={Cam}, workDate={Date}) — internet {What}",
                next.Open ? "OPEN" : "CLOSED", next.Reason, next.EmployeeId, next.CameraName, next.WorkDate,
                next.Open ? "follows the normal allowlist" : "limited to the server");
            _ = _store.AuditAsync(
                next.Open ? "camera_gate_open" : "camera_gate_closed",
                $"reason={next.Reason} employee={next.EmployeeId} camera={next.CameraName} workDate={next.WorkDate}",
                CancellationToken.None);
            DlpSignals.RequestEnforce();
        }
        else
        {
            _logger.LogInformation("Camera gate still {State} (reason={Reason})", next.Open ? "open" : "closed", next.Reason);
        }
    }

    private static string Str(JsonElement r, string name, string fallback) =>
        r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    private static DateTimeOffset? Time(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(v.GetString(), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? t
            : null;
}
