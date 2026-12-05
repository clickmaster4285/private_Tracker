namespace client.Services.FaceVerify;

/// <summary>What a lock screen does with one key event.</summary>
internal enum LockKeyVerdict
{
    /// <summary>Let the key through to Windows.</summary>
    Pass,
    /// <summary>Swallow the key: Windows never sees it.</summary>
    Block,
    /// <summary>Win+L: swallow the L and lock Windows (a lock screen must never stop Win+L).</summary>
    LockWorkstation,
}

/// <summary>
/// Which keys a lock screen (face lock, ScreenGuard warning, policy screen) swallows. Pure and fast:
/// it runs inside the low-level keyboard hook for every key press on the PC while a lock is up.
/// Only Win+L (locks Windows) and Ctrl+Alt+Del (never reaches a program — Windows design) work.
/// </summary>
internal static class LockKeyPolicy
{
    internal const int VkTab = 0x09;
    internal const int VkEscape = 0x1B;
    internal const int VkSpace = 0x20;
    internal const int VkSnapshot = 0x2C;     // Print Screen: opens the Windows 11 snipping overlay
    internal const int VkL = 0x4C;
    internal const int VkLWin = 0x5B;
    internal const int VkRWin = 0x5C;
    internal const int VkApps = 0x5D;         // context-menu key
    internal const int VkF4 = 0x73;
    internal const int VkBrowserBack = 0xA6;  // browser keys 0xA6..0xAC open the default browser
    internal const int VkBrowserHome = 0xAC;
    internal const int VkLaunchMail = 0xB4;   // mail, media player, "This PC", calculator (0xB4..0xB7)
    internal const int VkLaunchApp2 = 0xB7;

    /// <summary>
    /// The Windows key counts as held this long after its last key-down. Key repeat refreshes it
    /// while the key really is held; the limit only matters when its key-up never reached this hook
    /// (another hook swallowed it, it happened on the Windows sign-in screen), so a stale "held"
    /// can never turn a later plain L into a Windows lock.
    /// </summary>
    internal const long WinHeldMaxMs = 2500;

    internal static bool IsWinKey(int vk) => vk is VkLWin or VkRWin;

    /// <summary>
    /// Keys swallowed on key-down AND key-up (Windows acts on some of them when they are released):
    /// Windows keys, menu key, Print Screen (snipping overlay), browser / mail / media-player /
    /// "This PC" / calculator keys. None is a modifier, so nothing can stay stuck down.
    /// </summary>
    internal static bool IsAlwaysSwallowed(int vk) =>
        vk is VkLWin or VkRWin or VkApps or VkSnapshot
            or >= VkBrowserBack and <= VkBrowserHome
            or >= VkLaunchMail and <= VkLaunchApp2;

    /// <param name="lastWinDownTick">Tick (ms) of the last Windows-key down, 0 = released.</param>
    /// <param name="nowTick">Current tick (ms, same clock).</param>
    internal static bool IsWinHeld(long lastWinDownTick, long nowTick) =>
        lastWinDownTick > 0 && nowTick >= lastWinDownTick && nowTick - lastWinDownTick <= WinHeldMaxMs;

    /// <summary>
    /// The Windows key is held for the lock: the lock saw it go down recently, or Windows itself
    /// has it down (it went down before the lock started — Windows saw that key-down).
    /// </summary>
    internal static bool IsWinHeld(long lastWinDownTick, long nowTick, bool windowsHasWinDown) =>
        windowsHasWinDown || IsWinHeld(lastWinDownTick, nowTick);

    /// <summary>
    /// A Windows key that went down BEFORE the lock started is released now. Its key-up is swallowed
    /// like every Windows-key event, so the lock must release the key in Windows itself (a dummy key
    /// first, so the Start menu does not open) — otherwise Windows keeps it held and every later key
    /// becomes Win+key (Win+Tab, Win+Ctrl+arrow …).
    /// </summary>
    internal static bool MustReleaseWinInWindows(int vk, bool keyDown, bool windowsHasItDown) =>
        IsWinKey(vk) && !keyDown && windowsHasItDown;

    /// <param name="vk">Virtual-key code of the event.</param>
    /// <param name="keyDown">Key-down (incl. key repeat) or key-up.</param>
    /// <param name="altDown">Alt is down as Windows sees it.</param>
    /// <param name="ctrlDown">Ctrl is down as Windows sees it.</param>
    /// <param name="winHeld">The (swallowed) Windows key is held — see <see cref="IsWinHeld"/>.</param>
    internal static LockKeyVerdict Decide(int vk, bool keyDown, bool altDown, bool ctrlDown, bool winHeld)
    {
        // Windows key, menu key and the keys that open something: down AND up swallowed, so Windows
        // never sees them at all (no Start menu, no Win+Tab / Win+D / Win+Ctrl+arrow, no Win+X menu,
        // no snipping overlay, no browser / calculator).
        if (IsAlwaysSwallowed(vk)) return LockKeyVerdict.Block;

        // Every other key-up passes: a swallowed key-down followed by a passed key-up is harmless,
        // but a swallowed key-up would leave that key stuck down in Windows (e.g. Ctrl after Win+Ctrl).
        if (!keyDown) return LockKeyVerdict.Pass;

        // Windows key held: every key is swallowed; only Win+L does something — it locks Windows.
        if (winHeld) return vk == VkL ? LockKeyVerdict.LockWorkstation : LockKeyVerdict.Block;

        // Alt+Tab, Alt+Shift+Tab, Alt+Esc, Alt+F4, Alt+Space (window menu).
        if (altDown && vk is VkTab or VkEscape or VkF4 or VkSpace) return LockKeyVerdict.Block;

        // Ctrl+Esc (Start menu), Ctrl+Shift+Esc (Task Manager).
        if (ctrlDown && vk == VkEscape) return LockKeyVerdict.Block;

        return LockKeyVerdict.Pass;
    }
}

/// <summary>The next step for a lock window that may not be on the virtual desktop the user sees.</summary>
internal enum LockDesktopAction
{
    /// <summary>On the current desktop: nothing to do.</summary>
    None,
    /// <summary>IVirtualDesktopManager.MoveWindowToDesktop to the current desktop (documented API).</summary>
    Move,
    /// <summary>Hide and show the window again: Windows puts a newly shown window on the current desktop.</summary>
    Reshow,
}

/// <summary>
/// Keeps a lock window on the virtual desktop the user is looking at. Win+Ctrl+arrows are swallowed
/// by the keyboard hook, but touchpad / touch swipes (4 fingers left/right, Task View) cannot be
/// blocked by any program, so the lock follows the user instead. Pure; unit-tested.
/// </summary>
internal static class LockDesktopPolicy
{
    /// <param name="offCurrentDesktop">A lock window is not visible on the current desktop (shell-cloaked).</param>
    /// <param name="haveTargetDesktop">The current desktop's id is known.</param>
    /// <param name="lastAction">What the previous check did (still off-desktop = it did not take).</param>
    internal static LockDesktopAction Next(bool offCurrentDesktop, bool haveTargetDesktop, LockDesktopAction lastAction)
    {
        if (!offCurrentDesktop) return LockDesktopAction.None;
        // A move that did not take (wrong id, pinned window picked as the reference) → reshow.
        if (lastAction == LockDesktopAction.Move || !haveTargetDesktop) return LockDesktopAction.Reshow;
        return LockDesktopAction.Move;
    }

    /// <summary>
    /// The current desktop's id: the foreground window's desktop, else the desktop of the highest
    /// visible window, else the last resort (a brand-new window's desktop, or Explorer's registry
    /// value — an empty desktop has no window to ask). Empty ids are ignored.
    /// </summary>
    internal static Guid? PickTarget(Guid? foreground, Guid? zOrder, Guid? lastResort)
    {
        if (foreground is { } f && f != Guid.Empty) return f;
        if (zOrder is { } z && z != Guid.Empty) return z;
        if (lastResort is { } r && r != Guid.Empty) return r;
        return null;
    }

    /// <summary>Explorer's <c>CurrentVirtualDesktop</c> registry value (REG_BINARY, 16 bytes) → id.</summary>
    internal static Guid? ParseDesktopId(object? registryValue)
    {
        if (registryValue is not byte[] { Length: 16 } bytes) return null;
        var id = new Guid(bytes);
        return id == Guid.Empty ? null : id;
    }
}

/// <summary>When a lock screen pulls itself back to the front. Pure; unit-tested.</summary>
internal static class LockFrontPolicy
{
    /// <param name="foregroundExists">
    /// Windows reports a foreground window (none while the sign-in / Ctrl+Alt+Del screen is up:
    /// never fight those).
    /// </param>
    /// <param name="foregroundIsOurs">It belongs to this lock process (the lock itself, its covers, own dialogs).</param>
    /// <param name="foregroundPrivileged">
    /// It belongs to a process of another account (SYSTEM / elevated): the Alpha service's own
    /// "Update Tracker" screen. A standard employee cannot create such windows.
    /// </param>
    /// <param name="yielding">A more important lock is in front (ScreenGuard warning over the face lock).</param>
    internal static bool ShouldReclaim(bool foregroundExists, bool foregroundIsOurs, bool foregroundPrivileged, bool yielding) =>
        foregroundExists && !foregroundIsOurs && !foregroundPrivileged && !yielding;
}
