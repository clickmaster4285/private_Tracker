using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// The "wallpaper" object of the machine sync answer (POST /api/v1/machines/self/sync):
/// {active:true, sha256, bytes, contentType, style, version} or {active:false, version}.
/// A missing key (null here) = no information — the PC never clears anything on absence.
/// </summary>
internal sealed record WallpaperServerState(bool Active, string? Sha256, long Bytes, string? ContentType, string? Style, long Version);

/// <summary>
/// What this PC enforces (persisted in <c>wallpaper\state.json</c>). Carries no path: the PC
/// builds its own image path from the sha256 + content type (nothing from the server is ever
/// used as a path or written into the registry as-is).
/// </summary>
internal sealed record WallpaperDesired(bool Active, string Sha256, string ContentType, string Style, long Version, long Bytes)
{
    public static readonly WallpaperDesired Off = new(false, "", "", "stretch", 0, 0);

    /// <summary>What is shown: picture + style ("off" when none).</summary>
    public string Key => Active ? $"{Sha256}|{Style}" : "off";
}

/// <summary>One registry value the wallpaper writes. DWORD data is an invariant decimal string.</summary>
internal sealed record RegItem(string SubKey, string Name, RegistryValueKind Kind, string Data);

/// <summary>
/// One desktop wallpaper for every account on the PC (web: Settings → Runtime Policies → Desktop
/// wallpaper). Pure rules only — no registry, file or process access here, so all of it is
/// unit-tested. The registry work is <see cref="WallpaperEnforcer"/>.
///
/// Mechanism: the per-user "Desktop Wallpaper" + "Prevent changing desktop background" policy
/// values in every profile hive (Pro and Enterprise honour them, administrators included),
/// the matching Control Panel values, and HKLM NoChangingWallPaper.
/// </summary>
internal static class WallpaperPlan
{
    /// <summary>Largest picture the PC accepts (the server caps uploads at 10 MB by default).</summary>
    internal const long MaxBytes = 20L << 20;

    internal const string PolicySystemKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\System";
    internal const string PolicyActiveDesktopKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\ActiveDesktop";
    internal const string DesktopKey = @"Control Panel\Desktop";
    internal const string ExplorerWallpapersKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Wallpapers";
    internal const string CloudContentKey = @"Software\Policies\Microsoft\Windows\CloudContent";
    internal const string MachineActiveDesktopKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\ActiveDesktop";

    /// <summary>Marker keys besides profile SIDs.</summary>
    internal const string HklmHive = "HKLM";
    internal const string DefaultHive = "Default";

    internal static readonly IReadOnlyList<string> Styles = new[] { "fill", "fit", "stretch", "center", "tile", "span" };

    private static readonly Regex ProfileSidRx = new(@"^S-1-(5-21|12-1)(-\d+){4}$", RegexOptions.CultureInvariant);
    private static readonly Regex Hex64Rx = new("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex ImageNameRx = new("^([0-9a-f]{64})\\.(jpg|png)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal enum RestoreAction { Skip, DeleteValue, WritePrior }

    /// <summary>Known style in lower case; anything else → "stretch" (full screen, nothing cut).</summary>
    internal static string NormalizeStyle(string? style)
    {
        var s = (style ?? "").Trim().ToLowerInvariant();
        foreach (var known in Styles)
            if (known == s) return s;
        return "stretch";
    }

    /// <summary>
    /// Policies\System <c>WallpaperStyle</c> (desktop.admx enum), Control Panel <c>WallpaperStyle</c>
    /// and <c>TileWallpaper</c> for a style. Lab check: gpedit "Desktop Wallpaper" = Fill must write "4".
    /// </summary>
    internal static (string Policy, string Desktop, string Tile) MapStyle(string? style) => NormalizeStyle(style) switch
    {
        "fit" => ("3", "6", "0"),
        "stretch" => ("2", "2", "0"),
        "center" => ("0", "0", "0"),
        "tile" => ("1", "0", "1"),
        "span" => ("5", "22", "0"),
        _ => ("4", "10", "0"), // fill
    };

    /// <summary>The 9 per-user values (every profile hive, the Default profile included).</summary>
    internal static IReadOnlyList<RegItem> UserItems(string imagePath, string? style)
    {
        var (policy, desktop, tile) = MapStyle(style);
        return new[]
        {
            new RegItem(PolicySystemKey, "Wallpaper", RegistryValueKind.String, imagePath),
            new RegItem(PolicySystemKey, "WallpaperStyle", RegistryValueKind.String, policy),
            new RegItem(PolicyActiveDesktopKey, "NoChangingWallPaper", RegistryValueKind.DWord, "1"),
            new RegItem(DesktopKey, "Wallpaper", RegistryValueKind.String, imagePath),
            new RegItem(DesktopKey, "WallpaperStyle", RegistryValueKind.String, desktop),
            new RegItem(DesktopKey, "TileWallpaper", RegistryValueKind.String, tile),
            // No re-compression blur when Windows transcodes the picture.
            new RegItem(DesktopKey, "JPEGImportQuality", RegistryValueKind.DWord, "100"),
            // Picture, not slideshow / Spotlight (lab check).
            new RegItem(ExplorerWallpapersKey, "BackgroundType", RegistryValueKind.DWord, "0"),
            // Best effort; may be ignored on Pro.
            new RegItem(CloudContentKey, "DisableSpotlightCollectionOnDesktop", RegistryValueKind.DWord, "1"),
        };
    }

    /// <summary>Machine-wide: Settings → Background greyed for every account (also brand-new ones).</summary>
    internal static IReadOnlyList<RegItem> MachineItems() => new[]
    {
        new RegItem(MachineActiveDesktopKey, "NoChangingWallPaper", RegistryValueKind.DWord, "1"),
    };

    /// <summary>Local / domain / Entra user profile SID (no .bak, no _Classes, no service SIDs).</summary>
    internal static bool IsProfileSid(string? sid) => sid != null && ProfileSidRx.IsMatch(sid);

    internal static bool IsHex64(string? s) => s != null && Hex64Rx.IsMatch(s);

    /// <summary>image/jpeg → .jpg, image/png → .png, anything else → null.</summary>
    internal static string? ExtensionFor(string? contentType) => (contentType ?? "").Trim().ToLowerInvariant() switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        _ => null,
    };

    /// <summary>Our image file name (<c>&lt;sha256&gt;.jpg|.png</c>) → its sha, else null.</summary>
    internal static string? ShaOfImageFile(string fileName)
    {
        var m = ImageNameRx.Match(fileName);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>
    /// Server answer → desired state. null = no information or invalid (never clears anything);
    /// inactive → <see cref="WallpaperDesired.Off"/>; active needs a 64-hex sha, a JPG/PNG type and
    /// 0 &lt; bytes ≤ <see cref="MaxBytes"/>. Unknown style → fill.
    /// </summary>
    internal static WallpaperDesired? FromServer(WallpaperServerState? s)
    {
        if (s is null) return null;
        if (!s.Active) return WallpaperDesired.Off;
        if (!IsHex64(s.Sha256)) return null;
        if (ExtensionFor(s.ContentType) is null) return null;
        if (s.Bytes <= 0 || s.Bytes > MaxBytes) return null;
        return new WallpaperDesired(true, s.Sha256!.ToLowerInvariant(), s.ContentType!.Trim().ToLowerInvariant(),
            NormalizeStyle(s.Style), Math.Max(0, s.Version), s.Bytes);
    }

    /// <summary>DWORD: exact number. Strings: trimmed, case-insensitive (paths).</summary>
    internal static bool Equal(RegItem item, object? current)
    {
        if (current is null) return false;
        if (item.Kind == RegistryValueKind.DWord)
            return current is int i
                && int.TryParse(item.Data, NumberStyles.Integer, CultureInfo.InvariantCulture, out var want)
                && i == want;
        return current is string s && string.Equals(s.Trim(), item.Data.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsDesktopWallpaperItem(RegItem item) =>
        string.Equals(item.SubKey, DesktopKey, StringComparison.OrdinalIgnoreCase)
        && string.Equals(item.Name, "Wallpaper", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Re-assert check for a hive that already holds this picture. The Control Panel
    /// <c>Wallpaper</c> value may read empty or point at Windows' own <c>TranscodedWallpaper</c>
    /// cache once Windows applied the policy — those are never "fixed" (that would relaunch the
    /// session helper in a loop). Everything else must match exactly.
    /// </summary>
    internal static bool InSync(RegItem item, object? current, string? transcodedPath)
    {
        if (IsDesktopWallpaperItem(item) && current is string s)
            return !IsConsoleDrift(s, item.Data, transcodedPath);
        return Equal(item, current);
    }

    /// <summary>Values that must be (re)written. Reads each value once through <paramref name="read"/>.</summary>
    internal static IReadOnlyList<RegItem> Drifted(IReadOnlyList<RegItem> items, Func<RegItem, object?> read, string? transcodedPath = null)
    {
        var list = new List<RegItem>();
        foreach (var item in items)
            if (!InSync(item, read(item), transcodedPath))
                list.Add(item);
        return list;
    }

    /// <summary>Control Panel <c>Wallpaper</c> changed away from ours (not empty, not ours, not the transcode cache).</summary>
    internal static bool IsConsoleDrift(string? cpWallpaper, string desiredPath, string? transcodedPath)
    {
        var v = (cpWallpaper ?? "").Trim();
        if (v.Length == 0) return false;
        if (string.Equals(v, (desiredPath ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(transcodedPath)
            && string.Equals(v, transcodedPath.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    /// <summary>Group Policy branches (Policies\…). Their values are normally absent.</summary>
    internal static bool IsPolicyKey(string subKey) =>
        ("\\" + subKey.Trim('\\') + "\\").Contains("\\Policies\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What to remember as "prior" the first time a value is touched in a hive. Never our own
    /// value, so a lost or rebuilt marker can never make "restore" write our wallpaper back or keep
    /// Settings greyed: a path inside the wallpaper folder → absent; a policy value that already
    /// equals ours → absent. Preferences (Control Panel, Explorer) keep their real data even when it
    /// equals ours (e.g. WallpaperStyle "10" is the Windows default). Returns (null, null) = absent.
    /// </summary>
    internal static (string? Data, string? Kind) PriorFor(RegItem item, object? current, RegistryValueKind currentKind, string wallpaperRoot)
    {
        switch (current)
        {
            case null:
                return (null, null);
            case string s:
                if (IsOurImagePath(s, wallpaperRoot)) return (null, null);
                if (IsPolicyKey(item.SubKey) && Equal(item, s)) return (null, null);
                return (s, currentKind == RegistryValueKind.ExpandString
                    ? nameof(RegistryValueKind.ExpandString)
                    : nameof(RegistryValueKind.String));
            case int i:
                if (IsPolicyKey(item.SubKey) && Equal(item, i)) return (null, null);
                return (i.ToString(CultureInfo.InvariantCulture), nameof(RegistryValueKind.DWord));
            case long l:
                return (l.ToString(CultureInfo.InvariantCulture), nameof(RegistryValueKind.QWord));
            case byte[] b:
                return (Convert.ToBase64String(b), nameof(RegistryValueKind.Binary));
            case string[] multi:
                return (JsonSerializer.Serialize(multi), nameof(RegistryValueKind.MultiString));
            default:
                return (null, null);
        }
    }

    /// <summary>
    /// Restore one value: only while it still holds OUR data (a value someone else set since then is
    /// left alone). Ours = the data we wrote, any path inside the wallpaper folder, or — for the
    /// Control Panel wallpaper — Windows' transcode cache of our picture.
    /// </summary>
    internal static RestoreAction PlanRestore(MarkerValue m, object? current, string? wallpaperRoot = null, string? transcodedPath = null)
    {
        if (current is null) return RestoreAction.Skip;
        var kind = Enum.TryParse<RegistryValueKind>(m.OursKind, ignoreCase: true, out var k) ? k : RegistryValueKind.String;
        var ours = Equal(new RegItem(m.SubKey, m.Name, kind, m.Ours ?? ""), current);
        if (!ours && current is string s)
        {
            if (!string.IsNullOrWhiteSpace(wallpaperRoot) && IsOurImagePath(s, wallpaperRoot))
                ours = true;
            else if (!string.IsNullOrWhiteSpace(transcodedPath)
                     && string.Equals(m.SubKey, DesktopKey, StringComparison.OrdinalIgnoreCase)
                     && string.Equals(m.Name, "Wallpaper", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(s.Trim(), transcodedPath.Trim(), StringComparison.OrdinalIgnoreCase))
                ours = true;
        }
        if (!ours) return RestoreAction.Skip;
        return m.Prior is null ? RestoreAction.DeleteValue : RestoreAction.WritePrior;
    }

    /// <summary>Registry value + kind to put back for a recorded prior; null when it cannot be decoded.</summary>
    internal static (object Value, RegistryValueKind Kind)? PriorValue(MarkerValue m)
    {
        if (m.Prior is null) return null;
        if (!Enum.TryParse<RegistryValueKind>(m.PriorKind, ignoreCase: true, out var kind))
            kind = RegistryValueKind.String;
        try
        {
            return kind switch
            {
                RegistryValueKind.DWord => (int.Parse(m.Prior, NumberStyles.Integer, CultureInfo.InvariantCulture), kind),
                RegistryValueKind.QWord => (long.Parse(m.Prior, NumberStyles.Integer, CultureInfo.InvariantCulture), kind),
                RegistryValueKind.Binary => (Convert.FromBase64String(m.Prior), kind),
                RegistryValueKind.MultiString => (JsonSerializer.Deserialize<string[]>(m.Prior) ?? Array.Empty<string>(), kind),
                RegistryValueKind.ExpandString => (m.Prior, kind),
                _ => (m.Prior, RegistryValueKind.String),
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Value object for <see cref="RegistryKey.SetValue(string, object, RegistryValueKind)"/>.</summary>
    internal static object ItemValue(RegItem item) => item.Kind == RegistryValueKind.DWord
        ? int.Parse(item.Data, NumberStyles.Integer, CultureInfo.InvariantCulture)
        : item.Data;

    /// <summary>The path is inside our wallpaper folder.</summary>
    internal static bool IsOurImagePath(string? path, string wallpaperRoot)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(wallpaperRoot)) return false;
        var root = wallpaperRoot.Trim().Replace('/', '\\').TrimEnd('\\') + "\\";
        return path.Trim().Replace('/', '\\').StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>An unloaded hive must be mounted only when it does not hold this picture + style yet (or the last try failed).</summary>
    internal static bool NeedsHiveLoad(HiveEntry? e, WallpaperDesired d) =>
        e is null
        || e.Error != null
        || !string.Equals(e.Sha256, d.Sha256, StringComparison.Ordinal)
        || !string.Equals(e.Style, d.Style, StringComparison.Ordinal);

    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>The first bytes are a JPEG (FF D8 FF) / PNG signature matching the content type.</summary>
    internal static bool LooksLikeImage(string? contentType, ReadOnlySpan<byte> header) => ExtensionFor(contentType) switch
    {
        ".jpg" => header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF,
        ".png" => header.Length >= PngSignature.Length && header[..PngSignature.Length].SequenceEqual(PngSignature),
        _ => false,
    };

    /// <summary>
    /// Source picture of Windows' TranscodedWallpaper (HKCU\Control Panel\Desktop\TranscodedImageCache:
    /// UTF-16LE path from byte 24, NUL-terminated). null when absent or unreadable.
    /// </summary>
    internal static string? ParseTranscodedSource(byte[]? cache)
    {
        const int offset = 24;
        if (cache is null || cache.Length < offset + 2) return null;
        var end = offset;
        while (end + 1 < cache.Length && (cache[end] != 0 || cache[end + 1] != 0)) end += 2;
        if (end == offset) return null;
        try
        {
            var path = System.Text.Encoding.Unicode.GetString(cache, offset, end - offset).Trim();
            return path.Length == 0 ? null : path;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsDesktopWallpaperMarker(MarkerValue m) =>
        string.Equals(m.SubKey, DesktopKey, StringComparison.OrdinalIgnoreCase)
        && string.Equals(m.Name, "Wallpaper", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Once the web picture ends (removed on the web, switched off, or the tracker uninstalled) the
    /// desktop shows the Windows default wallpaper — not the account's earlier picture or slideshow.
    /// For the account's own desktop values this returns what to write instead of the recorded prior:
    /// Control Panel Wallpaper = <paramref name="windowsDefault"/> ("" = solid colour when Windows has
    /// no default picture), WallpaperStyle Fill, TileWallpaper off, Explorer BackgroundType picture.
    /// Null for every other value (policy values, JPEG quality …), which keep the normal prior/delete
    /// restore.
    /// </summary>
    internal static (object Value, RegistryValueKind Kind)? DefaultAfterRemoval(MarkerValue m, string? windowsDefault)
    {
        if (string.Equals(m.SubKey, DesktopKey, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(m.Name, "Wallpaper", StringComparison.OrdinalIgnoreCase))
                return (windowsDefault ?? "", RegistryValueKind.String);
            if (string.Equals(m.Name, "WallpaperStyle", StringComparison.OrdinalIgnoreCase))
                return ("10", RegistryValueKind.String);
            if (string.Equals(m.Name, "TileWallpaper", StringComparison.OrdinalIgnoreCase))
                return ("0", RegistryValueKind.String);
        }
        if (string.Equals(m.SubKey, ExplorerWallpapersKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(m.Name, "BackgroundType", StringComparison.OrdinalIgnoreCase))
            return (0, RegistryValueKind.DWord);
        return null;
    }

    /// <summary>
    /// The account's own Control Panel wallpaper to put back. When that was Windows' TranscodedWallpaper
    /// copy and the copy now holds OUR picture (its source is in the wallpaper folder), putting it back
    /// would keep showing ours — the Windows default picture is used instead ("" when there is none).
    /// </summary>
    internal static string RestoreWallpaperPath(string prior, string? transcodedPath, string? transcodedSource,
        string wallpaperRoot, string? windowsDefault)
    {
        if (IsOurImagePath(prior, wallpaperRoot)) return windowsDefault ?? "";
        var isTranscoded = !string.IsNullOrWhiteSpace(transcodedPath)
                           && string.Equals(prior.Trim(), transcodedPath.Trim(), StringComparison.OrdinalIgnoreCase);
        if (isTranscoded && IsOurImagePath(transcodedSource, wallpaperRoot)) return windowsDefault ?? "";
        return prior;
    }

    /// <summary>Windows' converted copy of the wallpaper in a profile.</summary>
    internal static string TranscodedPathFor(string profileDir) =>
        Path.Combine(profileDir, "AppData", "Roaming", "Microsoft", "Windows", "Themes", "TranscodedWallpaper");

    /// <summary>
    /// Key levels of <paramref name="subKey"/> that do not exist yet, deepest first (these are the
    /// keys we create — restore deletes them again only when they are empty).
    /// </summary>
    internal static IReadOnlyList<string> MissingKeyLevels(string subKey, Func<string, bool> exists)
    {
        var parts = subKey.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var missing = new List<string>();
        for (var n = parts.Length; n >= 1; n--)
        {
            var path = string.Join('\\', parts, 0, n);
            if (exists(path)) break;
            missing.Add(path);
        }
        return missing;
    }

    internal static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;

    // ── state.json (owner SYSTEM, readable by users; read by client.exe --wallpaper-apply) ──

    private static readonly JsonSerializerOptions ReadJson = new() { PropertyNameCaseInsensitive = true };

    internal static string StateJson(WallpaperDesired d, string imagePath) => JsonSerializer.Serialize(new WallpaperStateFile
    {
        Active = d.Active,
        Sha256 = d.Active ? d.Sha256 : "",
        ContentType = d.Active ? d.ContentType : "",
        Style = d.Style,
        Version = d.Version,
        Bytes = d.Active ? d.Bytes : 0,
        Path = d.Active ? imagePath : "",
    });

    /// <summary>state.json → desired; null when unreadable or invalid (the caller then treats it as off).</summary>
    internal static WallpaperDesired? ParseStateJson(string json)
    {
        try
        {
            var f = JsonSerializer.Deserialize<WallpaperStateFile>(json, ReadJson);
            if (f is null) return null;
            if (!f.Active) return WallpaperDesired.Off;
            return FromServer(new WallpaperServerState(true, f.Sha256, f.Bytes, f.ContentType, f.Style, f.Version));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ── marker.json (SYSTEM + Administrators only: other users' prior wallpaper paths) ──

    internal static string SerializeMarker(WallpaperMarker m) => JsonSerializer.Serialize(m);

    /// <summary>Throws <see cref="JsonException"/> on a corrupt file.</summary>
    internal static WallpaperMarker DeserializeMarker(string json)
    {
        var m = JsonSerializer.Deserialize<WallpaperMarker>(json, ReadJson) ?? new WallpaperMarker();
        var hives = new Dictionary<string, HiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, entry) in m.Hives ?? new Dictionary<string, HiveEntry>())
        {
            if (string.IsNullOrWhiteSpace(key) || entry is null) continue;
            entry.Items ??= new List<MarkerValue>();
            entry.CreatedKeys ??= new List<string>();
            entry.Sha256 ??= "";
            entry.Style ??= "";
            hives[key] = entry;
        }
        m.Hives = hives;
        return m;
    }
}

/// <summary>Shape of <c>wallpaper\state.json</c>.</summary>
internal sealed class WallpaperStateFile
{
    [JsonPropertyName("active")] public bool Active { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("contentType")] public string ContentType { get; set; } = "";
    [JsonPropertyName("style")] public string Style { get; set; } = "stretch";
    [JsonPropertyName("version")] public long Version { get; set; }
    [JsonPropertyName("bytes")] public long Bytes { get; set; }
    [JsonPropertyName("path")] public string Path { get; set; } = "";
}

/// <summary>
/// <c>wallpaper\marker.json</c>: every value we changed, per hive (key = profile SID, "Default" or
/// "HKLM"), with the data it had before — so Remove / uninstall put back exactly what was there.
/// </summary>
internal sealed class WallpaperMarker
{
    public int Version { get; set; } = 1;
    public Dictionary<string, HiveEntry> Hives { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class HiveEntry
{
    /// <summary>Picture + style this hive holds ('' until the first complete write).</summary>
    public string Sha256 { get; set; } = "";
    public string Style { get; set; } = "";
    public List<MarkerValue> Items { get; set; } = new();
    /// <summary>Keys we created (deleted on restore only when empty).</summary>
    public List<string> CreatedKeys { get; set; } = new();
    /// <summary>Last failure for this hive (e.g. profile in use); null = fine.</summary>
    public string? Error { get; set; }
}

internal sealed class MarkerValue
{
    public string SubKey { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>What we write (DWORD as invariant decimal).</summary>
    public string Ours { get; set; } = "";
    public string OursKind { get; set; } = "";
    /// <summary>Data before our first write; null = the value did not exist. Binary as base64.</summary>
    public string? Prior { get; set; }
    public string? PriorKind { get; set; }
}
