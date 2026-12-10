using AlphaAITracker.Service;
using client.Services;
using Xunit;

namespace client.Tests;

/// <summary><c>client.exe --wallpaper-apply</c>: what the session helper shows (pure decision only).</summary>
public class WallpaperApplyDecisionTests
{
    private const string Root = @"C:\ProgramData\AlphaAITracker\wallpaper";
    private static readonly string Image = Root + @"\" + new string('a', 64) + ".jpg";
    private const string Transcoded = @"C:\Users\fahad\AppData\Roaming\Microsoft\Windows\Themes\TranscodedWallpaper";
    private const string Beach = @"C:\Users\fahad\Pictures\beach.jpg";
    private const string Default = @"C:\Windows\Web\Wallpaper\Windows\img0.jpg";

    private static readonly Func<string, bool> AllExist = _ => true;
    private static readonly Func<string, bool> NoneExist = _ => false;

    private static WallpaperApplyCli.ApplyDecision Removed(string? shown, string? registry, string? transcodedSource,
        Func<string, bool>? exists = null, string? windowsDefault = Default) =>
        WallpaperApplyCli.Decide(false, "", false, shown, registry, exists ?? AllExist, windowsDefault, Root, Transcoded, transcodedSource);

    [Fact]
    public void Active_PictureOnDisk_IsShown()
    {
        var d = WallpaperApplyCli.Decide(true, Image, true, Beach, Beach, AllExist, Default, Root, Transcoded, Beach);
        Assert.Equal(WallpaperApplyCli.ApplyAction.Set, d.Action);
        Assert.Equal(Image, d.Path);
    }

    [Fact]
    public void Active_PictureMissing_Fails()
    {
        var d = WallpaperApplyCli.Decide(true, Image, false, Beach, Beach, AllExist, Default, Root, Transcoded, null);
        Assert.Equal(WallpaperApplyCli.ApplyAction.Fail, d.Action);
    }

    [Fact]
    public void Removed_OursNotOnScreen_NothingToDo()
    {
        Assert.Equal(WallpaperApplyCli.ApplyAction.NoOp, Removed(Beach, Beach, Beach).Action);
        Assert.Equal(WallpaperApplyCli.ApplyAction.NoOp, Removed(Transcoded, Transcoded, Beach).Action);
        Assert.Equal(WallpaperApplyCli.ApplyAction.NoOp, Removed(null, null, null).Action);
    }

    [Fact]
    public void Removed_OursOnScreen_WindowsDefaultNotEarlierPicture()
    {
        var d = Removed(Image, Beach, Image);
        Assert.Equal(WallpaperApplyCli.ApplyAction.Set, d.Action);
        Assert.Equal(Default, d.Path);
        // Shown through Windows' transcoded copy of ours.
        Assert.Equal(Default, Removed(Transcoded, Beach, Image).Path);
    }

    [Fact]
    public void Removed_NoWindowsDefault_SolidColour()
    {
        Assert.Equal(Default, Removed(Image, Beach, Image, NoneExist).Path);
        var none = Removed(Image, Beach, Image, NoneExist, windowsDefault: null);
        Assert.Equal(WallpaperApplyCli.ApplyAction.Set, none.Action);
        Assert.Equal("", none.Path);
    }

    [Fact]
    public void Removed_EarlierSolidColour_WindowsDefault()
    {
        var d = Removed(Image, "", Image);
        Assert.Equal(WallpaperApplyCli.ApplyAction.Set, d.Action);
        Assert.Equal(Default, d.Path);
    }

    [Fact]
    public void Removed_ValueMissing_WindowsDefault() =>
        Assert.Equal(Default, Removed(Image, null, Image).Path);

    [Fact]
    public void Removed_TranscodedCopyHoldsOurs_NeverShownAgain()
    {
        var d = Removed(Transcoded, Transcoded, Image);
        Assert.Equal(WallpaperApplyCli.ApplyAction.Set, d.Action);
        Assert.Equal(Default, d.Path);
    }

    [Fact]
    public void Removed_RegistryStillOurs_WindowsDefault() =>
        Assert.Equal(Default, Removed(Image, Image, Image).Path);

    [Theory]
    [InlineData("fill")]
    [InlineData("fit")]
    [InlineData("stretch")]
    [InlineData("center")]
    [InlineData("tile")]
    [InlineData("span")]
    [InlineData("unknown")]
    [InlineData(null)]
    public void DesktopStyle_SameAsTheService(string? style)
    {
        var helper = WallpaperApplyCli.DesktopStyle(style);
        var service = WallpaperPlan.MapStyle(style);
        Assert.Equal(service.Desktop, helper.Style);
        Assert.Equal(service.Tile, helper.Tile);
    }

    [Theory]
    [InlineData(@"C:\Users\fahad\Pictures\beach.jpg")]
    [InlineData(@"C:\ProgramData\AlphaAITracker\wallpaper\x.jpg")]
    [InlineData("")]
    [InlineData(null)]
    public void ParseTranscodedSource_SameAsTheService(string? source)
    {
        var cache = WallpaperPlanTests.TranscodedCache(source);
        Assert.Equal(WallpaperPlan.ParseTranscodedSource(cache), WallpaperApplyCli.ParseTranscodedSource(cache));
        Assert.Equal(source is { Length: > 0 } ? source : null, WallpaperApplyCli.ParseTranscodedSource(cache));
        Assert.Null(WallpaperApplyCli.ParseTranscodedSource(null));
        Assert.Null(WallpaperApplyCli.ParseTranscodedSource(new byte[12]));
    }

    [Theory]
    [InlineData("image/jpeg")]
    [InlineData("image/png")]
    [InlineData("IMAGE/PNG")]
    [InlineData("image/gif")]
    [InlineData(null)]
    public void ExtensionFor_SameAsTheService(string? contentType) =>
        Assert.Equal(WallpaperPlan.ExtensionFor(contentType), WallpaperApplyCli.ExtensionFor(contentType));
}
