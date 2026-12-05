using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using client.Core;
using Microsoft.Win32;

namespace client.Services;

/// <summary>
/// <c>client.exe --wallpaper-apply</c> — started by the DLP service as the signed-in user (never by
/// hand) right after it changed this account's desktop wallpaper values (web: Settings → Runtime
/// Policies → Desktop wallpaper). Windows reads those values only at sign-in, so this repaints the
/// desktop now: the web picture while one is set, or — after Remove / uninstall — the account's own
/// wallpaper back when ours is still on screen.
///
/// Reads <c>%ProgramData%\&lt;folder&gt;\wallpaper\state.json</c> only when it is owned by SYSTEM /
/// Administrators (written by the service) and builds the picture path itself from the sha256 + type
/// (the path in the file is never used). Writes <c>%LOCALAPPDATA%\&lt;folder&gt;\wallpaper_apply.json</c>
/// {sha256, active, ok, error, at} for the service.
///
/// Exit codes: 0 = done / nothing to do, 1 = unexpected error, 2 = state.json missing trust,
/// 3 = picture missing, 4 = Windows refused, 5 = Windows did not answer in time.
/// </summary>
public static class WallpaperApplyCli
{
    public enum ApplyAction { NoOp, Set, Fail }

    public readonly record struct ApplyDecision(ApplyAction Action, string Path);

    private const uint SPI_SETDESKWALLPAPER = 0x0014;
    private const uint SPI_GETDESKWALLPAPER = 0x0073;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;

    private static readonly Regex Hex64 = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    public static int Run()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var sha = "";
        var active = false;
        try
        {
            var root = WallpaperRoot();
            var statePath = Path.Combine(root, "state.json");
            string? contentType = null;
            var style = "fill";
            if (File.Exists(statePath))
            {
                if (!IsTrustedFile(statePath))
                    return Finish(sha, active, false, "state.json is not from the service", 2);
                using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
                var s = doc.RootElement;
                active = s.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True;
                if (active)
                {
                    sha = (s.TryGetProperty("sha256", out var h) ? h.GetString() : null)?.Trim().ToLowerInvariant() ?? "";
                    contentType = s.TryGetProperty("contentType", out var ctype) ? ctype.GetString() : null;
                    style = s.TryGetProperty("style", out var st) ? st.GetString() ?? "fill" : "fill";
                }
            }
            // No state.json: nothing set on this PC → only put an account's own wallpaper back if ours shows.

            var ext = ExtensionFor(contentType);
            if (active && (!Hex64.IsMatch(sha) || ext is null))
                return Finish(sha, active, false, "state.json holds no valid picture", 2);
            var imagePath = active ? Path.Combine(root, sha + ext) : "";

            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var transcodedPath = Path.Combine(appData, "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
            string? registry = null;
            string? transcodedSource = null;
            using (var desk = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop"))
            {
                registry = desk?.GetValue("Wallpaper", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                transcodedSource = ParseTranscodedSource(desk?.GetValue("TranscodedImageCache") as byte[]);
            }
            if (registry != null) registry = Environment.ExpandEnvironmentVariables(registry);

            var decision = Decide(active, imagePath, active && File.Exists(imagePath), ShownWallpaper(), registry,
                File.Exists, WindowsDefaultWallpaper(), root, transcodedPath, transcodedSource);
            switch (decision.Action)
            {
                case ApplyAction.Fail:
                    return Finish(sha, active, false, "picture not on this PC yet", 3);
                case ApplyAction.NoOp:
                    return Finish(sha, active, true, "", 0);
            }

            if (active) WriteStyle(style);
            var (code, error) = SetWallpaper(decision.Path);
            return Finish(sha, active, code == 0, error, code);
        }
        catch (Exception ex)
        {
            return Finish(sha, active, false, ex.GetType().Name, 1);
        }
    }

    /// <summary>
    /// What to show. Active: the web picture (Fail when it is not on disk). Removed: only when our
    /// picture is still on screen (shown path, the account's value or Windows' TranscodedWallpaper copy
    /// of ours), put back the account's own wallpaper (restored by the service): "" = solid colour, an
    /// existing picture that is not ours, else the Windows default ("" when there is none).
    /// </summary>
    public static ApplyDecision Decide(bool active, string imagePath, bool imageExists, string? shown, string? registry,
        Func<string, bool> fileExists, string? windowsDefault, string wallpaperRoot, string? transcodedPath,
        string? transcodedSource)
    {
        if (active)
            return imageExists ? new ApplyDecision(ApplyAction.Set, imagePath) : new ApplyDecision(ApplyAction.Fail, imagePath);

        var transcodedIsOurs = IsUnder(transcodedSource, wallpaperRoot);
        bool Ours(string? p) => IsUnder(p, wallpaperRoot) || (transcodedIsOurs && SamePath(p, transcodedPath));

        if (!(Ours(shown) || Ours(registry) || transcodedIsOurs))
            return new ApplyDecision(ApplyAction.NoOp, "");
        if (registry != null)
        {
            if (registry.Trim().Length == 0) return new ApplyDecision(ApplyAction.Set, "");
            if (!Ours(registry) && fileExists(registry)) return new ApplyDecision(ApplyAction.Set, registry);
        }
        return new ApplyDecision(ApplyAction.Set, windowsDefault ?? "");
    }

    /// <summary>Control Panel WallpaperStyle + TileWallpaper per style (same map as the service).</summary>
    public static (string Style, string Tile) DesktopStyle(string? style) => (style ?? "").Trim().ToLowerInvariant() switch
    {
        "fit" => ("6", "0"),
        "stretch" => ("2", "0"),
        "center" => ("0", "0"),
        "tile" => ("0", "1"),
        "span" => ("22", "0"),
        _ => ("10", "0"),
    };

    /// <summary>TranscodedImageCache → source path (UTF-16LE from byte 24, NUL-terminated); null when unknown.</summary>
    public static string? ParseTranscodedSource(byte[]? cache)
    {
        const int offset = 24;
        if (cache is null || cache.Length < offset + 2) return null;
        var end = offset;
        while (end + 1 < cache.Length && (cache[end] != 0 || cache[end + 1] != 0)) end += 2;
        if (end == offset) return null;
        try
        {
            var path = Encoding.Unicode.GetString(cache, offset, end - offset).Trim();
            return path.Length == 0 ? null : path;
        }
        catch
        {
            return null;
        }
    }

    public static string? ExtensionFor(string? contentType) => (contentType ?? "").Trim().ToLowerInvariant() switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        _ => null,
    };

    private static bool IsUnder(string? path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root)) return false;
        var r = root.Trim().Replace('/', '\\').TrimEnd('\\') + "\\";
        return path.Trim().Replace('/', '\\').StartsWith(r, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SamePath(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
        && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string WallpaperRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppInfo.DataFolderName, "wallpaper");

    private static string? WindowsDefaultWallpaper()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Web", "Wallpaper", "Windows", "img0.jpg");
        return File.Exists(path) ? path : null;
    }

    /// <summary>Written by the service only (owner SYSTEM / Administrators), never a link.</summary>
    private static bool IsTrustedFile(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var fi = new FileInfo(path);
            if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            var owner = fi.GetAccessControl().GetOwner(typeof(SecurityIdentifier))?.Value;
            return owner is "S-1-5-18" or "S-1-5-32-544";
        }
        catch
        {
            return false;
        }
    }

    private static void WriteStyle(string style)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var (desktop, tile) = DesktopStyle(style);
            using var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop", writable: true);
            if (!string.Equals(key.GetValue("WallpaperStyle") as string, desktop, StringComparison.Ordinal))
                key.SetValue("WallpaperStyle", desktop, RegistryValueKind.String);
            if (!string.Equals(key.GetValue("TileWallpaper") as string, tile, StringComparison.Ordinal))
                key.SetValue("TileWallpaper", tile, RegistryValueKind.String);
        }
        catch
        {
            // The service wrote the same values into this account already.
        }
    }

    private static string? ShownWallpaper()
    {
        try
        {
            var buffer = new StringBuilder(1024);
            return SystemParametersInfoGet(SPI_GETDESKWALLPAPER, (uint)buffer.Capacity, buffer, 0) ? buffer.ToString() : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>SPI_SETDESKWALLPAPER on a worker thread: a window that does not answer the change broadcast cannot hang us.</summary>
    private static (int Code, string Error) SetWallpaper(string path)
    {
        var ok = false;
        var err = 0;
        using var done = new ManualResetEventSlim();
        var worker = new Thread(() =>
        {
            try
            {
                ok = SystemParametersInfoSet(SPI_SETDESKWALLPAPER, 0, path, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                err = ok ? 0 : Marshal.GetLastWin32Error();
            }
            catch
            {
                ok = false;
            }
            finally
            {
                done.Set();
            }
        }) { IsBackground = true, Name = "wallpaper-apply" };
        worker.Start();
        if (!done.Wait(TimeSpan.FromSeconds(10))) return (5, "Windows did not answer in time");
        return ok ? (0, "") : (4, $"Windows refused the wallpaper (error {err})");
    }

    private static int Finish(string sha, bool active, bool ok, string error, int code)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppInfo.DataFolderName);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "wallpaper_apply.json");
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new
            {
                sha256 = active ? sha : "",
                active,
                ok,
                error,
                at = DateTimeOffset.UtcNow,
            }));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // The service relaunches when it gets no answer.
        }
        return code;
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfoSet(uint action, uint param, string value, uint winIni);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SystemParametersInfoGet(uint action, uint param, StringBuilder value, uint winIni);
}
