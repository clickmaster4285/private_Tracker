using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AlphaAITracker.Service;

/// <summary>
/// Keeps the PC's clock and time zone correct, as SYSTEM (standard users cannot change them).
/// Runs when the service starts — i.e. right after install or update — then every
/// <c>ALPHA_DLP_CLOCK_SYNC_MIN</c> minutes (15). Source of truth is our own API server
/// (<c>GET /api/v1/server-time</c>): it is always reachable, even under network lockdown,
/// where internet NTP servers may not be.
/// <list type="bullet">
/// <item>Clock: three samples, the one with the shortest round trip wins; server time + half the
/// round trip. Off by more than <c>ALPHA_DLP_CLOCK_MAX_SKEW_SEC</c> (5) → <c>SetSystemTime</c>.</item>
/// <item>Time zone: the server's org zone (<c>DEFAULT_SHIFT_TIMEZONE</c>, e.g. Asia/Karachi);
/// a PC on another zone is switched with <c>tzutil /s</c>. Server sends none → zone untouched.</item>
/// </list>
/// Switches: web Runtime Policies "Sync PC clock &amp; time zone" (<c>clockSync</c>, default on) AND the
/// local <c>ALPHA_DLP_CLOCK_SYNC</c> (default true). Independent of <c>ALPHA_DLP_ENABLED</c>.
/// </summary>
public sealed class ClockSyncWorker : BackgroundService
{
    private readonly DlpConfig _cfg;
    private readonly PolicyStore _store;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<ClockSyncWorker> _logger;

    public ClockSyncWorker(DlpConfig cfg, PolicyStore store, IHttpClientFactory httpFactory, ILogger<ClockSyncWorker> logger)
    {
        _cfg = cfg;
        _store = store;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    private static bool Enabled => !string.Equals(
        Environment.GetEnvironmentVariable("ALPHA_DLP_CLOCK_SYNC"), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Web Runtime Policies switch; not published yet (older server) → on.</summary>
    private static bool WebEnabled => ClientFlagsStore.Current?.ClockSync ?? true;

    private static int EnvInt(string key, int fallback, int min, int max) =>
        int.TryParse(Environment.GetEnvironmentVariable(key), out var v) ? Math.Clamp(v, min, max) : fallback;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !Enabled)
        {
            _logger.LogInformation("ClockSyncWorker parked (ALPHA_DLP_CLOCK_SYNC=false or not Windows)");
            return;
        }

        var every = TimeSpan.FromMinutes(EnvInt("ALPHA_DLP_CLOCK_SYNC_MIN", 15, 1, 1440));
        var maxSkew = TimeSpan.FromSeconds(EnvInt("ALPHA_DLP_CLOCK_MAX_SKEW_SEC", 5, 1, 3600));
        try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            if (!WebEnabled)
            {
                // Switched off on the website: check the switch again in a minute.
                try { await Task.Delay(TimeSpan.FromMinutes(1), ct); } catch (OperationCanceledException) { break; }
                continue;
            }
            // Retry sooner when the server could not be reached (e.g. first boot before the network is up).
            var ok = false;
            try { ok = await SyncOnceAsync(maxSkew, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogWarning(ex, "Clock sync failed"); }
            try { await Task.Delay(ok ? every : TimeSpan.FromMinutes(1), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<bool> SyncOnceAsync(TimeSpan maxSkew, CancellationToken ct)
    {
        var baseUrl = (_cfg.ServerUrl ?? "").Trim().TrimEnd('/');
        if (baseUrl.Length == 0) return false;
        if (baseUrl.EndsWith("/api/v1", StringComparison.OrdinalIgnoreCase)) baseUrl = baseUrl[..^"/api/v1".Length];
        var url = baseUrl + "/api/v1/server-time";

        var http = _httpFactory.CreateClient("dlp");
        DateTime? bestServer = null;
        DateTime bestLocalMid = default;
        var bestRtt = TimeSpan.MaxValue;
        string? zone = null;

        for (var i = 0; i < 3; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var sw = Stopwatch.StartNew();
            var sentUtc = DateTime.UtcNow;
            string body;
            try
            {
                using var resp = await http.SendAsync(req, timeout.Token);
                if (!resp.IsSuccessStatusCode) continue;
                body = await resp.Content.ReadAsStringAsync(timeout.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                continue;
            }
            sw.Stop();

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("nowUtc", out var n) ||
                !DateTimeOffset.TryParse(n.GetString(), out var serverNow))
                continue;
            if (doc.RootElement.TryGetProperty("timezone", out var tz) && tz.ValueKind == JsonValueKind.String)
                zone = tz.GetString();

            if (sw.Elapsed < bestRtt)
            {
                bestRtt = sw.Elapsed;
                bestServer = serverNow.UtcDateTime;
                bestLocalMid = sentUtc + TimeSpan.FromTicks(sw.Elapsed.Ticks / 2);
            }
        }

        if (bestServer is null) return false;
        if (bestRtt > TimeSpan.FromSeconds(5))
        {
            _logger.LogInformation("Clock sync skipped: server too slow to measure (round trip {Ms} ms)", (int)bestRtt.TotalMilliseconds);
            return false;
        }
        if (bestServer.Value.Year < 2025)
        {
            _logger.LogWarning("Clock sync skipped: server time looks wrong ({Time:O})", bestServer.Value);
            return false;
        }

        FixTimeZone(zone);

        // Correct now = server time at the middle of the request + time since then.
        var skew = bestLocalMid - bestServer.Value;
        if (skew.Duration() <= maxSkew) return true;

        var correct = bestServer.Value + (DateTime.UtcNow - bestLocalMid);
        if (SetClockUtc(correct))
        {
            _logger.LogWarning("PC clock was off by {Sec:0.0} s — set to the server's time {Time:O}", skew.TotalSeconds, correct);
            await _store.AuditAsync("clock_sync", $"clock was off by {skew.TotalSeconds:0.0} s; set from the server", ct);
        }
        else
        {
            _logger.LogWarning("PC clock is off by {Sec:0.0} s but Windows refused to change it (error {Err})",
                skew.TotalSeconds, Marshal.GetLastWin32Error());
        }
        return true;
    }

    private void FixTimeZone(string? iana)
    {
        if (string.IsNullOrWhiteSpace(iana)) return;
        if (!TimeZoneInfo.TryConvertIanaIdToWindowsId(iana.Trim(), out var winId) || string.IsNullOrEmpty(winId))
        {
            _logger.LogDebug("Clock sync: unknown time zone {Zone}", iana);
            return;
        }
        TimeZoneInfo.ClearCachedData();
        if (string.Equals(TimeZoneInfo.Local.Id, winId, StringComparison.OrdinalIgnoreCase)) return;

        var before = TimeZoneInfo.Local.Id;
        EnablePrivilege("SeTimeZonePrivilege");
        var tzutil = Path.Combine(Environment.SystemDirectory, "tzutil.exe");
        using var p = Process.Start(new ProcessStartInfo(tzutil, $"/s \"{winId}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (p is null) return;
        if (!p.WaitForExit(15_000)) { try { p.Kill(); } catch { } return; }
        TimeZoneInfo.ClearCachedData();
        if (p.ExitCode == 0)
        {
            _logger.LogWarning("PC time zone was {Old} — set to {New} ({Iana})", before, winId, iana);
            _ = _store.AuditAsync("clock_timezone", $"time zone {before} -> {winId}", CancellationToken.None);
        }
        else
        {
            _logger.LogWarning("Could not set time zone {New} (tzutil exit {Code})", winId, p.ExitCode);
        }
    }

    // ---- Win32 -----------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetSystemTime(ref SYSTEMTIME st);

    private static bool SetClockUtc(DateTime utc)
    {
        EnablePrivilege("SeSystemtimePrivilege");
        var st = new SYSTEMTIME
        {
            Year = (ushort)utc.Year, Month = (ushort)utc.Month, DayOfWeek = (ushort)utc.DayOfWeek,
            Day = (ushort)utc.Day, Hour = (ushort)utc.Hour, Minute = (ushort)utc.Minute,
            Second = (ushort)utc.Second, Milliseconds = (ushort)utc.Millisecond,
        };
        return SetSystemTime(ref st);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES { public uint Count; public LUID Luid; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state,
        uint len, IntPtr prev, IntPtr retLen);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    /// <summary>LocalSystem holds the privilege but it is off by default; turn it on for this process.</summary>
    private static void EnablePrivilege(string name)
    {
        const uint TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8, SE_PRIVILEGE_ENABLED = 0x2;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token)) return;
        try
        {
            if (!LookupPrivilegeValue(null, name, out var luid)) return;
            var tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally { CloseHandle(token); }
    }
}
