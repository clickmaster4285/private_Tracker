#if FACE_WINFORMS_LOCKER
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows.Forms;

namespace client.Services.FaceVerify.WinForms;

/// <summary>
/// Makes a lock window really cover the PC while it is up:
///   • taskbar hidden on every monitor (shown again on release),
///   • every other monitor blacked out,
///   • Windows key, Alt+Tab, Alt+Esc, Ctrl+Esc and Alt+F4 blocked (Ctrl+Alt+Del cannot be blocked
///     by any program — by Windows design),
///   • the lock pushed back on top of every window ~4 times a second, so pop-ups and
///     "always on top" windows of other programs cannot stay above it.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class LockScreenShield : IDisposable
{
    private readonly Form _main;
    private readonly List<Form> _covers = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private IntPtr _hook = IntPtr.Zero;
    private LowLevelKeyboardProc? _proc; // keep the delegate alive while hooked
    private bool _engaged;
    private readonly bool _coverOtherScreens;
    private readonly Func<bool>? _yieldTo;

    /// <param name="coverOtherScreens">false when the caller already puts its own window on every monitor.</param>
    /// <param name="yieldTo">
    /// True while a more important lock is up (the ScreenGuard warning over the face lock): this one
    /// then stays behind it instead of both pushing to the front 4× a second (they flickered).
    /// </param>
    public LockScreenShield(Form main, bool coverOtherScreens = true, Func<bool>? yieldTo = null)
    {
        _main = main;
        _coverOtherScreens = coverOtherScreens;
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

    public void Engage()
    {
        if (_engaged) return;
        _engaged = true;

        // Main window: exactly the primary monitor, above the taskbar's area too.
        var primary = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        _main.ShowInTaskbar = false;
        _main.WindowState = FormWindowState.Normal;
        _main.StartPosition = FormStartPosition.Manual;
        _main.Bounds = primary.Bounds;
        _main.TopMost = true;

        foreach (var s in Screen.AllScreens)
        {
            if (s.Primary || !_coverOtherScreens) continue;
            var f = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.Manual,
                Bounds = s.Bounds,
                BackColor = Color.FromArgb(18, 18, 22),
                ShowInTaskbar = false,
                TopMost = true,
            };
            f.FormClosing += (_, e) => { if (_engaged) e.Cancel = true; };
            f.Show();
            _covers.Add(f);
        }

        TaskbarControl.Hide();
        try
        {
            _proc = HookCallback;
            using var cur = Process.GetCurrentProcess();
            _hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(cur.MainModule?.ModuleName), 0);
        }
        catch { /* keys stay usable; the window still covers the screen */ }

        _timer.Tick += (_, _) => KeepOnTop();
        _timer.Start();
        KeepOnTop();
    }

    private void KeepOnTop()
    {
        if (!_engaged) return;
        try
        {
            TaskbarControl.Hide(); // Explorer restarts / re-shows it sometimes
            if (Yielding) return;  // the more important lock stays in front (no flicker)
            foreach (var f in _covers)
                if (!f.IsDisposed) SetWindowPos(f.Handle, HwndTopmost, 0, 0, 0, 0, SwpFlags | SwpNoActivate);
            if (_main.IsDisposed) return;
            SetWindowPos(_main.Handle, HwndTopmost, 0, 0, 0, 0, SwpFlags);
            if (GetForegroundWindow() != _main.Handle)
            {
                _main.Activate();
                SetForegroundWindow(_main.Handle);
            }
        }
        catch { /* next tick */ }
    }

    public void Release()
    {
        if (!_engaged) return;
        _engaged = false;
        _timer.Stop();
        try { if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook); } catch { /* ignore */ }
        _hook = IntPtr.Zero;
        foreach (var f in _covers)
        {
            try { f.Close(); f.Dispose(); } catch { /* ignore */ }
        }
        _covers.Clear();
        TaskbarControl.Show();
    }

    public void Dispose()
    {
        Release();
        _timer.Dispose();
    }

    // ── keyboard: swallow the keys that would leave the lock ──

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _engaged)
        {
            var kb = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            var vk = (Keys)kb.vkCode;
            var alt = (kb.flags & LlkhfAltdown) != 0;
            var ctrl = (GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) != 0;
            var block =
                vk is Keys.LWin or Keys.RWin or Keys.Apps
                || (alt && vk is Keys.Tab or Keys.Escape or Keys.F4 or Keys.Space)
                || (ctrl && vk == Keys.Escape);
            if (block) return (IntPtr)1;
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private const int WhKeyboardLl = 13;
    private const uint LlkhfAltdown = 0x20;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002, SwpNoActivate = 0x0010, SwpShowWindow = 0x0040;
    private const uint SwpFlags = SwpNoSize | SwpNoMove | SwpShowWindow;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
#endif
