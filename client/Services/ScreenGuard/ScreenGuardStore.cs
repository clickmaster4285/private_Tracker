using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using client.Configuration;
using client.Core;
using Microsoft.Extensions.Logging;

namespace client.Services.ScreenGuard;

/// <summary>
/// LocalAppData layout:
///   AlphaAITracker\screenguard\models\          ONNX models (downloaded from the API)
///   AlphaAITracker\screenguard\sessions\session_&lt;ts&gt;\  events.jsonl, CSVs, summary, alerts/, clips/
///   AlphaAITracker\screenguard\pending\         &lt;eventId&gt;.json (+ .jpg webcam, + .screen.jpg desktop) waiting for upload
/// </summary>
public static class ScreenGuardPaths
{
    internal static string? RootOverride { get; set; }

    public static string Root => RootOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlphaAITracker", "screenguard");

    public static string ModelsDir => Path.Combine(Root, "models");
    public static string SessionsDir => Path.Combine(Root, "sessions");
    public static string PendingDir => Path.Combine(Root, "pending");

    public static void EnsureDirs()
    {
        Directory.CreateDirectory(ModelsDir);
        Directory.CreateDirectory(SessionsDir);
        Directory.CreateDirectory(PendingDir);
    }
}

/// <summary>Offline queue: every event is written to pending/ first, uploaded later, deleted on accept.</summary>
public static class ScreenGuardPendingStore
{
    private const int MaxPending = 20_000;

    /// <summary>Desktop screenshot that rides with an event (sibling of the webcam .jpg).</summary>
    public static string ScreenPathFor(string jsonPath) => Path.ChangeExtension(jsonPath, ".screen.jpg");

    public static void Enqueue(SgEvent ev, string employeeId, string machineId, byte[]? screenJpeg = null)
    {
        ScreenGuardPaths.EnsureDirs();
        try
        {
            if (Directory.EnumerateFiles(ScreenGuardPaths.PendingDir, "*.json").Take(MaxPending + 1).Count() > MaxPending)
                return; // disk guard: keep the oldest evidence, drop new overflow
            var doc = new JsonObject
            {
                ["id"] = ev.Id,
                ["sessionId"] = ev.SessionId,
                ["event"] = ev.Event,
                ["occurredAt"] = ev.Timestamp.UtcDateTime.ToString("O"),
                ["personId"] = ev.PersonId,
                ["frontS"] = ev.FrontS,
                ["presentTotalS"] = ev.PresentTotalS,
                ["absentTotalS"] = ev.AbsentTotalS,
                ["captureProb"] = ev.CaptureProb,
                ["employeeId"] = employeeId,
                ["machineId"] = machineId,
                ["payload"] = ev.Payload.DeepClone(),
            };
            var basePath = Path.Combine(ScreenGuardPaths.PendingDir, $"{ev.Timestamp.UtcTicks:D19}_{ev.Id}");
            if (ev.SnapshotJpeg is { Length: > 0 } jpg)
                File.WriteAllBytes(basePath + ".jpg", jpg);
            if (screenJpeg is { Length: > 0 })
                File.WriteAllBytes(basePath + ".screen.jpg", screenJpeg);
            var tmp = basePath + ".json.tmp";
            File.WriteAllText(tmp, doc.ToJsonString());
            File.Move(tmp, basePath + ".json", overwrite: true);
        }
        catch
        {
            // never let the queue break monitoring
        }
    }

    public static List<string> ListOldest(int max)
    {
        if (!Directory.Exists(ScreenGuardPaths.PendingDir)) return new List<string>();
        return Directory.EnumerateFiles(ScreenGuardPaths.PendingDir, "*.json")
            .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal)
            .Take(max)
            .ToList();
    }

    public static void Delete(string jsonPath)
    {
        TryDelete(jsonPath);
        TryDelete(Path.ChangeExtension(jsonPath, ".jpg"));
        TryDelete(ScreenPathFor(jsonPath));
    }

    public static void MoveToRejected(string jsonPath)
    {
        try
        {
            var dir = Path.Combine(ScreenGuardPaths.Root, "rejected");
            Directory.CreateDirectory(dir);
            File.Move(jsonPath, Path.Combine(dir, Path.GetFileName(jsonPath)), overwrite: true);
            var jpg = Path.ChangeExtension(jsonPath, ".jpg");
            if (File.Exists(jpg)) File.Move(jpg, Path.Combine(dir, Path.GetFileName(jpg)), overwrite: true);
            var screen = ScreenPathFor(jsonPath);
            if (File.Exists(screen)) File.Move(screen, Path.Combine(dir, Path.GetFileName(screen)), overwrite: true);
        }
        catch { Delete(jsonPath); }
    }

    private static void TryDelete(string p)
    {
        try { if (File.Exists(p)) File.Delete(p); } catch { /* retried next pass */ }
    }

    /// <summary>Delete local session folders older than the retention window (pending/ is never pruned).</summary>
    public static void PruneSessions(int retentionDays, string? keepDir)
    {
        try
        {
            if (!Directory.Exists(ScreenGuardPaths.SessionsDir)) return;
            var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
            foreach (var dir in Directory.EnumerateDirectories(ScreenGuardPaths.SessionsDir, "session_*"))
            {
                if (keepDir is not null && string.Equals(Path.GetFullPath(dir), Path.GetFullPath(keepDir), StringComparison.OrdinalIgnoreCase))
                    continue;
                if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                {
                    try { Directory.Delete(dir, recursive: true); } catch { /* in use */ }
                }
            }
        }
        catch { /* best-effort */ }
    }
}

/// <summary>
/// Downloads the ScreenGuard ONNX models from this fleet's API (DeviceAuth
/// GET /screen-guard/models manifest + /screen-guard/models/:name). Re-downloads a file
/// whenever its size differs from the server copy (model updates roll out by themselves).
/// </summary>
public sealed class ScreenGuardModelDownloader
{
    private static readonly string[] Required =
    {
        "face_detection_yunet_2023mar.onnx",
        "face_recognition_sface_2021dec.onnx",
        "stage1_yolo_best.onnx",
        "yolo11n-pose.onnx",
        "stage3_fusion.onnx",
        "stage3_config.json",
    };
    private const string CocoFile = "yolo11x.onnx";
    // Model files are 0.2–217 MB: the shared 120 s HttpClient would time out on slow links.
    private static readonly HttpClient DownloadHttp = new() { Timeout = TimeSpan.FromMinutes(60) };

    private readonly AppConfig _config;
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public ScreenGuardModelDownloader(AppConfig config, HttpClient http, ILogger logger)
    {
        _config = config;
        _http = http;
        _logger = logger;
    }

    /// <summary>Model files replaced by this EnsureAsync call (the running session must reload them).</summary>
    public int Downloaded { get; private set; }

    public static bool AllPresent(bool withCoco) =>
        Required.Concat(withCoco ? new[] { CocoFile } : Array.Empty<string>())
            .All(n => File.Exists(Path.Combine(ScreenGuardPaths.ModelsDir, n)));

    /// <summary>True when every required model is on disk (downloading what is missing / changed).</summary>
    public async Task<bool> EnsureAsync(string deviceToken, CancellationToken ct)
    {
        ScreenGuardPaths.EnsureDirs();
        var baseUrl = (_config.ServerUrl ?? "").Trim().TrimEnd('/');
        var wanted = Required.ToList();
        if (_config.ScreenGuardCocoFallback) wanted.Add(CocoFile);
        else
        {
            // Fallback off: drop a 217 MB yolo11x left by an older build.
            try { var stale = Path.Combine(ScreenGuardPaths.ModelsDir, CocoFile); if (File.Exists(stale)) File.Delete(stale); }
            catch { /* in use by a running session: removed on a later check */ }
        }

        Dictionary<string, long>? manifest = null;
        if (!string.IsNullOrEmpty(baseUrl))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/api/v1/screen-guard/models");
                req.Headers.Authorization = new AuthenticationHeaderValue("Device", deviceToken);
                ClientIdentityHeaders.Apply(req);
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                    manifest = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    foreach (var m in doc.RootElement.GetProperty("models").EnumerateArray())
                        manifest[m.GetProperty("name").GetString() ?? ""] = m.GetProperty("size").GetInt64();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "ScreenGuard: model manifest unavailable (offline?)");
            }
        }

        foreach (var name in wanted)
        {
            var dest = Path.Combine(ScreenGuardPaths.ModelsDir, name);
            var have = File.Exists(dest) ? new FileInfo(dest).Length : -1;
            var needs = have <= 0 || (manifest is not null && manifest.TryGetValue(name, out var size) && size != have);
            if (!needs) continue;
            if (manifest is null || !manifest.ContainsKey(name))
            {
                if (have > 0) continue; // offline: keep the copy we have
                _logger.LogWarning("ScreenGuard: model {Name} missing locally and not offered by the API", name);
                return false;
            }
            await DownloadAsync(baseUrl, deviceToken, name, dest, ct).ConfigureAwait(false);
        }
        return AllPresent(_config.ScreenGuardCocoFallback);
    }

    private async Task DownloadAsync(string baseUrl, string token, string name, string dest, CancellationToken ct)
    {
        var tmp = dest + ".part";
        _logger.LogInformation("ScreenGuard: downloading model {Name} from the API", name);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/screen-guard/models/{Uri.EscapeDataString(name)}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Device", token);
            ClientIdentityHeaders.Apply(req);
            using var resp = await DownloadHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dst = File.Create(tmp))
            {
                await src.CopyToAsync(dst, 81920, ct).ConfigureAwait(false);
            }
            File.Move(tmp, dest, overwrite: true);
            Downloaded++;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
        }
    }
}
