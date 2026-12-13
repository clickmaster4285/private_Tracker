using System.Text;
using AlphaAITracker.Service;
using Microsoft.Win32;
using Xunit;

namespace client.Tests;

/// <summary>Pure rules of the web desktop wallpaper (no registry, no files).</summary>
public class WallpaperPlanTests
{
    private const string Root = @"C:\ProgramData\AlphaAITracker\wallpaper";
    private static readonly string Sha = new('a', 64);
    private static readonly string Image = Root + @"\" + new string('a', 64) + ".jpg";
    private const string Transcoded = @"C:\Users\fahad\AppData\Roaming\Microsoft\Windows\Themes\TranscodedWallpaper";

    private static RegItem Item(string subKey, string name) =>
        WallpaperPlan.UserItems(Image, "fill").Single(i => i.SubKey == subKey && i.Name == name);

    [Theory]
    [InlineData("fill", "fill")]
    [InlineData(" FIT ", "fit")]
    [InlineData("Stretch", "stretch")]
    [InlineData("center", "center")]
    [InlineData("tile", "tile")]
    [InlineData("span", "span")]
    [InlineData("centre", "stretch")]
    [InlineData("", "stretch")]
    [InlineData(null, "stretch")]
    public void NormalizeStyle_KnownOrFill(string? style, string expected) =>
        Assert.Equal(expected, WallpaperPlan.NormalizeStyle(style));

    [Theory]
    [InlineData("fill", "4", "10", "0")]
    [InlineData("fit", "3", "6", "0")]
    [InlineData("stretch", "2", "2", "0")]
    [InlineData("center", "0", "0", "0")]
    [InlineData("tile", "1", "0", "1")]
    [InlineData("span", "5", "22", "0")]
    [InlineData("whatever", "4", "10", "0")]
    public void MapStyle_PolicyDesktopTile(string style, string policy, string desktop, string tile)
    {
        var m = WallpaperPlan.MapStyle(style);
        Assert.Equal(policy, m.Policy);
        Assert.Equal(desktop, m.Desktop);
        Assert.Equal(tile, m.Tile);
    }

    [Fact]
    public void UserItems_NineValuesWithKinds()
    {
        var items = WallpaperPlan.UserItems(Image, "tile");
        Assert.Equal(9, items.Count);
        Assert.Equal(9, items.Select(i => i.SubKey + "|" + i.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        void Has(string subKey, string name, RegistryValueKind kind, string data)
        {
            var i = items.Single(x => x.SubKey == subKey && x.Name == name);
            Assert.Equal(kind, i.Kind);
            Assert.Equal(data, i.Data);
        }

        Has(WallpaperPlan.PolicySystemKey, "Wallpaper", RegistryValueKind.String, Image);
        Has(WallpaperPlan.PolicySystemKey, "WallpaperStyle", RegistryValueKind.String, "1");
        Has(WallpaperPlan.PolicyActiveDesktopKey, "NoChangingWallPaper", RegistryValueKind.DWord, "1");
        Has(WallpaperPlan.DesktopKey, "Wallpaper", RegistryValueKind.String, Image);
        Has(WallpaperPlan.DesktopKey, "WallpaperStyle", RegistryValueKind.String, "0");
        Has(WallpaperPlan.DesktopKey, "TileWallpaper", RegistryValueKind.String, "1");
        Has(WallpaperPlan.DesktopKey, "JPEGImportQuality", RegistryValueKind.DWord, "100");
        Has(WallpaperPlan.ExplorerWallpapersKey, "BackgroundType", RegistryValueKind.DWord, "0");
        Has(WallpaperPlan.CloudContentKey, "DisableSpotlightCollectionOnDesktop", RegistryValueKind.DWord, "1");
    }

    [Fact]
    public void MachineItems_PreventChangingForEveryAccount()
    {
        var i = Assert.Single(WallpaperPlan.MachineItems());
        Assert.Equal(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\ActiveDesktop", i.SubKey);
        Assert.Equal("NoChangingWallPaper", i.Name);
        Assert.Equal(RegistryValueKind.DWord, i.Kind);
        Assert.Equal("1", i.Data);
    }

    [Theory]
    [InlineData("S-1-5-21-1111111111-2222222222-3333333333-1001", true)]
    [InlineData("S-1-12-1-1234567890-1234567890-1234567890-1234567890", true)]
    [InlineData("S-1-5-18", false)]
    [InlineData("S-1-5-19", false)]
    [InlineData(".DEFAULT", false)]
    [InlineData("S-1-5-21-1111111111-2222222222-3333333333-1001_Classes", false)]
    [InlineData("S-1-5-21-1111111111-2222222222-3333333333-1001.bak", false)]
    [InlineData("S-1-5-21-1111111111-2222222222-1001", false)]
    [InlineData("AlphaAITrackerWP-Default", false)]
    [InlineData(null, false)]
    public void IsProfileSid_ProfilesOnly(string? sid, bool expected) =>
        Assert.Equal(expected, WallpaperPlan.IsProfileSid(sid));

    [Theory]
    [InlineData("image/jpeg", ".jpg")]
    [InlineData(" IMAGE/PNG ", ".png")]
    [InlineData("image/gif", null)]
    [InlineData("image/webp", null)]
    [InlineData(null, null)]
    public void ExtensionFor_JpegPngOnly(string? contentType, string? expected) =>
        Assert.Equal(expected, WallpaperPlan.ExtensionFor(contentType));

    [Fact]
    public void IsHex64_OnlySha256Hex()
    {
        Assert.True(WallpaperPlan.IsHex64(Sha));
        Assert.True(WallpaperPlan.IsHex64(new string('F', 64)));
        Assert.False(WallpaperPlan.IsHex64(new string('a', 63)));
        Assert.False(WallpaperPlan.IsHex64(new string('g', 64)));
        Assert.False(WallpaperPlan.IsHex64(@"..\..\Windows\win.ini"));
        Assert.False(WallpaperPlan.IsHex64(null));
    }

    [Fact]
    public void FromServer_MissingKeyIsNoInformation() =>
        Assert.Null(WallpaperPlan.FromServer(null));

    [Fact]
    public void FromServer_InactiveIsOff()
    {
        var d = WallpaperPlan.FromServer(new WallpaperServerState(false, Sha, 1234, "image/jpeg", "fit", 7));
        Assert.Same(WallpaperDesired.Off, d);
        Assert.Equal("off", d!.Key);
    }

    [Fact]
    public void FromServer_ActiveIsNormalized()
    {
        var d = WallpaperPlan.FromServer(new WallpaperServerState(true, new string('A', 64), 1234, " Image/JPEG ", "SPAN", 7));
        Assert.NotNull(d);
        Assert.True(d!.Active);
        Assert.Equal(Sha, d.Sha256);
        Assert.Equal("image/jpeg", d.ContentType);
        Assert.Equal("span", d.Style);
        Assert.Equal(7, d.Version);
        Assert.Equal(1234, d.Bytes);
        Assert.Equal(Sha + "|span", d.Key);
    }

    [Fact]
    public void FromServer_UnknownStyleIsFill() =>
        Assert.Equal("stretch", WallpaperPlan.FromServer(new WallpaperServerState(true, Sha, 10, "image/png", "mosaic", 1))!.Style);

    [Theory]
    [InlineData("abc", "image/jpeg", 10L)]
    [InlineData(null, "image/jpeg", 10L)]
    [InlineData("SHA", "image/gif", 10L)]
    [InlineData("SHA", null, 10L)]
    [InlineData("SHA", "image/jpeg", 0L)]
    [InlineData("SHA", "image/jpeg", -5L)]
    [InlineData("SHA", "image/jpeg", 20L * 1024 * 1024 + 1)]
    public void FromServer_InvalidActiveIsNoInformation(string? sha, string? type, long bytes)
    {
        var s = sha == "SHA" ? Sha : sha;
        Assert.Null(WallpaperPlan.FromServer(new WallpaperServerState(true, s, bytes, type, "fill", 1)));
    }

    [Fact]
    public void FromServer_MaxSizeAccepted() =>
        Assert.NotNull(WallpaperPlan.FromServer(new WallpaperServerState(true, Sha, WallpaperPlan.MaxBytes, "image/jpeg", "fill", 1)));

    [Fact]
    public void Equal_DwordStringAndMissing()
    {
        var dword = Item(WallpaperPlan.PolicyActiveDesktopKey, "NoChangingWallPaper");
        Assert.True(WallpaperPlan.Equal(dword, 1));
        Assert.False(WallpaperPlan.Equal(dword, 0));
        Assert.False(WallpaperPlan.Equal(dword, "1"));
        Assert.False(WallpaperPlan.Equal(dword, null));

        var path = Item(WallpaperPlan.PolicySystemKey, "Wallpaper");
        Assert.True(WallpaperPlan.Equal(path, Image.ToUpperInvariant() + " "));
        Assert.False(WallpaperPlan.Equal(path, @"C:\Users\fahad\Pictures\beach.jpg"));
        Assert.False(WallpaperPlan.Equal(path, 1));
    }

    [Fact]
    public void Drifted_ListsOnlyWhatDiffers()
    {
        var items = WallpaperPlan.UserItems(Image, "fill");
        var current = items.ToDictionary(i => i.SubKey + "|" + i.Name, i => (object?)WallpaperPlan.ItemValue(i));
        current[WallpaperPlan.PolicySystemKey + "|Wallpaper"] = null;                     // deleted by an admin
        current[WallpaperPlan.DesktopKey + "|WallpaperStyle"] = "2";                       // changed
        current[WallpaperPlan.DesktopKey + "|Wallpaper"] = Transcoded;                     // Windows' copy: fine

        var drifted = WallpaperPlan.Drifted(items, i => current[i.SubKey + "|" + i.Name], Transcoded);
        Assert.Equal(2, drifted.Count);
        Assert.Contains(drifted, i => i.SubKey == WallpaperPlan.PolicySystemKey && i.Name == "Wallpaper");
        Assert.Contains(drifted, i => i.SubKey == WallpaperPlan.DesktopKey && i.Name == "WallpaperStyle");
    }

    [Fact]
    public void InSync_ControlPanelWallpaperEmptyOrTranscodedIsFine()
    {
        var cp = Item(WallpaperPlan.DesktopKey, "Wallpaper");
        Assert.True(WallpaperPlan.InSync(cp, "", Transcoded));
        Assert.True(WallpaperPlan.InSync(cp, Transcoded.ToLowerInvariant(), Transcoded));
        Assert.True(WallpaperPlan.InSync(cp, Image, Transcoded));
        Assert.False(WallpaperPlan.InSync(cp, null, Transcoded));
        Assert.False(WallpaperPlan.InSync(cp, @"C:\Users\fahad\Pictures\beach.jpg", Transcoded));
        // Only the Control Panel picture is lenient; the policy value must match exactly.
        Assert.False(WallpaperPlan.InSync(Item(WallpaperPlan.PolicySystemKey, "Wallpaper"), "", Transcoded));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("IMAGE", false)]
    [InlineData("TRANSCODED", false)]
    [InlineData(@"C:\Users\fahad\Pictures\beach.jpg", true)]
    public void IsConsoleDrift_OnlyAnotherPicture(string? cp, bool expected)
    {
        var value = cp == "IMAGE" ? Image : cp == "TRANSCODED" ? Transcoded : cp;
        Assert.Equal(expected, WallpaperPlan.IsConsoleDrift(value, Image, Transcoded));
    }

    [Theory]
    [InlineData(@"Software\Microsoft\Windows\CurrentVersion\Policies\System", true)]
    [InlineData(@"Software\Policies\Microsoft\Windows\CloudContent", true)]
    [InlineData(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\ActiveDesktop", true)]
    [InlineData(@"Control Panel\Desktop", false)]
    [InlineData(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Wallpapers", false)]
    [InlineData(@"Software\PoliciesX\Foo", false)]
    public void IsPolicyKey_PoliciesBranchOnly(string subKey, bool expected) =>
        Assert.Equal(expected, WallpaperPlan.IsPolicyKey(subKey));

    [Fact]
    public void PriorFor_NeverRecordsOurOwnValue()
    {
        // A picture in our folder (an older web wallpaper) is never "the user's own".
        Assert.Equal((null, null), WallpaperPlan.PriorFor(Item(WallpaperPlan.DesktopKey, "Wallpaper"),
            Root + @"\" + new string('b', 64) + ".png", RegistryValueKind.String, Root));
        Assert.Equal((null, null), WallpaperPlan.PriorFor(Item(WallpaperPlan.PolicySystemKey, "Wallpaper"),
            Image, RegistryValueKind.String, Root));
        // Policy values that already equal ours (e.g. marker lost after a crash) restore to "absent".
        Assert.Equal((null, null), WallpaperPlan.PriorFor(Item(WallpaperPlan.PolicyActiveDesktopKey, "NoChangingWallPaper"),
            1, RegistryValueKind.DWord, Root));
        Assert.Equal((null, null), WallpaperPlan.PriorFor(Item(WallpaperPlan.PolicySystemKey, "WallpaperStyle"),
            "4", RegistryValueKind.String, Root));
        Assert.Equal((null, null), WallpaperPlan.PriorFor(Item(WallpaperPlan.DesktopKey, "Wallpaper"),
            null, RegistryValueKind.Unknown, Root));
    }

    [Fact]
    public void PriorFor_KeepsTheAccountsOwnData()
    {
        Assert.Equal((@"C:\Users\fahad\Pictures\beach.jpg", "String"), WallpaperPlan.PriorFor(
            Item(WallpaperPlan.DesktopKey, "Wallpaper"), @"C:\Users\fahad\Pictures\beach.jpg", RegistryValueKind.String, Root));
        // Preferences keep their real data even when it equals ours ("10" = Fill is the Windows default).
        Assert.Equal(("10", "String"), WallpaperPlan.PriorFor(
            Item(WallpaperPlan.DesktopKey, "WallpaperStyle"), "10", RegistryValueKind.String, Root));
        Assert.Equal(("100", "DWord"), WallpaperPlan.PriorFor(
            Item(WallpaperPlan.DesktopKey, "JPEGImportQuality"), 100, RegistryValueKind.DWord, Root));
        Assert.Equal(("0", "DWord"), WallpaperPlan.PriorFor(
            Item(WallpaperPlan.PolicyActiveDesktopKey, "NoChangingWallPaper"), 0, RegistryValueKind.DWord, Root));
        Assert.Equal(("%SystemRoot%\\web\\a.jpg", "ExpandString"), WallpaperPlan.PriorFor(
            Item(WallpaperPlan.DesktopKey, "Wallpaper"), "%SystemRoot%\\web\\a.jpg", RegistryValueKind.ExpandString, Root));
        Assert.Equal(("AQID", "Binary"), WallpaperPlan.PriorFor(
            Item(WallpaperPlan.ExplorerWallpapersKey, "BackgroundType"), new byte[] { 1, 2, 3 }, RegistryValueKind.Binary, Root));
        Assert.Equal(("[\"a\",\"b\"]", "MultiString"), WallpaperPlan.PriorFor(
            Item(WallpaperPlan.DesktopKey, "TileWallpaper"), new[] { "a", "b" }, RegistryValueKind.MultiString, Root));
        Assert.Equal(("5", "QWord"), WallpaperPlan.PriorFor(
            Item(WallpaperPlan.ExplorerWallpapersKey, "BackgroundType"), 5L, RegistryValueKind.QWord, Root));
    }

    private static MarkerValue Marker(RegItem item, string? prior, string? priorKind = null) => new()
    {
        SubKey = item.SubKey,
        Name = item.Name,
        Ours = item.Data,
        OursKind = item.Kind.ToString(),
        Prior = prior,
        PriorKind = priorKind ?? (prior is null ? null : "String"),
    };

    [Fact]
    public void PlanRestore_OnlyWhileItStillHoldsOurs()
    {
        var cp = Item(WallpaperPlan.DesktopKey, "Wallpaper");
        var withPrior = Marker(cp, @"C:\Users\fahad\Pictures\beach.jpg");
        var noPrior = Marker(cp, null);

        Assert.Equal(WallpaperPlan.RestoreAction.WritePrior, WallpaperPlan.PlanRestore(withPrior, Image, Root, Transcoded));
        Assert.Equal(WallpaperPlan.RestoreAction.DeleteValue, WallpaperPlan.PlanRestore(noPrior, Image, Root, Transcoded));
        Assert.Equal(WallpaperPlan.RestoreAction.Skip, WallpaperPlan.PlanRestore(withPrior, null, Root, Transcoded));
        // Someone set another picture since: leave it alone.
        Assert.Equal(WallpaperPlan.RestoreAction.Skip,
            WallpaperPlan.PlanRestore(withPrior, @"C:\Users\fahad\Pictures\dog.jpg", Root, Transcoded));
        // An older picture of ours, or Windows' transcoded copy of ours, still counts as ours.
        Assert.Equal(WallpaperPlan.RestoreAction.WritePrior,
            WallpaperPlan.PlanRestore(withPrior, Root + @"\" + new string('c', 64) + ".png", Root, Transcoded));
        Assert.Equal(WallpaperPlan.RestoreAction.WritePrior, WallpaperPlan.PlanRestore(withPrior, Transcoded, Root, Transcoded));

        var dword = Marker(Item(WallpaperPlan.PolicyActiveDesktopKey, "NoChangingWallPaper"), null);
        Assert.Equal(WallpaperPlan.RestoreAction.DeleteValue, WallpaperPlan.PlanRestore(dword, 1, Root));
        Assert.Equal(WallpaperPlan.RestoreAction.Skip, WallpaperPlan.PlanRestore(dword, 0, Root));
    }

    [Fact]
    public void DefaultAfterRemoval_DesktopGoesToWindowsDefault_PoliciesUseNormalRestore()
    {
        const string def = @"C:\Windows\Web\Wallpaper\Windows\img0.jpg";
        Assert.Equal(((object)def, RegistryValueKind.String),
            WallpaperPlan.DefaultAfterRemoval(Marker(Item(WallpaperPlan.DesktopKey, "Wallpaper"), @"C:\Users\fahad\Pictures\beach.jpg"), def));
        // No Windows default picture on this PC: solid colour.
        Assert.Equal(((object)"", RegistryValueKind.String),
            WallpaperPlan.DefaultAfterRemoval(Marker(Item(WallpaperPlan.DesktopKey, "Wallpaper"), null), null));
        Assert.Equal(((object)"10", RegistryValueKind.String),
            WallpaperPlan.DefaultAfterRemoval(Marker(Item(WallpaperPlan.DesktopKey, "WallpaperStyle"), "2"), def));
        Assert.Equal(((object)"0", RegistryValueKind.String),
            WallpaperPlan.DefaultAfterRemoval(Marker(Item(WallpaperPlan.DesktopKey, "TileWallpaper"), "1"), def));
        // An earlier slideshow / Spotlight is not brought back either.
        Assert.Equal(((object)0, RegistryValueKind.DWord),
            WallpaperPlan.DefaultAfterRemoval(Marker(Item(WallpaperPlan.ExplorerWallpapersKey, "BackgroundType"), "2", "DWord"), def));
        // Policy values and the rest keep the prior/delete restore.
        Assert.Null(WallpaperPlan.DefaultAfterRemoval(Marker(Item(WallpaperPlan.PolicySystemKey, "Wallpaper"), null), def));
        Assert.Null(WallpaperPlan.DefaultAfterRemoval(Marker(Item(WallpaperPlan.PolicyActiveDesktopKey, "NoChangingWallPaper"), null), def));
        Assert.Null(WallpaperPlan.DefaultAfterRemoval(Marker(Item(WallpaperPlan.DesktopKey, "JPEGImportQuality"), null), def));
    }

    [Fact]
    public void LostMarker_RebuiltFromCurrentValues_NeverRestoresOurWallpaper()
    {
        // Every value already holds ours (marker.json lost): the rebuilt priors must not write ours back.
        foreach (var item in WallpaperPlan.UserItems(Image, "fill").Where(i => WallpaperPlan.IsPolicyKey(i.SubKey)
                     || WallpaperPlan.IsDesktopWallpaperItem(i)))
        {
            var current = WallpaperPlan.ItemValue(item);
            var (prior, kind) = WallpaperPlan.PriorFor(item, current, item.Kind, Root);
            Assert.Null(prior);
            var m = Marker(item, prior, kind);
            Assert.Equal(WallpaperPlan.RestoreAction.DeleteValue, WallpaperPlan.PlanRestore(m, current, Root));
        }
    }

    [Fact]
    public void PriorValue_DecodesEveryKind()
    {
        Assert.Null(WallpaperPlan.PriorValue(new MarkerValue { Prior = null }));
        Assert.Equal((object)7, WallpaperPlan.PriorValue(new MarkerValue { Prior = "7", PriorKind = "DWord" })!.Value.Value);
        Assert.Equal(RegistryValueKind.QWord, WallpaperPlan.PriorValue(new MarkerValue { Prior = "9", PriorKind = "QWord" })!.Value.Kind);
        Assert.Equal(new byte[] { 1, 2, 3 }, WallpaperPlan.PriorValue(new MarkerValue { Prior = "AQID", PriorKind = "Binary" })!.Value.Value);
        Assert.Equal(new[] { "a", "b" }, WallpaperPlan.PriorValue(new MarkerValue { Prior = "[\"a\",\"b\"]", PriorKind = "MultiString" })!.Value.Value);
        var expand = WallpaperPlan.PriorValue(new MarkerValue { Prior = "%WINDIR%\\a.jpg", PriorKind = "ExpandString" })!.Value;
        Assert.Equal(RegistryValueKind.ExpandString, expand.Kind);
        Assert.Equal(RegistryValueKind.String, WallpaperPlan.PriorValue(new MarkerValue { Prior = "x", PriorKind = "bogus" })!.Value.Kind);
        Assert.Null(WallpaperPlan.PriorValue(new MarkerValue { Prior = "not a number", PriorKind = "DWord" }));
    }

    [Theory]
    [InlineData(@"C:\ProgramData\AlphaAITracker\wallpaper\x.jpg", true)]
    [InlineData(@"c:\programdata\alphaaitracker\WALLPAPER\x.jpg", true)]
    [InlineData("C:/ProgramData/AlphaAITracker/wallpaper/x.jpg", true)]
    [InlineData(@"C:\ProgramData\AlphaAITracker\wallpaperX\x.jpg", false)]
    [InlineData(@"C:\ProgramData\AlphaAITracker\wallpaper", false)]
    [InlineData(@"C:\Users\fahad\Pictures\x.jpg", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsOurImagePath_InsideTheFolderOnly(string? path, bool expected)
    {
        Assert.Equal(expected, WallpaperPlan.IsOurImagePath(path, Root));
        Assert.Equal(expected, WallpaperPlan.IsOurImagePath(path, Root + @"\"));
    }

    [Fact]
    public void NeedsHiveLoad_OnlyWhenThePictureOrStyleIsNotThereYet()
    {
        var d = new WallpaperDesired(true, Sha, "image/jpeg", "fill", 3, 100);
        Assert.True(WallpaperPlan.NeedsHiveLoad(null, d));
        Assert.False(WallpaperPlan.NeedsHiveLoad(new HiveEntry { Sha256 = Sha, Style = "fill" }, d));
        Assert.True(WallpaperPlan.NeedsHiveLoad(new HiveEntry { Sha256 = Sha, Style = "fit" }, d));
        Assert.True(WallpaperPlan.NeedsHiveLoad(new HiveEntry { Sha256 = new string('b', 64), Style = "fill" }, d));
        Assert.True(WallpaperPlan.NeedsHiveLoad(new HiveEntry { Sha256 = Sha, Style = "fill", Error = "profile in use" }, d));
    }

    [Fact]
    public void MissingKeyLevels_DeepestFirstUpToAnExistingKey()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Software", @"Software\Policies", @"Software\Policies\Microsoft" };
        Assert.Equal(new[] { @"Software\Policies\Microsoft\Windows\CloudContent", @"Software\Policies\Microsoft\Windows" },
            WallpaperPlan.MissingKeyLevels(WallpaperPlan.CloudContentKey, existing.Contains));
        existing.Add(@"Software\Policies\Microsoft\Windows");
        existing.Add(WallpaperPlan.CloudContentKey);
        Assert.Empty(WallpaperPlan.MissingKeyLevels(WallpaperPlan.CloudContentKey, existing.Contains));
    }

    [Fact]
    public void Marker_RoundTrip_KeepsPriorsAndIgnoresCase()
    {
        var m = new WallpaperMarker();
        m.Hives["S-1-5-21-1-2-3-1001"] = new HiveEntry
        {
            Sha256 = Sha,
            Style = "fit",
            Items =
            {
                Marker(Item(WallpaperPlan.PolicySystemKey, "Wallpaper"), null),
                Marker(Item(WallpaperPlan.DesktopKey, "JPEGImportQuality"), "85", "DWord"),
            },
            CreatedKeys = { WallpaperPlan.CloudContentKey },
        };
        m.Hives["HKLM"] = new HiveEntry { Error = "x" };

        var back = WallpaperPlan.DeserializeMarker(WallpaperPlan.SerializeMarker(m));
        Assert.Equal(2, back.Hives.Count);
        var e = back.Hives["s-1-5-21-1-2-3-1001"];
        Assert.Equal(Sha, e.Sha256);
        Assert.Equal("fit", e.Style);
        Assert.Null(e.Items[0].Prior);
        Assert.Equal("85", e.Items[1].Prior);
        Assert.Equal("DWord", e.Items[1].PriorKind);
        Assert.Equal("DWord", e.Items[1].OursKind);
        Assert.Equal(new[] { WallpaperPlan.CloudContentKey }, e.CreatedKeys);
        Assert.Equal("x", back.Hives["hklm"].Error);
    }

    [Fact]
    public void Marker_NullListsAreNormalized()
    {
        var back = WallpaperPlan.DeserializeMarker("{\"Version\":1,\"Hives\":{\"Default\":{\"Items\":null,\"CreatedKeys\":null}}}");
        Assert.Empty(back.Hives["default"].Items);
        Assert.Empty(back.Hives["default"].CreatedKeys);
        Assert.Empty(WallpaperPlan.DeserializeMarker("{\"Hives\":null}").Hives);
    }

    [Fact]
    public void StateJson_RoundTripAndOff()
    {
        var d = new WallpaperDesired(true, Sha, "image/png", "center", 12, 4096);
        var json = WallpaperPlan.StateJson(d, Root + @"\" + Sha + ".png");
        Assert.Contains("\"active\":true", json);
        Assert.Contains("\"sha256\":\"" + Sha + "\"", json);
        Assert.Equal(d, WallpaperPlan.ParseStateJson(json));

        var off = WallpaperPlan.StateJson(WallpaperDesired.Off, "ignored");
        Assert.Contains("\"path\":\"\"", off);
        Assert.Same(WallpaperDesired.Off, WallpaperPlan.ParseStateJson(off));
        Assert.Null(WallpaperPlan.ParseStateJson("not json"));
        Assert.Null(WallpaperPlan.ParseStateJson("{\"active\":true,\"sha256\":\"..\\\\evil\",\"contentType\":\"image/jpeg\",\"bytes\":5}"));
    }

    [Fact]
    public void ShaOfImageFile_OurPicturesOnly()
    {
        Assert.Equal(Sha, WallpaperPlan.ShaOfImageFile(Sha + ".jpg"));
        Assert.Equal(Sha, WallpaperPlan.ShaOfImageFile(new string('A', 64) + ".PNG"));
        Assert.Null(WallpaperPlan.ShaOfImageFile(Sha + ".jpg.part"));
        Assert.Null(WallpaperPlan.ShaOfImageFile(Sha + ".gif"));
        Assert.Null(WallpaperPlan.ShaOfImageFile("state.json"));
    }

    [Fact]
    public void LooksLikeImage_SignatureMatchesType()
    {
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10 };
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0 };
        Assert.True(WallpaperPlan.LooksLikeImage("image/jpeg", jpeg));
        Assert.True(WallpaperPlan.LooksLikeImage("image/png", png));
        Assert.False(WallpaperPlan.LooksLikeImage("image/png", jpeg));
        Assert.False(WallpaperPlan.LooksLikeImage("image/jpeg", png));
        Assert.False(WallpaperPlan.LooksLikeImage("image/gif", jpeg));
        Assert.False(WallpaperPlan.LooksLikeImage("image/png", png.AsSpan(0, 4)));
        Assert.False(WallpaperPlan.LooksLikeImage("image/jpeg", Encoding.ASCII.GetBytes("MZ\x90\0")));
    }

    internal static byte[] TranscodedCache(string? source)
    {
        var bytes = new byte[24 + 520];
        bytes[0] = 0x7A; // header content is not read
        if (source != null)
            Encoding.Unicode.GetBytes(source).CopyTo(bytes, 24);
        return bytes;
    }

    [Fact]
    public void ParseTranscodedSource_PathFromByte24()
    {
        Assert.Equal(@"C:\Users\fahad\Pictures\beach.jpg", WallpaperPlan.ParseTranscodedSource(TranscodedCache(@"C:\Users\fahad\Pictures\beach.jpg")));
        Assert.Null(WallpaperPlan.ParseTranscodedSource(TranscodedCache(null)));
        Assert.Null(WallpaperPlan.ParseTranscodedSource(null));
        Assert.Null(WallpaperPlan.ParseTranscodedSource(new byte[10]));
        // No terminating NUL: read to the end of the value.
        var full = new byte[24].Concat(Encoding.Unicode.GetBytes(@"D:\a.png")).ToArray();
        Assert.Equal(@"D:\a.png", WallpaperPlan.ParseTranscodedSource(full));
    }

    [Fact]
    public void RestoreWallpaperPath_NeverPutsOurPictureBack()
    {
        const string def = @"C:\Windows\Web\Wallpaper\Windows\img0.jpg";
        const string beach = @"C:\Users\fahad\Pictures\beach.jpg";
        Assert.Equal(beach, WallpaperPlan.RestoreWallpaperPath(beach, Transcoded, Image, Root, def));
        // The account's own value was Windows' transcoded copy, which now holds OUR picture.
        Assert.Equal(def, WallpaperPlan.RestoreWallpaperPath(Transcoded, Transcoded, Image, Root, def));
        Assert.Equal("", WallpaperPlan.RestoreWallpaperPath(Transcoded, Transcoded, Image, Root, null));
        // The transcoded copy is still the account's own picture: keep it.
        Assert.Equal(Transcoded, WallpaperPlan.RestoreWallpaperPath(Transcoded, Transcoded, beach, Root, def));
        Assert.Equal(def, WallpaperPlan.RestoreWallpaperPath(Image, Transcoded, null, Root, def));
        Assert.Equal("", WallpaperPlan.RestoreWallpaperPath("", Transcoded, Image, Root, def));
    }
}
