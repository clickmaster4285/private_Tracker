using AlphaAITracker.Service;
using Xunit;

namespace client.Tests;

/// <summary>
/// AppLocker blocks that are alerts (a person opened something) vs. background noise. The cases
/// are the real top offenders from the lab alert table (2026-12-05).
/// </summary>
public class AppBlockLauncherTests
{
    private const string User = "S-1-5-21-1-2-3-1001";

    private static LauncherInfo L(string path, int session = 1, double age = 3600, bool product = false) =>
        new(true, Path.GetFileNameWithoutExtension(path), path, session, age, product);

    [Fact]
    public void TrackerPowerShellProbe_IsProduct()
    {
        var o = AppBlockLauncher.Decide(L(@"C:\Program Files\Alpha AI Tracker\client.exe"), false,
            @"C:\WINDOWS\System32\WindowsPowerShell\v1.0\powershell.exe", User);
        Assert.Equal(BlockOrigin.Product, o);
    }

    [Fact]
    public void ChildOfProduct_IsProduct()
    {
        var o = AppBlockLauncher.Decide(L(@"C:\Windows\System32\conhost.exe", product: true), false,
            @"C:\WINDOWS\System32\WindowsPowerShell\v1.0\powershell.exe", User);
        Assert.Equal(BlockOrigin.Product, o);
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\SearchIndexer.exe", 0, @"C:\WINDOWS\System32\SearchProtocolHost.exe")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18\MsMpEng.exe", 0, @"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18\DefenderSessionHelper.exe")]
    [InlineData(@"C:\Windows\System32\DriverStore\FileRepository\cui\igfxCUIService.exe", 0, @"C:\WINDOWS\System32\DriverStore\FileRepository\cui\igfxEM.exe")]
    [InlineData(@"C:\Windows\System32\svchost.exe", 1, @"C:\WINDOWS\System32\mobsync.exe")]
    [InlineData(@"C:\Windows\System32\taskhostw.exe", 1, @"C:\WINDOWS\system32\rundll32.exe")]
    [InlineData(@"C:\Windows\System32\SecurityHealthSystray.exe", 1, @"C:\Windows\System32\SecurityHealth\10.0\SecurityHealthHost.exe")]
    [InlineData(@"C:\Program Files\Some Vendor\svc.exe", 0, @"C:\Program Files\Some Vendor\helper.exe")]
    public void WindowsOrServiceLauncher_IsBackground(string launcher, int session, string target)
    {
        Assert.Equal(BlockOrigin.Background, AppBlockLauncher.Decide(L(launcher, session), false, target, User));
    }

    [Theory]
    [InlineData(@"C:\Windows\explorer.exe", @"C:\WINDOWS\System32\WindowsPowerShell\v1.0\powershell.exe")]
    [InlineData(@"C:\Windows\explorer.exe", @"C:\WINDOWS\system32\taskmgr.exe")]
    [InlineData(@"C:\Windows\SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\SearchHost.exe", @"C:\WINDOWS\SYSTEM32\cmd.exe")]
    [InlineData(@"C:\Windows\SystemApps\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\StartMenuExperienceHost.exe", @"C:\Users\a\Downloads\game.exe")]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\chrome.exe", @"C:\Users\a\Downloads\setup.exe")]
    public void ShellOrUserApp_IsUser(string launcher, string target)
    {
        Assert.Equal(BlockOrigin.User, AppBlockLauncher.Decide(L(launcher), false, target, User));
    }

    [Fact]
    public void ExplorerRightAfterSignIn_IsLogonStartup()
    {
        var o = AppBlockLauncher.Decide(L(@"C:\Windows\explorer.exe", age: 20), false,
            @"C:\Windows\System32\OneDriveSetup.exe", User);
        Assert.Equal(BlockOrigin.LogonStartup, o);
    }

    [Fact]
    public void StoreApp_ActivatedByBroker_IsUser()
    {
        var o = AppBlockLauncher.Decide(L(@"C:\Windows\System32\svchost.exe", 0), true, "MICROSOFT.WINDOWSSTORE", User);
        Assert.Equal(BlockOrigin.User, o);
    }

    [Fact]
    public void StoreApp_ByProduct_IsProduct()
    {
        var o = AppBlockLauncher.Decide(L(@"C:\Program Files\Alpha AI Tracker\client.exe"), true, "MICROSOFT.WINDOWSSTORE", User);
        Assert.Equal(BlockOrigin.Product, o);
    }

    [Theory]
    [InlineData(@"C:\WINDOWS\System32\wlrmdr.exe", false)]
    [InlineData(@"C:\ProgramData\Microsoft\Windows Defender\Platform\4.18\DefenderAiPlatformHost.exe", false)]
    [InlineData(@"C:\Users\a\Downloads\tool.exe", true)]
    public void LauncherGone_JudgedByTargetFolder(string target, bool alerts)
    {
        Assert.Equal(alerts, AppBlockLauncher.Decide(default, false, target, User) == BlockOrigin.User);
    }

    [Fact]
    public void ServiceAccount_IsBackground()
    {
        var o = AppBlockLauncher.Decide(L(@"C:\Windows\explorer.exe"), false, @"C:\x\a.exe", "S-1-5-18");
        Assert.Equal(BlockOrigin.Background, o);
    }

    [Fact]
    public void PackageName_FromFqbn()
    {
        Assert.Equal("MICROSOFT.WINDOWSSTORE",
            AppBlockLauncher.PackageNameFromFqbn(@"CN=MICROSOFT CORPORATION, O=MICROSOFT CORPORATION, L=REDMOND, S=WASHINGTON, C=US\MICROSOFT.WINDOWSSTORE\APPX\22411.1401.5.0"));
        Assert.Equal("", AppBlockLauncher.PackageNameFromFqbn("-"));
    }

    [Fact]
    public void Target_FromDescription()
    {
        Assert.Equal(@"%SYSTEM32%\NOTEPAD.EXE",
            AppBlockLauncher.TargetFromDescription(@"%SYSTEM32%\NOTEPAD.EXE was prevented from running."));
        Assert.Equal("", AppBlockLauncher.TargetFromDescription("something else"));
    }
}
