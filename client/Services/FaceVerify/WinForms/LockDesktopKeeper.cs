#if FACE_WINFORMS_LOCKER
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace client.Services.FaceVerify.WinForms;

/// <summary>
/// Keeps the lock windows on the virtual desktop the user is looking at.
///
/// Win+Ctrl+arrows / Win+Tab are swallowed by the keyboard hook, but a touchpad / touch-screen
/// swipe (4 fingers left/right, 3 fingers up → Task View → another desktop) cannot be blocked by
/// any program, and a lock left behind on the old desktop is simply gone. So the lock follows:
/// a lock window that is no longer shown on the current desktop is moved there with the documented
/// <c>IVirtualDesktopManager.MoveWindowToDesktop</c>, or hidden and shown again (a newly shown
/// window lands on the current desktop) — see <see cref="LockDesktopPolicy"/>.
///
/// Runs on its own thread: the COM calls go to Explorer and may wait on it, so they must never run
/// on the keyboard-hook thread, the guard thread or the painting UI thread. Checks every 200 ms and
/// at once when Windows cloaks one of our windows or the foreground changes (WinEvents). Without
/// the COM object (older Windows) it still detects the cloak and re-shows. Never changes any
/// user setting (touchpad gestures etc. stay as they are).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class LockDesktopKeeper : IDisposable
{
    private const int CheckEveryMs = 200;
    private const int ComCheckEveryMs = 2000;

    private static readonly Guid ClsidVirtualDesktopManager = new("aa509086-5ca9-4c25-8f95-589d3c07b48a");

    private readonly Func<IntPtr[]> _windows;
    private readonly Action _moved;
    private readonly ManualResetEvent _stop = new(false);
    private readonly int _ownPid = Environment.ProcessId;
    private WinEventProc? _eventProc; // the delegate must stay alive while hooked
    private Thread? _thread;
    private volatile bool _running;
    private LockDesktopAction _last = LockDesktopAction.None;
    private int _failures;
    private long _nextActionAt;
    private long _nextComCheck;

    /// <param name="windows">Current lock windows (main first); read from this thread.</param>
    /// <param name="moved">Called after a move / re-show: the guard puts the lock in front at once.</param>
    public LockDesktopKeeper(Func<IntPtr[]> windows, Action moved)
    {
        _windows = windows;
        _moved = moved;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "lock-desktop" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Dispose()
    {
        _running = false;
        try { _stop.Set(); } catch { /* ignore */ }
        var thread = _thread;
        _thread = null;
        // A COM call stuck on a hung Explorer must not hold the unlock: give up waiting after 0.5 s
        // (the thread stops by itself afterwards and does nothing more: _running is false).
        if (thread != null && thread != Thread.CurrentThread) thread.Join(500);
    }

    private void Run()
    {
        var cloakHook = IntPtr.Zero;
        var foregroundHook = IntPtr.Zero;
        try
        {
            // Wake-ups only (the check runs right after the wait below): one of OUR windows got
            // cloaked (= left on another desktop), or another window took the foreground.
            _eventProc = static (_, _, _, _, _, _, _) => { };
            cloakHook = SetWinEventHook(EventObjectCloaked, EventObjectUncloaked, IntPtr.Zero, _eventProc,
                (uint)_ownPid, 0, WineventOutOfContext);
            foregroundHook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero, _eventProc,
                0, 0, WineventOutOfContext | WineventSkipOwnProcess);

            _stopHandles = new[] { _stop.SafeWaitHandle.DangerousGetHandle() };
            while (_running)
            {
                PumpFor(CheckEveryMs);
                if (!_running) break;
                try { Check(CurrentManager()); }
                catch { /* next check */ }
            }
        }
        catch
        {
            // The lock still covers the current desktop; only the follow-the-user part is gone.
        }
        finally
        {
            if (cloakHook != IntPtr.Zero) UnhookWinEvent(cloakHook);
            if (foregroundHook != IntPtr.Zero) UnhookWinEvent(foregroundHook);
            ReleaseManager();
        }
    }

    private IntPtr[] _stopHandles = Array.Empty<IntPtr>();

    /// <summary>Waits up to <paramref name="ms"/> (less when stopping) and runs this thread's messages (WinEvents).</summary>
    private void PumpFor(int ms)
    {
        if (_stopHandles.Length == 0) Thread.Sleep(ms);
        else MsgWaitForMultipleObjectsEx((uint)_stopHandles.Length, _stopHandles, (uint)ms, QsAllInput, MwmoInputAvailable);
        while (PeekMessage(out var msg, IntPtr.Zero, 0, 0, PmRemove))
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    // ── IVirtualDesktopManager (this thread only) ───────────────────────────

    private IVirtualDesktopManager? _vdm;
    private IntPtr _shellWindow = new(-1);

    /// <summary>
    /// The COM object talks to Explorer: after an Explorer restart (new taskbar window) a fresh one
    /// is created. Null when the API is not available — cloak check + re-show still work then.
    /// </summary>
    private IVirtualDesktopManager? CurrentManager()
    {
        var shell = FindWindow("Shell_TrayWnd", null);
        if (shell == _shellWindow) return _vdm;
        _shellWindow = shell;
        ReleaseManager();
        try
        {
            var type = Type.GetTypeFromCLSID(ClsidVirtualDesktopManager, throwOnError: false);
            _vdm = type == null ? null : Activator.CreateInstance(type) as IVirtualDesktopManager;
        }
        catch
        {
            _vdm = null;
        }
        return _vdm;
    }

    private void ReleaseManager()
    {
        var vdm = _vdm;
        _vdm = null;
        if (vdm == null) return;
        try { Marshal.ReleaseComObject(vdm); } catch { /* ignore */ }
    }

    private void Check(IVirtualDesktopManager? vdm)
    {
        var windows = _windows();
        if (windows.Length == 0 || windows[0] == IntPtr.Zero || !IsWindow(windows[0])) return;
        var now = Environment.TickCount64;

        // A window on another virtual desktop is cloaked by the shell. The COM check is a second
        // opinion now and then (it asks Explorer, so not every 200 ms).
        var off = false;
        foreach (var h in windows)
        {
            if (h != IntPtr.Zero && IsWindowVisible(h) && IsCloaked(h))
            {
                off = true;
                break;
            }
        }
        if (!off && vdm != null && now >= _nextComCheck)
        {
            _nextComCheck = now + ComCheckEveryMs;
            off = IsWindowVisible(windows[0])
                  && vdm.IsWindowOnCurrentVirtualDesktop(windows[0], out var onCurrent) == 0
                  && onCurrent == 0;
        }
        if (!off)
        {
            _last = LockDesktopAction.None;
            _failures = 0;
            _nextActionAt = 0;
            return;
        }
        if (now < _nextActionAt || !_running) return;

        // After a move that did not take the next step is a re-show anyway: no need to look up the target.
        Guid? target = null;
        if (vdm != null && _last != LockDesktopAction.Move) target = FindCurrentDesktop(vdm);
        var action = LockDesktopPolicy.Next(offCurrentDesktop: true, target != null, _last);
        if (!_running) return;
        if (action == LockDesktopAction.Move && vdm != null && target is { } id)
        {
            foreach (var h in windows)
            {
                if (h == IntPtr.Zero || !IsWindow(h)) continue;
                var desktop = id;
                vdm.MoveWindowToDesktop(h, ref desktop);
            }
        }
        else if (action == LockDesktopAction.Reshow)
        {
            // Both requests are posted to the window's own thread and run back to back there.
            foreach (var h in windows)
            {
                if (h == IntPtr.Zero || !IsWindow(h) || !IsWindowVisible(h)) continue;
                ShowWindowAsync(h, SwHide);
                ShowWindowAsync(h, SwShowNa);
            }
        }
        _last = action;
        // Something keeps it off (should not happen): slow down instead of flickering.
        _failures++;
        _nextActionAt = _failures > 6 ? now + 1000 : 0;
        try { _moved(); } catch { /* ignore */ }
    }

    /// <summary>Id of the desktop the user is on (see <see cref="LockDesktopPolicy.PickTarget"/>).</summary>
    private Guid? FindCurrentDesktop(IVirtualDesktopManager vdm)
    {
        Guid? fromForeground = null, fromZOrder = null, lastResort = null;
        var fg = GetForegroundWindow();
        if (fg != IntPtr.Zero && PidOf(fg) != _ownPid && !IsCloaked(fg)) fromForeground = DesktopOf(vdm, fg);
        if (fromForeground == null) fromZOrder = HighestVisibleWindowDesktop(vdm);
        // An empty desktop: ask a brand-new window; Explorer's registry value (missing on newer
        // Windows 11 builds, may lag) only when that fails.
        if (fromForeground == null && fromZOrder == null) lastResort = NewWindowDesktop(vdm) ?? RegistryCurrentDesktop();
        return LockDesktopPolicy.PickTarget(fromForeground, fromZOrder, lastResort);
    }

    /// <summary>
    /// Last resort — an empty desktop has no window to ask: a NEW window always opens on the desktop
    /// the user is on. A 1×1 invisible, click-through window is shown without activation, asked for
    /// its desktop (Explorer needs a moment to register it) and destroyed.
    /// </summary>
    private Guid? NewWindowDesktop(IVirtualDesktopManager vdm)
    {
        var h = IntPtr.Zero;
        try
        {
            h = CreateWindowEx(WsExLayered | WsExTransparent, "Static", "", WsPopup, 0, 0, 1, 1,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (h == IntPtr.Zero) return null;
            SetLayeredWindowAttributes(h, 0, 0, LwaAlpha); // fully transparent
            ShowWindow(h, SwShowNa);
            for (var i = 0; i < 8 && _running; i++)
            {
                if (DesktopOf(vdm, h) is { } id) return id;
                PumpFor(40);
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (h != IntPtr.Zero) DestroyWindow(h);
        }
    }

    /// <summary>
    /// Desktop of the highest visible, not cloaked window of another process: such a window is on
    /// the current desktop. Shell windows (taskbar, wallpaper) have no desktop id and are skipped.
    /// </summary>
    private Guid? HighestVisibleWindowDesktop(IVirtualDesktopManager vdm)
    {
        var h = GetTopWindow(IntPtr.Zero);
        for (var i = 0; h != IntPtr.Zero && i < 128; i++, h = GetWindow(h, GwHwndNext))
        {
            if (!IsWindowVisible(h) || PidOf(h) == _ownPid || IsCloaked(h)) continue;
            if (DesktopOf(vdm, h) is { } id) return id;
        }
        return null;
    }

    private static Guid? DesktopOf(IVirtualDesktopManager vdm, IntPtr h)
    {
        try
        {
            return vdm.GetWindowDesktopId(h, out var id) == 0 && id != Guid.Empty ? id : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Explorer's own "current virtual desktop" value (Windows 11, then Windows 10 layout).</summary>
    private static Guid? RegistryCurrentDesktop()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops"))
            {
                if (LockDesktopPolicy.ParseDesktopId(key?.GetValue("CurrentVirtualDesktop")) is { } id) return id;
            }
            var session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            using var sessionKey = Registry.CurrentUser.OpenSubKey(
                $@"Software\Microsoft\Windows\CurrentVersion\Explorer\SessionInfo\{session}\VirtualDesktops");
            return LockDesktopPolicy.ParseDesktopId(sessionKey?.GetValue("CurrentVirtualDesktop"));
        }
        catch
        {
            return null;
        }
    }

    private static bool IsCloaked(IntPtr h) =>
        DwmGetWindowAttribute(h, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static int PidOf(IntPtr h)
    {
        GetWindowThreadProcessId(h, out var pid);
        return (int)pid;
    }

    // ── documented shell API (shobjidl_core.h) ──────────────────────────────

    [ComImport]
    [Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow, out int onCurrentDesktop);
        [PreserveSig] int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);
        [PreserveSig] int MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }

    private const int SwHide = 0;
    private const int SwShowNa = 8;
    private const uint WsPopup = 0x80000000;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExLayered = 0x00080000;
    private const uint LwaAlpha = 0x00000002;
    private const uint GwHwndNext = 2;
    private const int DwmwaCloaked = 14;
    private const uint EventSystemForeground = 0x0003;
    private const uint EventObjectCloaked = 0x8017;
    private const uint EventObjectUncloaked = 0x8018;
    private const uint WineventOutOfContext = 0x0000;
    private const uint WineventSkipOwnProcess = 0x0002;
    private const uint QsAllInput = 0x04FF | 0x0100; // QS_ALLINPUT (pre-Windows 8 bits) | QS_ALLPOSTMESSAGE
    private const uint MwmoInputAvailable = 0x0004;
    private const uint PmRemove = 0x0001;

    private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild,
        uint eventThread, uint eventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
        public uint lPrivate;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
        WinEventProc proc, uint idProcess, uint idThread, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr[] handles, uint milliseconds,
        uint wakeMask, uint flags);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Msg lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetTopWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
#endif
