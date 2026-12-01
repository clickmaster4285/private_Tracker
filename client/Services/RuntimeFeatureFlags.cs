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
    public static bool FaceVerify(AppConfig c) =>
        Current is { } f ? f.FaceVerify : c.FaceVerifyEnabled;

    public static bool Webcam(AppConfig c) =>
        Current is { } f ? f.Webcam : c.WebcamEnabled;

    public static bool Screenshots(AppConfig c) =>
        Current is { } f ? f.Screenshots : c.ScreenshotEnabled;

    public static bool PolicyGateEnabled()
    {
        var env = Environment.GetEnvironmentVariable("ALPHA_DLP_POLICY_GATE");
        var local = string.IsNullOrWhiteSpace(env) ||
                    env is not ("0" or "false" or "False" or "FALSE");
        return Current is { } f ? f.PolicyGate : local;
    }

    // Hybrid — local env/config AND server (either can kill).
    public static bool ScreenGuard(AppConfig c) =>
        c.ScreenGuardEnabled && (Current?.ScreenGuard ?? true);

    public static bool LiveStream(AppConfig c) =>
        c.StreamEnabled && (Current?.LiveStream ?? true);

    private sealed class FlagsFile
    {
        public bool FaceVerify { get; set; } = true;
        public bool ScreenGuard { get; set; } = true;
        public bool Webcam { get; set; } = true;
        public bool Screenshots { get; set; } = true;
        public bool LiveStream { get; set; } = true;
        public bool PolicyGate { get; set; } = true;
    }
}
