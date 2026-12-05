using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace AlphaAITracker.Service;

/// <summary>
/// The "wallpaper" part of the machine sync answer → this PC: downloads a new picture
/// (GET /api/v1/machines/self/wallpaper/{sha256}, header Authorization: Machine &lt;token&gt;), checks
/// its size + SHA-256 + image signature, and only then makes it the desired wallpaper (the old one
/// stays on screen until then). A missing "wallpaper" key never changes anything.
/// </summary>
internal static class WallpaperSync
{
    private static readonly object Lock = new();
    /// <summary>The picture the server wants right now ('' = none) — a finished download is used only if it still is.</summary>
    private static string _wantedSha = "";
    private static string _downloadingSha = "";
    private static DateTimeOffset _notBefore = DateTimeOffset.MinValue;
    private static int _failures;

    internal static void OnServerState(WallpaperServerState? state, string serverUrl, string token,
        IHttpClientFactory httpFactory, ILogger log, bool localEnabled = true)
    {
        if (!OperatingSystem.IsWindows()) return;
        // ALPHA_DLP_WALLPAPER=false: the web wallpaper is not applied on this PC (the worker removes it).
        if (!localEnabled) return;
        var d = WallpaperPlan.FromServer(state);
        if (d is null) return; // no information (or an answer this PC does not understand): keep what we have

        if (!d.Active)
        {
            lock (Lock)
            {
                _wantedSha = "";
                _failures = 0;
                _notBefore = DateTimeOffset.MinValue;
            }
            WallpaperEnforcer.NoteDownloadDone();
            if (WallpaperEnforcer.SetDesired(WallpaperDesired.Off))
            {
                log.LogInformation("Wallpaper: removed on the web — restoring every account's own wallpaper");
                DlpSignals.RequestWallpaper();
            }
            return;
        }

        lock (Lock)
        {
            if (!string.Equals(_wantedSha, d.Sha256, StringComparison.Ordinal))
            {
                _wantedSha = d.Sha256;
                _failures = 0;
                _notBefore = DateTimeOffset.MinValue;
            }
        }

        if (WallpaperEnforcer.IsReady(d))
        {
            WallpaperEnforcer.NoteDownloadDone();
            if (WallpaperEnforcer.SetDesired(d))
            {
                log.LogInformation("Wallpaper: {Sha} ({Style}) set on the web — applying", WallpaperPlan.Short(d.Sha256), d.Style);
                DlpSignals.RequestWallpaper();
            }
            return;
        }

        lock (Lock)
        {
            if (_downloadingSha.Length > 0) return;                // one download at a time
            if (DateTimeOffset.UtcNow < _notBefore) return;        // server busy / failure back-off
            _downloadingSha = d.Sha256;
        }
        WallpaperEnforcer.NoteDownload(d.Sha256, "downloading", "");
        _ = Task.Run(() => DownloadAsync(d, serverUrl, token, httpFactory, log));
    }

    private static async Task DownloadAsync(WallpaperDesired d, string serverUrl, string token,
        IHttpClientFactory httpFactory, ILogger log)
    {
        var finalPath = WallpaperEnforcer.ImagePath(d);
        var part = finalPath + ".part";
        try
        {
            // Spread the fleet: every PC hears about a new picture within one machine sync.
            await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(0, 10)));
            WallpaperEnforcer.EnsureFolderAcl();
            var client = httpFactory.CreateClient("update-download");
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"{serverUrl.TrimEnd('/')}/api/v1/machines/self/wallpaper/{d.Sha256}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Machine", token);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                // Replaced or removed on the web meanwhile: the next sync carries the new state.
                Done(d.Sha256, null);
                WallpaperEnforcer.NoteDownloadDone();
                return;
            }
            if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var wait = RetryAfter(resp) ?? TimeSpan.FromSeconds(30);
                Done(d.Sha256, wait);
                WallpaperEnforcer.NoteDownload(d.Sha256, "downloading", "server busy — retrying");
                return;
            }
            if (!resp.IsSuccessStatusCode)
            {
                Fail(d, $"download failed (HTTP {(int)resp.StatusCode})", log);
                return;
            }
            if (resp.Content.Headers.ContentLength is long announced && announced != d.Bytes)
            {
                Fail(d, $"download size {announced} does not match {d.Bytes}", log);
                return;
            }

            // Re-create (never reuse) the temp file: it must be ours.
            if (File.Exists(part)) File.Delete(part);
            var header = new byte[16];
            var headerLen = 0;
            long total = 0;
            string sha;
            await using (var fs = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var body = await resp.Content.ReadAsStreamAsync())
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                int n;
                while ((n = await body.ReadAsync(buffer)) > 0)
                {
                    total += n;
                    if (total > d.Bytes)
                    {
                        Fail(d, "download is larger than announced", log);
                        return;
                    }
                    if (headerLen < header.Length)
                    {
                        var take = Math.Min(header.Length - headerLen, n);
                        Array.Copy(buffer, 0, header, headerLen, take);
                        headerLen += take;
                    }
                    hash.AppendData(buffer, 0, n);
                    await fs.WriteAsync(buffer.AsMemory(0, n));
                }
                sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            if (total != d.Bytes)
            {
                Fail(d, $"download incomplete ({total} of {d.Bytes} bytes)", log);
                return;
            }
            if (!string.Equals(sha, d.Sha256, StringComparison.Ordinal))
            {
                Fail(d, "downloaded file does not match its SHA-256", log);
                return;
            }
            if (!WallpaperPlan.LooksLikeImage(d.ContentType, header.AsSpan(0, headerLen)))
            {
                Fail(d, "downloaded file is not a " + (WallpaperPlan.ExtensionFor(d.ContentType) ?? "picture"), log);
                return;
            }
            File.Move(part, finalPath, overwrite: true);

            Done(d.Sha256, null);
            WallpaperEnforcer.NoteDownloadDone();
            bool stillWanted;
            lock (Lock) stillWanted = string.Equals(_wantedSha, d.Sha256, StringComparison.Ordinal);
            if (!stillWanted) return; // replaced / removed on the web while downloading
            log.LogInformation("Wallpaper: downloaded {Sha} ({Bytes} bytes, {Style}) — applying",
                WallpaperPlan.Short(d.Sha256), d.Bytes, d.Style);
            WallpaperEnforcer.SetDesired(d);
            DlpSignals.RequestWallpaper();
        }
        catch (Exception ex)
        {
            Fail(d, "download failed (" + ex.GetType().Name + ")", log);
        }
        finally
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { /* removed by the next pass */ }
        }
    }

    private static void Fail(WallpaperDesired d, string why, ILogger log)
    {
        int failures;
        lock (Lock) failures = ++_failures;
        // 30 s, 1, 2, 4 … minutes, at most 15 min between tries.
        var wait = TimeSpan.FromSeconds(Math.Min(900, 30 * Math.Pow(2, Math.Min(failures - 1, 5))));
        Done(d.Sha256, wait);
        WallpaperEnforcer.NoteDownload(d.Sha256, "failed", why);
        log.LogWarning("Wallpaper: {Why} — retrying in {Wait:N0} s", why, wait.TotalSeconds);
    }

    private static void Done(string sha, TimeSpan? wait)
    {
        lock (Lock)
        {
            if (string.Equals(_downloadingSha, sha, StringComparison.Ordinal)) _downloadingSha = "";
            _notBefore = wait is { } w ? DateTimeOffset.UtcNow + w : DateTimeOffset.MinValue;
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage resp)
    {
        var ra = resp.Headers.RetryAfter;
        TimeSpan? wait = ra?.Delta;
        if (wait is null && ra?.Date is { } date) wait = date - DateTimeOffset.UtcNow;
        if (wait is null) return null;
        var sec = Math.Clamp(wait.Value.TotalSeconds, 5, 600);
        return TimeSpan.FromSeconds(sec);
    }
}
