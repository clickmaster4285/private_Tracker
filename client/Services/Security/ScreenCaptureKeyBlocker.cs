using System.Runtime.InteropServices;
using client.Configuration;
using client.Core;
using client.Services.FaceVerify;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace client.Services.Security;

/// <summary>
/// Runtime Policies "Block screenshots &amp; screen recording" — the part that must run in the
/// employee's own session: a low-level keyboard hook that swallows the Windows screen-capture keys
/// before Windows acts on them:
///   Print Screen (alone, Alt+, Win+, Ctrl+)  → no picture in the clipboard / Screenshots folder,
///   Win+Shift+S / Win+Shift+R                → no Snipping Tool overlay / screen recording,
///   Win+G, Win+Alt+R, Win+Alt+PrtScn         → no Game Bar capture / recording.
/// The DLP service (ScreenCaptureBlockWorker) removes the capture apps, sets the policies and closes
/// capture programs; this closes the keys. Off while restrictions are removed for this account.
/// </summary>
public sealed class ScreenCaptureKeyBlocker : BackgroundService
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
    private const uint WM_QUIT = 0x0012;
    private const int VK_SNAPSHOT = 0x2C, VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_SHIFT = 0x10, VK_MENU = 0x12;
    private const int VK_FILLER = 0xE8; // unassigned key: tells the shell the Win key was "used" (no Start menu)
    private const uint LLKHF_INJECTED = 0x10;

    private readonly AppConfig _config;
    private readonly ILogger<ScreenCaptureKeyBlocker> _logger;
    private volatile bool _on;
    private uint _hookThreadId;
    private HookProc? _proc; // kept alive: the hook calls into it
    private int _blocked;
    private DateTime _lastAlert = DateTime.MinValue;

    public ScreenCaptureKeyBlocker(AppConfig config, ILogger<ScreenCaptureKeyBlocker> logger)
    {
        _config = config;
        _logger = logger;
    }

    /// <summary>Pure rule (unit-tested): should this key event be swallowed?</summary>
    internal static bool ShouldBlock(int vk, bool win, bool shift, bool alt)
    {
        if (vk == VK_SNAPSHOT) return true;                       // PrtScn, Alt/Win/Ctrl+PrtScn
        if (!win) return false;
        if (shift && (vk == 'S' || vk == 'R')) return true;       // Snipping Tool snip / record
        if (vk == 'G') return true;                               // Game Bar
        if (alt && vk == 'R') return true;                        // Game Bar record
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (ClientProcessMode.ParkTrackingWork) return; // the --gui window process: the tracker does it

        var thread = new Thread(HookThread) { IsBackground = true, Name = "ScreenCaptureKeyBlocker" };
        thread.Start();

        bool? last = null;
        while (!ct.IsCancellationRequested)
        {
            _on = RuntimeFeatureFlags.ScreenCaptureBlock() && !TrackingStop.Stopped;
            if (_on != last)
            {
                last = _on;
                _logger.LogInformation("Screen capture keys {State}", _on ? "BLOCKED (PrtScn, Win+Shift+S, Win+G, Win+Alt+R)" : "allowed");
            }
            var n = Interlocked.Exchange(ref _blocked, 0);
            if (n > 0)
            {
                _logger.LogWarning("Screen capture key pressed and blocked ({Count}x)", n);
                if (DateTime.UtcNow - _lastAlert > TimeSpan.FromMinutes(2))
                {
                    _lastAlert = DateTime.UtcNow;
                    _ = AwayLockWatcher.ReportAlertAsync("app_blocked", "medium", "",
                        $"Tried to take a screenshot / record the screen with the keyboard ({n}x: Print Screen, Win+Shift+S, Win+G or Win+Alt+R) — blocked.",
                        _logger);
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { break; }
        }
        if (_hookThreadId != 0) PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }

    private void HookThread()
    {
        _hookThreadId = GetCurrentThreadId();
        _proc = Callback;
        var hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (hook == IntPtr.Zero)
        {
            _logger.LogWarning("Screen capture keys: keyboard hook failed (error {Err})", Marshal.GetLastWin32Error());
            return;
        }
        _logger.LogInformation("Screen capture keys: keyboard hook installed");
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
        UnhookWindowsHookEx(hook);
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _on)
        {
            var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (kb.vkCode == VK_FILLER && (kb.flags & LLKHF_INJECTED) != 0)
                return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
            var win = Down(VK_LWIN) || Down(VK_RWIN);
            if (ShouldBlock((int)kb.vkCode, win, Down(VK_SHIFT), Down(VK_MENU)))
            {
                var msg = (int)wParam;
                if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
                {
                    Interlocked.Increment(ref _blocked);
                    if (win) TapFiller();
                }
                return (IntPtr)1; // swallowed: Windows never sees it
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private static void TapFiller()
    {
        var inputs = new INPUT[2];
        inputs[0].type = 1; inputs[0].ki.wVk = VK_FILLER;
        inputs[1].type = 1; inputs[1].ki.wVk = VK_FILLER; inputs[1].ki.dwFlags = 2; // KEYEVENTF_KEYUP
        SendInput(2, inputs, Marshal.SizeOf<INPUT>());
    }

    // ── Win32 ──
    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public KEYBDINPUT ki;
        [FieldOffset(8)] public MOUSEINPUT mi; // sizes the union like Windows does
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc fn, IntPtr hMod, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
}
