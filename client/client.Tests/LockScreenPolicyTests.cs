using client.Services.FaceVerify;
using Xunit;

namespace client.Tests;

/// <summary>
/// Lock screens (face lock, ScreenGuard warning, policy screen): only Win+L and Ctrl+Alt+Del may
/// work while one is up. Pure decisions only — no hook, no window, no taskbar change in tests.
/// </summary>
public class LockScreenPolicyTests
{
    private const int KeyA = 0x41, KeyD = 0x44, KeyE = 0x45, KeyR = 0x52, KeyX = 0x58;
    private const int Enter = 0x0D, Shift = 0x10, Ctrl = 0x11, Alt = 0x12, LCtrl = 0xA2;
    private const int Left = 0x25, Right = 0x27, F1 = 0x70, VolumeUp = 0xAF;
    private const int L = LockKeyPolicy.VkL, Tab = LockKeyPolicy.VkTab, Esc = LockKeyPolicy.VkEscape;
    private const int F4 = LockKeyPolicy.VkF4, Space = LockKeyPolicy.VkSpace;

    private static LockKeyVerdict Down(int vk, bool alt = false, bool ctrl = false, bool win = false) =>
        LockKeyPolicy.Decide(vk, keyDown: true, alt, ctrl, win);

    private static LockKeyVerdict Up(int vk, bool alt = false, bool ctrl = false, bool win = false) =>
        LockKeyPolicy.Decide(vk, keyDown: false, alt, ctrl, win);

    // ── keys ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(LockKeyPolicy.VkLWin)]
    [InlineData(LockKeyPolicy.VkRWin)]
    [InlineData(LockKeyPolicy.VkApps)]
    public void WindowsAndMenuKeys_AreSwallowed_DownAndUp(int vk)
    {
        Assert.Equal(LockKeyVerdict.Block, Down(vk));
        Assert.Equal(LockKeyVerdict.Block, Up(vk));
        Assert.Equal(LockKeyVerdict.Block, Down(vk, alt: true, ctrl: true, win: true));
    }

    [Fact]
    public void WinL_LocksWindows()
    {
        Assert.Equal(LockKeyVerdict.LockWorkstation, Down(L, win: true));
        Assert.Equal(LockKeyVerdict.LockWorkstation, Down(L, ctrl: true, win: true));
    }

    [Fact]
    public void PlainL_IsJustALetter()
    {
        Assert.Equal(LockKeyVerdict.Pass, Down(L));
        Assert.Equal(LockKeyVerdict.Pass, Up(L, win: true)); // its key-up never matters
    }

    [Theory]
    [InlineData(Tab)]    // Win+Tab: Task View / virtual desktops
    [InlineData(KeyD)]   // Win+D: show desktop
    [InlineData(KeyE)]   // Win+E: File Explorer
    [InlineData(KeyR)]   // Win+R: Run
    [InlineData(KeyX)]   // Win+X: power menu
    [InlineData(Ctrl)]   // Win+Ctrl(+arrows): switch virtual desktop
    [InlineData(LCtrl)]
    [InlineData(Left)]
    [InlineData(Right)]
    [InlineData(Shift)]
    [InlineData(Enter)]
    public void AnyKeyWithWindowsKeyHeld_IsSwallowed(int vk)
    {
        Assert.Equal(LockKeyVerdict.Block, Down(vk, win: true));
        Assert.Equal(LockKeyVerdict.Block, Down(vk, ctrl: true, win: true));
    }

    [Theory]
    [InlineData(Tab)]    // Alt+Tab, Alt+Shift+Tab, Ctrl+Alt+Tab
    [InlineData(Esc)]    // Alt+Esc
    [InlineData(F4)]     // Alt+F4
    [InlineData(Space)]  // Alt+Space: window menu
    public void AltSwitchingKeys_AreSwallowed(int vk)
    {
        Assert.Equal(LockKeyVerdict.Block, Down(vk, alt: true));
        Assert.Equal(LockKeyVerdict.Block, Down(vk, alt: true, ctrl: true));
    }

    [Fact]
    public void CtrlEsc_AndCtrlShiftEsc_AreSwallowed()
    {
        Assert.Equal(LockKeyVerdict.Block, Down(Esc, ctrl: true)); // Start / Task Manager (Shift is irrelevant)
    }

    [Theory]
    [InlineData(LockKeyPolicy.VkSnapshot)] // Print Screen: snipping overlay (Windows acts on its release)
    [InlineData(0xA6)] // browser back
    [InlineData(0xAC)] // browser home
    [InlineData(0xB4)] // mail
    [InlineData(0xB6)] // "This PC"
    [InlineData(0xB7)] // calculator
    public void KeysThatOpenSomething_AreSwallowed_DownAndUp(int vk)
    {
        Assert.Equal(LockKeyVerdict.Block, Down(vk));
        Assert.Equal(LockKeyVerdict.Block, Up(vk));
        Assert.Equal(LockKeyVerdict.Block, Down(vk, alt: true)); // Alt+Print Screen too
    }

    [Theory]
    [InlineData(KeyA)]
    [InlineData(Enter)]
    [InlineData(Space)]
    [InlineData(Tab)]
    [InlineData(Esc)]
    [InlineData(F4)]
    [InlineData(F1)]
    [InlineData(Alt)]
    [InlineData(Ctrl)]
    [InlineData(Shift)]
    [InlineData(VolumeUp)]
    [InlineData(0xA5)] // right Alt, next to the browser keys
    [InlineData(0xAD)] // volume mute, right after them
    [InlineData(0xB3)] // media play / pause, right before mail
    [InlineData(0xB8)] // right after calculator
    public void OrdinaryKeys_Pass(int vk)
    {
        Assert.Equal(LockKeyVerdict.Pass, Down(vk));
    }

    [Theory]
    [InlineData(Tab)]
    [InlineData(Esc)]
    [InlineData(F4)]
    [InlineData(L)]
    [InlineData(Ctrl)]
    [InlineData(Shift)]
    [InlineData(Alt)]
    [InlineData(0xA0)] // left / right Shift, Ctrl, Alt
    [InlineData(0xA1)]
    [InlineData(0xA2)]
    [InlineData(0xA3)]
    [InlineData(0xA4)]
    [InlineData(0xA5)]
    public void KeyUps_AlwaysPass_SoNoKeyStaysStuckInWindows(int vk)
    {
        Assert.Equal(LockKeyVerdict.Pass, Up(vk, alt: true, ctrl: true, win: true));
    }

    [Fact]
    public void WindowsKey_CountsAsHeld_OnlyForAShortTime()
    {
        Assert.False(LockKeyPolicy.IsWinHeld(0, 10_000));                       // released
        Assert.True(LockKeyPolicy.IsWinHeld(10_000, 10_000));
        Assert.True(LockKeyPolicy.IsWinHeld(10_000, 10_000 + LockKeyPolicy.WinHeldMaxMs));
        Assert.False(LockKeyPolicy.IsWinHeld(10_000, 10_001 + LockKeyPolicy.WinHeldMaxMs)); // key-up never seen
        Assert.False(LockKeyPolicy.IsWinHeld(10_000, 9_000));                   // clock went back: not held
    }

    [Fact]
    public void WindowsKey_HeldInWindows_CountsAsHeld_EvenWhenTheLockNeverSawIt()
    {
        // Pressed before the lock started: Windows saw the key-down, the hook did not.
        Assert.True(LockKeyPolicy.IsWinHeld(0, 10_000, windowsHasWinDown: true));
        Assert.True(LockKeyPolicy.IsWinHeld(10_000, 10_100, windowsHasWinDown: false));
        Assert.False(LockKeyPolicy.IsWinHeld(0, 10_000, windowsHasWinDown: false));
    }

    [Fact]
    public void WindowsKeyPressedBeforeTheLock_IsReleasedInWindows_WhenLetGo()
    {
        Assert.True(LockKeyPolicy.MustReleaseWinInWindows(LockKeyPolicy.VkLWin, keyDown: false, windowsHasItDown: true));
        Assert.True(LockKeyPolicy.MustReleaseWinInWindows(LockKeyPolicy.VkRWin, keyDown: false, windowsHasItDown: true));
        // Pressed while locked: Windows never saw it go down, nothing to release.
        Assert.False(LockKeyPolicy.MustReleaseWinInWindows(LockKeyPolicy.VkLWin, keyDown: false, windowsHasItDown: false));
        Assert.False(LockKeyPolicy.MustReleaseWinInWindows(LockKeyPolicy.VkLWin, keyDown: true, windowsHasItDown: true));
        Assert.False(LockKeyPolicy.MustReleaseWinInWindows(Ctrl, keyDown: false, windowsHasItDown: true));
        // Its key-up itself is still swallowed (the lock releases it in Windows on its own terms).
        Assert.Equal(LockKeyVerdict.Block, Up(LockKeyPolicy.VkLWin));
    }

    // ── virtual desktops ────────────────────────────────────────────────────

    [Fact]
    public void Desktop_OnCurrentDesktop_DoesNothing()
    {
        Assert.Equal(LockDesktopAction.None, LockDesktopPolicy.Next(false, true, LockDesktopAction.Move));
        Assert.Equal(LockDesktopAction.None, LockDesktopPolicy.Next(false, false, LockDesktopAction.Reshow));
    }

    [Fact]
    public void Desktop_LeftBehind_MovesFirst_ThenReshowsWhenTheMoveDidNotTake()
    {
        Assert.Equal(LockDesktopAction.Move, LockDesktopPolicy.Next(true, true, LockDesktopAction.None));
        Assert.Equal(LockDesktopAction.Reshow, LockDesktopPolicy.Next(true, true, LockDesktopAction.Move));
        Assert.Equal(LockDesktopAction.Move, LockDesktopPolicy.Next(true, true, LockDesktopAction.Reshow));
    }

    [Fact]
    public void Desktop_UnknownCurrentDesktop_Reshows()
    {
        Assert.Equal(LockDesktopAction.Reshow, LockDesktopPolicy.Next(true, false, LockDesktopAction.None));
    }

    [Fact]
    public void Desktop_TargetPreference_ForegroundThenZOrderThenLastResort()
    {
        var fg = Guid.NewGuid();
        var z = Guid.NewGuid();
        var last = Guid.NewGuid();
        Assert.Equal(fg, LockDesktopPolicy.PickTarget(fg, z, last));
        Assert.Equal(z, LockDesktopPolicy.PickTarget(null, z, last));
        Assert.Equal(z, LockDesktopPolicy.PickTarget(Guid.Empty, z, last));
        Assert.Equal(last, LockDesktopPolicy.PickTarget(null, null, last));
        Assert.Null(LockDesktopPolicy.PickTarget(null, Guid.Empty, null));
        Assert.Null(LockDesktopPolicy.PickTarget(null, null, Guid.Empty));
    }

    [Fact]
    public void Desktop_RegistryValue_Parsing()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id, LockDesktopPolicy.ParseDesktopId(id.ToByteArray()));
        Assert.Null(LockDesktopPolicy.ParseDesktopId(new byte[16]));      // all zero
        Assert.Null(LockDesktopPolicy.ParseDesktopId(new byte[15]));      // wrong size
        Assert.Null(LockDesktopPolicy.ParseDesktopId(id.ToString()));     // wrong type
        Assert.Null(LockDesktopPolicy.ParseDesktopId(null));
    }

    // ── front / foreground ──────────────────────────────────────────────────

    [Fact]
    public void Front_ReclaimsOnlyFromOrdinaryWindowsOfThisAccount()
    {
        Assert.True(LockFrontPolicy.ShouldReclaim(true, false, false, false));   // Start / Search / Task View / an app
        Assert.False(LockFrontPolicy.ShouldReclaim(false, false, false, false)); // sign-in / Ctrl+Alt+Del screen
        Assert.False(LockFrontPolicy.ShouldReclaim(true, true, false, false));   // already the lock (or its covers)
        Assert.False(LockFrontPolicy.ShouldReclaim(true, false, true, false));   // the service's Update screen (SYSTEM)
        Assert.False(LockFrontPolicy.ShouldReclaim(true, false, false, true));   // a more important lock is in front
    }

    // ── taskbar holders ─────────────────────────────────────────────────────

    [Fact]
    public void TaskbarMarker_NameCarriesTheHolderPid()
    {
        Assert.Equal("taskbar_hidden.4242", TaskbarControl.MarkerFileName(4242));
        Assert.True(TaskbarControl.TryParseHolderPid("taskbar_hidden.4242", out var pid));
        Assert.Equal(4242, pid);
    }

    [Fact]
    public void TaskbarMarker_LegacyMarkerHasNoLiveOwner()
    {
        Assert.True(TaskbarControl.TryParseHolderPid("taskbar_hidden", out var pid));
        Assert.Equal(0, pid);
        Assert.False(TaskbarControl.IsHolderAlive(pid, 0, DateTime.UtcNow.Ticks));
    }

    [Theory]
    [InlineData("taskbar_hidden.abc")]
    [InlineData("taskbar_hidden.")]
    [InlineData("taskbar_hidden.-5")]
    [InlineData("taskbar_hidden.0")]
    [InlineData("other.txt")]
    public void TaskbarMarker_OtherFilesAreIgnored(string name)
    {
        Assert.False(TaskbarControl.TryParseHolderPid(name, out _));
    }

    [Fact]
    public void TaskbarHolder_AliveOnlyWhileTheSameProcessRuns()
    {
        var start = new DateTime(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc).Ticks;
        Assert.True(TaskbarControl.IsHolderAlive(100, start, start));
        Assert.True(TaskbarControl.IsHolderAlive(100, start, start + TimeSpan.TicksPerMillisecond * 500));
        Assert.False(TaskbarControl.IsHolderAlive(100, start, null));                              // process gone
        Assert.False(TaskbarControl.IsHolderAlive(100, start, start + TimeSpan.TicksPerMinute));   // pid reused
        Assert.True(TaskbarControl.IsHolderAlive(100, 0, start));                                  // start not recorded
        Assert.False(TaskbarControl.IsHolderAlive(0, start, start));
    }
}
