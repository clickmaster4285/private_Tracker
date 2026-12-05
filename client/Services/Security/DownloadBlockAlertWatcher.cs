using client.Services.FaceVerify;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace client.Services.Security;

/// <summary>
/// Blocked download attempt → one alert per attempt.
/// "Block downloads" sets the Chromium DownloadRestrictions policy, so Chrome / Edge / Brave refuse
/// the file themselves and nothing reaches the network. Each refused download is still written to
/// the browser's own History database (downloads table, interrupt reason FILE_BLOCKED = 11). This
/// reads a COPY of each profile's History every few seconds (the browser keeps it locked) and
/// reports every new blocked row. Rows that existed before the tracker started are not reported.
/// Best effort: the browser writes History in batches, so an alert can lag the attempt by ~10–30 s.
/// </summary>
public sealed class DownloadBlockAlertWatcher : BackgroundService
{
    private const int FileBlocked = 11; // Chromium DownloadInterruptReason FILE_BLOCKED

    private static readonly (string Browser, string Root)[] Roots =
    [
        ("Chrome", @"Google\Chrome\User Data"),
        ("Edge", @"Microsoft\Edge\User Data"),
        ("Brave", @"BraveSoftware\Brave-Browser\User Data"),
    ];

    private readonly ILogger<DownloadBlockAlertWatcher> _log;
    private readonly Dictionary<string, (DateTime Stamp, long LastId)> _state = new(StringComparer.OrdinalIgnoreCase);

    public DownloadBlockAlertWatcher(ILogger<DownloadBlockAlertWatcher> log) => _log = log;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            // Restrictions removed on the web for this Windows account: no alerts from this session.
            if (client.Core.TrackingStop.Stopped)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
                continue;
            }
            foreach (var (browser, db) in HistoryFiles())
            {
                try { await CheckAsync(browser, db); }
                catch (Exception ex) { _log.LogDebug(ex, "Blocked-download check failed for {Db}", db); }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
        }
    }

    private static string FileName(string target, string url)
    {
        if (!string.IsNullOrEmpty(target)) return Path.GetFileName(target);
        if (Uri.TryCreate(url, UriKind.Absolute, out var u))
        {
            var n = Path.GetFileName(Uri.UnescapeDataString(u.AbsolutePath));
            if (!string.IsNullOrEmpty(n)) return n;
        }
        return "a file";
    }

    private static IEnumerable<(string Browser, string Db)> HistoryFiles()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var (browser, rel) in Roots)
        {
            var root = Path.Combine(local, rel);
            if (!Directory.Exists(root)) continue;
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(root).ToList(); }
            catch { continue; }
            foreach (var dir in dirs)
            {
                var db = Path.Combine(dir, "History");
                if (File.Exists(db)) yield return (browser, db);
            }
        }
    }

    private async Task CheckAsync(string browser, string db)
    {
        var stamp = File.GetLastWriteTimeUtc(db);
        var journal = db + "-journal";
        if (File.Exists(journal)) stamp = stamp > File.GetLastWriteTimeUtc(journal) ? stamp : File.GetLastWriteTimeUtc(journal);
        var known = _state.TryGetValue(db, out var st);
        if (known && st.Stamp == stamp) return;

        var tmp = Path.Combine(Path.GetTempPath(), "aat_dl_" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            File.Copy(db, tmp, overwrite: true);
            var rows = new List<(long Id, string Target, string Tab, string Url)>();
            long maxId = 0;
            await using (var conn = new SqliteConnection($"Data Source={tmp};Mode=ReadOnly;Pooling=False"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT d.id, COALESCE(d.target_path, ''), COALESCE(d.tab_url, ''),
                           COALESCE((SELECT c.url FROM downloads_url_chains c WHERE c.id = d.id ORDER BY c.chain_index DESC LIMIT 1), ''),
                           d.interrupt_reason
                    FROM downloads d WHERE d.id > $last ORDER BY d.id
                    """;
                cmd.Parameters.AddWithValue("$last", known ? st.LastId : 0);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    var id = r.GetInt64(0);
                    maxId = Math.Max(maxId, id);
                    if (r.GetInt64(4) == FileBlocked) rows.Add((id, r.GetString(1), r.GetString(2), r.GetString(3)));
                }
            }
            var last = Math.Max(known ? st.LastId : 0, maxId);
            _state[db] = (stamp, last);
            if (!known) return; // first look: only remember where history ends — older rows are not new attempts

            foreach (var row in rows)
            {
                var file = FileName(row.Target, row.Url);
                var site = string.IsNullOrEmpty(row.Tab) ? row.Url : row.Tab;
                _log.LogWarning("Blocked download attempt in {Browser}: {File} from {Site}", browser, file, site);
                _ = AwayLockWatcher.ReportAlertAsync("download_blocked", "medium", "",
                    $"Tried to download \"{file}\" in {browser} — blocked. Page: {site}. File link: {row.Url}", _log);
            }
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* ignore */ }
        }
    }
}
