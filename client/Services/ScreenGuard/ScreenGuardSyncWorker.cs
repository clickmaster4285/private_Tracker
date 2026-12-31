using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using client.Configuration;
using client.Core;
using client.Core.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace client.Services.ScreenGuard;

/// <summary>
/// Uploads queued ScreenGuard events (SESSION_START … CAPTURE_ALERT with its snapshot … SESSION_END)
/// via DeviceAuth multipart POST /screen-guard/events/upload, oldest first. A local file is deleted
/// only after the server answers accepted:true; 429/503 honour Retry-After and keep the file.
/// </summary>
public sealed class ScreenGuardSyncWorker : BackgroundService
{
    private readonly AppConfig _config;
    private readonly ILogStore _store;
    private readonly HttpClient _http;
    private readonly ILogger<ScreenGuardSyncWorker> _logger;
    private readonly Dictionary<string, int> _fails = new(StringComparer.OrdinalIgnoreCase);

    public ScreenGuardSyncWorker(AppConfig config, ILogStore store, HttpClient http, ILogger<ScreenGuardSyncWorker> logger)
    {
        _config = config;
        _store = store;
        _http = http;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (ClientProcessMode.ParkTrackingWork || !client.Services.RuntimeFeatureFlags.ScreenGuard(_config) || string.IsNullOrWhiteSpace(_config.ServerUrl))
        {
            _logger.LogInformation("ScreenGuardSyncWorker parked");
            return;
        }

        // Short start-up spread only; an alert queued meanwhile wakes the loop at once.
        await ScreenGuardPendingStore.WaitForQueuedAsync(TimeSpan.FromMilliseconds(Random.Shared.Next(3000, 9000)), ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!UpdatePriority.ShouldYield)
                    await DrainAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "ScreenGuard sync pass failed");
            }
            // Upload the moment an event is queued; the poll interval is only the fallback.
            await ScreenGuardPendingStore.WaitForQueuedAsync(TimeSpan.FromSeconds(_config.ScreenGuardSyncPollSec), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) break;
        }
    }

    private async Task DrainAsync(CancellationToken ct)
    {
        var emp = await _store.GetEmployeeInfoAsync(ct).ConfigureAwait(false);
        if (emp is null || string.IsNullOrWhiteSpace(emp.DeviceToken)) return;
        foreach (var path in ScreenGuardPendingStore.ListOldest(50))
        {
            ct.ThrowIfCancellationRequested();
            if (!await UploadAsync(path, emp.DeviceToken!, emp.EmployeeId, ct).ConfigureAwait(false))
                break; // offline / throttled: retry the same (oldest) item next pass
        }
    }

    private async Task<bool> UploadAsync(string jsonPath, string token, string employeeId, CancellationToken ct)
    {
        string json;
        byte[]? jpg = null;
        byte[]? screen = null;
        byte[]? clean = null;
        try
        {
            json = await File.ReadAllTextAsync(jsonPath, ct).ConfigureAwait(false);
            var jpgPath = Path.ChangeExtension(jsonPath, ".jpg");
            if (File.Exists(jpgPath)) jpg = await File.ReadAllBytesAsync(jpgPath, ct).ConfigureAwait(false);
            var screenPath = ScreenGuardPendingStore.ScreenPathFor(jsonPath);
            if (File.Exists(screenPath)) screen = await File.ReadAllBytesAsync(screenPath, ct).ConfigureAwait(false);
            var cleanPath = ScreenGuardPendingStore.CleanPathFor(jsonPath);
            if (File.Exists(cleanPath)) clean = await File.ReadAllBytesAsync(cleanPath, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            // Queued under a different employee on this Windows profile: our token would mis-attribute it.
            if (doc.RootElement.TryGetProperty("employeeId", out var e) && e.GetString() is { Length: > 0 } owner &&
                !string.Equals(owner, employeeId, StringComparison.OrdinalIgnoreCase))
            {
                ScreenGuardPendingStore.MoveToRejected(jsonPath);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogDebug(ex, "ScreenGuard: unreadable pending {File} — moved to rejected/", Path.GetFileName(jsonPath));
            ScreenGuardPendingStore.MoveToRejected(jsonPath);
            return true;
        }

        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(json, Encoding.UTF8, "application/json"), "event");
        if (jpg is { Length: > 0 })
        {
            var file = new ByteArrayContent(jpg);
            file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            content.Add(file, "snapshot", Path.GetFileName(Path.ChangeExtension(jsonPath, ".jpg")));
        }
        if (screen is { Length: > 0 })
        {
            var file = new ByteArrayContent(screen);
            file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            content.Add(file, "screen", Path.GetFileName(ScreenGuardPendingStore.ScreenPathFor(jsonPath)));
        }
        if (clean is { Length: > 0 })
        {
            // Older servers ignore this part (best effort, like "screen").
            var file = new ByteArrayContent(clean);
            file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            content.Add(file, "clean", Path.GetFileName(ScreenGuardPendingStore.CleanPathFor(jsonPath)));
        }

        var url = _config.ServerUrl!.Trim().TrimEnd('/') + "/api/v1/screen-guard/events/upload";
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        req.Headers.Authorization = new AuthenticationHeaderValue("Device", token);
        ClientIdentityHeaders.Apply(req);

        HttpResponseMessage resp;
        try
        {
            resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "ScreenGuard upload: offline");
            return false;
        }

        using (resp)
        {
            if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var wait = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
                try { await Task.Delay(wait < TimeSpan.FromMinutes(5) ? wait : TimeSpan.FromMinutes(5), ct); } catch (OperationCanceledException) { }
                return false;
            }
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || (int)resp.StatusCode >= 500)
            {
                _logger.LogDebug("ScreenGuard upload: HTTP {Status}", (int)resp.StatusCode);
                return false;
            }
            if ((int)resp.StatusCode >= 400)
            {
                _fails.TryGetValue(jsonPath, out var n);
                if (++n >= 5)
                {
                    _logger.LogWarning("ScreenGuard event rejected {N}× (HTTP {Status}) — moved to rejected/", n, (int)resp.StatusCode);
                    ScreenGuardPendingStore.MoveToRejected(jsonPath);
                    _fails.Remove(jsonPath);
                }
                else _fails[jsonPath] = n;
                return true;
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("accepted", out var a) && a.ValueKind == JsonValueKind.False)
                    return true; // keep it, try again later
            }
            catch (JsonException) { /* plain 2xx = accepted */ }

            ScreenGuardPendingStore.Delete(jsonPath);
            _fails.Remove(jsonPath);
            return true;
        }
    }
}
