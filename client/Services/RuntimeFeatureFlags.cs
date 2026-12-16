using System.Linq;
using System.Text.Json;
using client.Configuration;
using client.Core;

namespace client.Services;

/// <summary>
/// Org runtime flags written by DlpService (<c>%ProgramData%\…\dlp\client_flags.json</c>)
/// after each policy pull. Env / <see cref="AppConfig"/> remains the deploy default and
/// hybrid emergency floor.
/// </summary>
public static class RuntimeFeatureFlags
{
    private static readonly object Gate = new();
    private static DateTime _loadedAt = DateTime.MinValue;
    private static FlagsFile? _flags;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    /// <summary>dlp\client_flags.json (its folder also holds face_gate.on, pc_settings.json, update_cover.on).</summary>
    public static string FlagsFilePath => FilePath;

    private static string FilePath
    {
        get
        {
            if (OperatingSystem.IsLinux())
                return Path.Combine("/var/lib", AppInfo.PackageName, "dlp", "client_flags.json");
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            return Path.Combine(programData, AppInfo.DataFolderName, "dlp", "client_flags.json");
        }
    }

    private static FlagsFile? Current
    {
        get
        {
            lock (Gate)
            {
                if (DateTime.UtcNow - _loadedAt < CacheTtl)
                    return _flags;
                _loadedAt = DateTime.UtcNow;
                try
                {
                    var path = FilePath;
                    if (!File.Exists(path))
                    {
                        _flags = null;
                        return null;
                    }
                    _flags = JsonSerializer.Deserialize<FlagsFile>(File.ReadAllText(path));
                }
                catch
                {
                    // Keep previous snapshot.
                }
                return _flags;
            }
        }
    }

    /// <summary>Force re-read on next access (e.g. after policy_changed).</summary>
    public static void Invalidate()
    {
        lock (Gate) _loadedAt = DateTime.MinValue;
    }

    // Frontend policies — server wins once published; else AppConfig/env.
    // Restrictions removed on the web for this Windows account (client.Core.TrackingStop): no face lock.
    public static bool FaceVerify(AppConfig c) =>
        !client.Core.TrackingStop.Stopped && (FaceGateOn || (Current is { } f ? f.FaceVerify : c.FaceVerifyEnabled));

    /// <summary>
    /// Face Gate is on for this PC (marker written by the DLP service next to client_flags.json).
    /// The face then opens Windows AND unlocks a locked session — employee accounts have no
    /// password, so without face lock anyone could unlock a locked screen.
    /// </summary>
    public static bool FaceGateOn
    {
        get
        {
            try { return File.Exists(Path.Combine(Path.GetDirectoryName(FilePath)!, "face_gate.on")); }
            catch { return false; }
        }
    }

    // ── Per-PC settings from the web (PC detail page), written by the DLP service ──

    private static DateTime _pcLoadedAt = DateTime.MinValue;
    private static PcSettingsFile? _pc;

    private static PcSettingsFile? Pc
    {
        get
        {
            lock (Gate)
            {
                if (DateTime.UtcNow - _pcLoadedAt < CacheTtl) return _pc;
                _pcLoadedAt = DateTime.UtcNow;
                try
                {
                    var path = Path.Combine(Path.GetDirectoryName(FilePath)!, "pc_settings.json");
                    _pc = File.Exists(path)
                        ? JsonSerializer.Deserialize<PcSettingsFile>(File.ReadAllText(path),
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                        : null;
                }
                catch { /* keep previous */ }
                return _pc;
            }
        }
    }

    /// <summary>Away lock seconds set for this PC in the web (0 = off); null = not set there.</summary>
    public static int? AwayLockSeconds => Pc?.AwayLockSec;

    /// <summary>Webcam 24/7 (ignore the shift): the web's PC setting, else ALPHA_WEBCAM_ALWAYS_ON.</summary>
    public static bool WebcamAlwaysOn(AppConfig c) => Pc?.WebcamAlwaysOn ?? c.WebcamAlwaysOn;

    /// <summary>Seat label for this PC set on the web (e.g. "Seat 12 · Room 702 · Floor 7"); "" if none.</summary>
    public static string SeatLabel()
    {
        var p = Pc;
        if (p == null) return "";
        var parts = new[] { p.Seat, p.Room, p.Floor }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim());
        return string.Join("  ·  ", parts);
    }

    private sealed class PcSettingsFile
    {
        public int? AwayLockSec { get; set; }
        public bool? WebcamAlwaysOn { get; set; }
        public string? Seat { get; set; }
        public string? Room { get; set; }
        public string? Floor { get; set; }
    }

    // Restrictions removed (TrackingStop): camera off — it waits and comes back once they are re-added.
    public static bool Webcam(AppConfig c) =>
        !client.Core.TrackingStop.Stopped && (Current is { } f ? f.Webcam : c.WebcamEnabled);

    public static bool Screenshots(AppConfig c) =>
        Current is { } f ? f.Screenshots : c.ScreenshotEnabled;

    public static bool PolicyGateEnabled()
    {
        if (client.Core.TrackingStop.Stopped) return false; // restrictions removed on the web
        var env = Environment.GetEnvironmentVariable("ALPHA_DLP_POLICY_GATE");
        var local = string.IsNullOrWhiteSpace(env) ||
                    env is not ("0" or "false" or "False" or "FALSE");
        return Current is { } f ? f.PolicyGate : local;
    }

    // Hybrid — local env/config AND server (either can kill).
    public static bool ScreenGuard(AppConfig c) =>
        c.ScreenGuardEnabled && (Current?.ScreenGuard ?? true);

    /// <summary>
    /// ScreenGuard wristwatch / smartwatch alerts (web Runtime Policies "Detect wristwatch / smartwatch").
    /// Not published yet (older server / first start) = on. Needs <see cref="ScreenGuard"/> too.
    /// </summary>
    public static bool ScreenGuardWatch(AppConfig c) => Current?.ScreenGuardWatch ?? true;

    /// <summary>ScreenGuard earbuds / handsfree alerts (web "Detect earbuds / handsfree"). Absent = on.</summary>
    public static bool ScreenGuardEarbuds(AppConfig c) => Current?.ScreenGuardEarbuds ?? true;

    /// <summary>Web "Block screenshots &amp; screen recording". Not published (older server) = off.</summary>
    public static bool ScreenCaptureBlock() => Current?.ScreenCaptureBlock ?? false;

    public static bool LiveStream(AppConfig c) =>
        c.StreamEnabled && (Current?.LiveStream ?? true);

    /// <summary>On-screen watermark (web Runtime Policies "On-screen watermark"). Absent (older server) = on.</summary>
    public static bool Watermark() => Current?.Watermark ?? true;

    private sealed class FlagsFile
    {
        public bool FaceVerify { get; set; } = true;
        public bool ScreenGuard { get; set; } = true;
        public bool Webcam { get; set; } = true;
        public bool Screenshots { get; set; } = true;
        public bool LiveStream { get; set; } = true;
        public bool PolicyGate { get; set; } = true;
        public bool? ScreenGuardWatch { get; set; }
        public bool? ScreenGuardEarbuds { get; set; }
        public bool? ScreenCaptureBlock { get; set; }
        public bool? Watermark { get; set; }
    }
}
