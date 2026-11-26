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
/// <item>No login / unreachable server / error → the last answer stays (closed when unknown).
/// The server is always reachable through the server-only rules, so "offline" really means
/// the server itself is down.</item>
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
    private string _lastToken = "";

    public CameraGateWorker(DlpConfig cfg, PolicyStore store, IHttpClientFactory httpFactory, ILogger<CameraGateWorker> logger)
    {
        _cfg = cfg;
        _store = store;
        _httpFactory = httpFactory;
        _logger = logger;
    }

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

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Camera gate check failed (keeping last state)");
            }

            var closed = CameraGateState.IsClosed(_cfg);
            var wait = closed
                ? TimeSpan.FromSeconds(15)
                : TimeSpan.FromSeconds(Math.Max(15, _cfg.CameraGatePollSec));
            // An open gate must re-check right when its shift window ends.
            if (!closed && CameraGateState.Current.WindowEnd is { } end)
            {
                var untilEnd = end - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
                if (untilEnd > TimeSpan.Zero && untilEnd < wait)
                    wait = untilEnd;
            }
            try { await DlpSignals.WaitCameraGateAsync(wait, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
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
        if (string.IsNullOrWhiteSpace(_cfg.ServerUrl) || string.IsNullOrWhiteSpace(_cfg.DeviceToken))
        {
            // Nobody logged in on this PC yet — server only (the tracker login still works).
            if (before.Open || before.Reason != "no_login")
                Apply(new CameraGateState.Snapshot { Open = false, Reason = "no_login", CheckedAt = DateTimeOffset.UtcNow });
            return;
        }

        // A different login (another employee / re-login) must prove itself again.
        if (_lastToken.Length > 0 && !string.Equals(_lastToken, _cfg.DeviceToken, StringComparison.Ordinal) && before.Open)
            Apply(before with { Open = false, Reason = "login_changed" });
        _lastToken = _cfg.DeviceToken;

        var client = _httpFactory.CreateClient("dlp");
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_cfg.ServerUrl}/api/v1/camera-attendance/me/gate");
        req.Headers.Authorization = new AuthenticationHeaderValue("Device", _cfg.DeviceToken);
        req.Headers.TryAddWithoutValidation("X-Client-Platform", "windows");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var resp = await client.SendAsync(req, timeout.Token);
        var body = await resp.Content.ReadAsStringAsync(timeout.Token);
        if ((int)resp.StatusCode == 404)
        {
            // Older API without camera attendance — never strand the PC on a missing route.
            if (!before.Open || before.Reason != "server_unsupported")
                Apply(new CameraGateState.Snapshot { Open = true, Reason = "server_unsupported", CheckedAt = DateTimeOffset.UtcNow });
            return;
        }
        if (!resp.IsSuccessStatusCode)
        {
            if ((int)resp.StatusCode == 401)
                _cfg.RefreshCredentials();
            _logger.LogDebug("Camera gate HTTP {Status}: {Body}", (int)resp.StatusCode, body);
            return;
        }

        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        var allowed = r.TryGetProperty("allowed", out var a) && a.ValueKind == JsonValueKind.True;
        var next = new CameraGateState.Snapshot
        {
            Open = allowed,
            Reason = Str(r, "reason", allowed ? "seen" : "not_seen"),
            EmployeeId = Str(r, "employeeId", ""),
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
