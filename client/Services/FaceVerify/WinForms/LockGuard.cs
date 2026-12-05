#if FACE_WINFORMS_LOCKER
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace client.Services.FaceVerify.WinForms;

/// <summary>
/// Everything that keeps a lock screen in charge of the PC, on threads of its own so a busy or
/// painting UI thread can never starve it (before, the hook and the "stay on top" timer lived on
/// the UI thread of the lock window, and the pulsing ScreenGuard warning starved both):
///   • keys — <see cref="LockKeyboardHook"/> (own thread + message loop, re-installed every 3 s);
///   • "lock-guard" thread, every 150 ms — taskbar hidden again (also after an Explorer restart),
///     lock windows restored when minimised, put back on top of the always-on-top band when
///     another window got above them, and back in the foreground (Start, Search, Task View,
///     notification centre lose it and close);
///   • virtual desktops — <see cref="LockDesktopKeeper"/> pulls the lock onto the desktop the user
///     switched to with a touchpad swipe.
/// The guard thread only makes calls that cannot wait on another program (asynchronous window
/// requests, state queries). Thread-safe; the window list is published from the UI thread.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class LockGuard : IDisposable
{
    private const int GuardEveryMs = 150;
    /// <summary>The lock window was destroyed without a release: let go of keys / taskbar after this.</summary>
    private const long MainGoneReleaseMs = 3000;

    private readonly Func<bool>? _yieldTo;
    private readonly int _ownPid = Environment.ProcessId;
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _gate = new();
    private readonly Dictionary<int, (bool Privileged, long At)> _privileged = new(); // guard thread only
    private volatile IntPtr[] _windows = Array.Empty<IntPtr>();
    private volatile bool _running;
    private Thread? _thread;
    private LockKeyboardHook? _keys;
    private LockDesktopKeeper? _desktops;
    private long _mainGoneSince;
    private long _lastNudge;
    private string? _ownSid;

    /// <param name="yieldTo">
    /// True while a more important lock is in front (called on the guard thread: must be thread-safe
    /// and fast). Keys stay blocked and the taskbar hidden; only the "to the front" part pauses.
    /// </param>
    public LockGuard(Func<bool>? yieldTo)
    {
        _yieldTo = yieldTo;
    }

    /// <summary>A more important lock is on top right now — do not fight it.</summary>
    public bool Yielding
    {
        get
        {
            try { return _yieldTo?.Invoke() == true; }
            catch { return false; }
        }
    }

    /// <summary>Lock windows, main window first. Set from the UI thread whenever a handle changes.</summary>
    public void SetWindows(IntPtr[] windows)
    {
        _windows = windows;
        try { _wake.Set(); } catch { /* disposed */ }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_running) return;
            _running = true;
            TaskbarControl.Hide(this);
            try { _keys = LockKeyboardHook.Start(); }
            catch { _keys = null; /* the window still covers the screen */ }
            try
            {
                _desktops = new LockDesktopKeeper(() => _windows, () => { try { _wake.Set(); } catch { } });
                _desktops.Start();
            }
            catch
            {
                _desktops = null;
            }
            _thread = new Thread(GuardLoop)
            {
                IsBackground = true,
                Name = "lock-guard",
                Priority = ThreadPriority.AboveNormal,
            };
            _thread.Start();
            // Normal exit without a release (Application.Exit, Environment.Exit): taskbar back.
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }
    }

    /// <summary>Keys free, taskbar back (unless another lock still holds it). Idempotent, any thread.</summary>
    public void Stop()
    {
        Thread? thread;
        LockKeyboardHook? keys;
        LockDesktopKeeper? desktops;
        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            thread = _thread;
            keys = _keys;
            desktops = _desktops;
            _thread = null;
            _keys = null;
            _desktops = null;
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        }
        // Keys first: never block a key once the lock is going away.
        try { keys?.Dispose(); } catch { /* ignore */ }
        try { desktops?.Dispose(); } catch { /* ignore */ }
        try { _wake.Set(); } catch { /* ignore */ }
        if (thread != null && thread != Thread.CurrentThread) thread.Join(1000);
        TaskbarControl.Show(this);
    }

    public void Dispose() => Stop();

    private void OnProcessExit(object? sender, EventArgs e) => Stop();

    private void GuardLoop()
    {
        while (_running)
        {
            try { GuardPass(); }
            catch { /* next pass */ }
            try { _wake.WaitOne(GuardEveryMs); }
            catch { return; }
        }
    }

    private void GuardPass()
    {
        var windows = _windows;
        if (windows.Length == 0) return;
        var main = windows[0];
        var now = Environment.TickCount64;

        if (main == IntPtr.Zero || !IsWindow(main))
        {
            // Closed without Release() (exception path): never keep keys / taskbar locked for nothing.
            if (_mainGoneSince == 0) _mainGoneSince = now;
            else if (now - _mainGoneSince > MainGoneReleaseMs) Stop();
            return;
        }
        _mainGoneSince = 0;

        TaskbarControl.HideNow();   // Explorer restarted / showed it again
        if (Yielding) return;       // the more important lock stays in front (no flicker)

        var foreground = GetForegroundWindow();
        var foregroundPid = foreground == IntPtr.Zero ? 0 : PidOf(foreground);
        var foregroundIsOurs = foregroundPid == _ownPid;
        var foregroundPrivileged = foreground != IntPtr.Zero && !foregroundIsOurs && IsPrivileged(foregroundPid, now);
        // The Alpha service's "Update Tracker" screen runs as SYSTEM: never fight it for the front.
        if (foregroundPrivileged) return;

        foreach (var h in windows)
        {
            if (h == IntPtr.Zero || !IsWindow(h)) continue;
            if (IsIconic(h)) ShowWindowAsync(h, SwShowNoActivate); // "show desktop" gesture minimised it
            if (!IsWindowVisible(h)) continue;
            var above = WindowAbove(h, now);
            if (above == Above.Nothing || above == Above.PrivilegedCover) continue;
            SetWindowPos(h, HwndTopmost, 0, 0, 0, 0,
                SwpNoSize | SwpNoMove | SwpNoActivate | SwpNoOwnerZOrder | SwpAsyncWindowPos);
        }

        if (IsWindowVisible(main)
            && LockFrontPolicy.ShouldReclaim(foreground != IntPtr.Zero, foregroundIsOurs, foregroundPrivileged, yielding: false))
            BringToFront(main, now);
    }

    private enum Above { Nothing, Other, PrivilegedCover }

    /// <summary>
    /// What is above <paramref name="h"/> in the z-order. Only windows the user can see count:
    /// visible, not cloaked (closed Start / Search / Task View hosts and windows on other virtual
    /// desktops are cloaked), of another process.
    /// </summary>
    private Above WindowAbove(IntPtr h, long now)
    {
        var result = Above.Nothing;
        var cur = h;
        for (var i = 0; i < 256; i++)
        {
            cur = GetWindow(cur, GwHwndPrev);
            if (cur == IntPtr.Zero) break;
            if (!IsWindowVisible(cur)) continue;
            var pid = PidOf(cur);
            if (pid == _ownPid || pid == 0) continue;
            if (IsCloaked(cur)) continue;
            if (IsPrivileged(pid, now) && CoversMostOf(cur, h)) return Above.PrivilegedCover;
            result = Above.Other;
        }
        return result;
    }

    /// <summary>
    /// SetForegroundWindow from a background thread is refused while another program holds the
    /// foreground; one empty mouse input (no movement, no click — same trick as PowerToys) gives this
    /// process the right to take it. At most once a second.
    /// </summary>
    private void BringToFront(IntPtr main, long now)
    {
        if (SetForegroundWindow(main)) return;
        if (now - _lastNudge < 1000) return;
        _lastNudge = now;
        var inputs = new[] { new Input { Type = InputMouse } };
        SendInput(1, inputs, Marshal.SizeOf<Input>());
        SetForegroundWindow(main);
    }

    /// <summary>
    /// The process runs under another account than this lock (SYSTEM or an elevated admin): e.g.
    /// the Alpha service's Update screen. Unreadable = privileged. Cached per pid for 10 s.
    /// </summary>
    private bool IsPrivileged(int pid, long now)
    {
        if (pid <= 0 || pid == _ownPid) return false;
        if (_privileged.TryGetValue(pid, out var known) && now - known.At < 10_000) return known.Privileged;
        var privileged = !SameAccount(pid);
        if (_privileged.Count > 256) _privileged.Clear();
        _privileged[pid] = (privileged, now);
        return privileged;
    }

    private bool SameAccount(int pid)
    {
        try
        {
            _ownSid ??= WindowsIdentity.GetCurrent().User?.Value ?? "";
        }
        catch
        {
            _ownSid = "";
        }
        // Own account unknown: treat every window as an ordinary one (the lock stays in front).
        if (_ownSid.Length == 0) return true;

        var process = IntPtr.Zero;
        var token = IntPtr.Zero;
        try
        {
            process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (process == IntPtr.Zero) return false;
            if (!OpenProcessToken(process, TokenQuery, out token) || token == IntPtr.Zero) return false;
            using var identity = new WindowsIdentity(token);
            return string.Equals(identity.User?.Value, _ownSid, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
            if (process != IntPtr.Zero) CloseHandle(process);
        }
    }

    /// <summary><paramref name="cover"/> hides at least half of <paramref name="ours"/>.</summary>
    private static bool CoversMostOf(IntPtr cover, IntPtr ours)
    {
        if (!GetWindowRect(cover, out var c) || !GetWindowRect(ours, out var o)) return false;
        long w = Math.Min(c.Right, o.Right) - Math.Max(c.Left, o.Left);
        long hgt = Math.Min(c.Bottom, o.Bottom) - Math.Max(c.Top, o.Top);
        if (w <= 0 || hgt <= 0) return false;
        long area = (long)(o.Right - o.Left) * (o.Bottom - o.Top);
        return area > 0 && w * hgt * 2 >= area;
    }

    private static int PidOf(IntPtr h)
    {
        GetWindowThreadProcessId(h, out var pid);
        return (int)pid;
    }

    private static bool IsCloaked(IntPtr h) =>
        DwmGetWindowAttribute(h, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    private const int DwmwaCloaked = 14;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010;
    private const uint SwpNoOwnerZOrder = 0x0200, SwpAsyncWindowPos = 0x4000;
    private const int SwShowNoActivate = 4; // restores a minimised window without activating it
    private const uint GwHwndPrev = 3;
    private const uint InputMouse = 0;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint TokenQuery = 0x0008;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public MouseInput Mouse; // largest member of the native union: correct INPUT size
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
#endif
