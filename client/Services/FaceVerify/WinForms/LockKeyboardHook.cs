#if FACE_WINFORMS_LOCKER
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace client.Services.FaceVerify.WinForms;

/// <summary>
/// Low-level keyboard hook of a lock screen on a DEDICATED thread with its own message loop.
///
/// Why its own thread: Windows calls a low-level hook on the thread that installed it, and silently
/// removes the hook for good when one call takes longer than LowLevelHooksTimeout (≤ 1 s). On the
/// lock window's UI thread every repaint (the pulsing ScreenGuard warning repainted the whole screen
/// 25× a second) delayed the hook → Windows dropped it → Win / Alt+Tab / Win+Ctrl+arrows worked
/// again on a "locked" PC. Here the thread does nothing else, runs at high priority, and the hook
/// is re-installed every few seconds (new one first, then the old one off — never a gap), so even a
/// long GC pause cannot leave the PC without it. The callback only decides
/// (<see cref="LockKeyPolicy.Decide"/>); Win+L locks Windows from the message loop, outside it.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class LockKeyboardHook : IDisposable
{
    private const int ReinstallEveryMs = 3000;

    private readonly HookProc _proc; // the delegate must stay alive while hooked
    private readonly SharedWinKeyState _win = new();
    private readonly ManualResetEventSlim _ready = new(false);
    private Thread? _thread;
    private volatile uint _threadId;
    private volatile bool _active;
    private IntPtr _module;

    private LockKeyboardHook()
    {
        _proc = OnKey;
    }

    /// <summary>Starts the hook thread; returns once the hook is installed (or after 2 s).</summary>
    public static LockKeyboardHook Start()
    {
        var hook = new LockKeyboardHook();
        // Compile the decision path now, not during the first key press.
        _ = LockKeyPolicy.Decide(LockKeyPolicy.VkTab, true, false, false, LockKeyPolicy.IsWinHeld(0, 0));
        hook._active = true;
        hook._thread = new Thread(hook.Run)
        {
            IsBackground = true,
            Name = "lock-keys",
            Priority = ThreadPriority.Highest,
        };
        hook._thread.Start();
        hook._ready.Wait(2000);
        return hook;
    }

    /// <summary>Unhooks and ends the thread. From now on no key is blocked.</summary>
    public void Dispose()
    {
        _active = false; // the callback lets everything through from this instant
        var thread = _thread;
        _thread = null;
        if (thread == null) return;
        for (var i = 0; i < 20; i++)
        {
            var tid = _threadId;
            if (tid != 0 && PostThreadMessage(tid, WmQuit, IntPtr.Zero, IntPtr.Zero)) break;
            if (!thread.IsAlive) break;
            Thread.Sleep(50);
        }
        if (thread != Thread.CurrentThread) thread.Join(1000);
        _win.Dispose();
    }

    private void Run()
    {
        var hook = IntPtr.Zero;
        var timer = UIntPtr.Zero;
        try
        {
            // Create this thread's message queue before anyone posts to it.
            PeekMessage(out _, IntPtr.Zero, WmUser, WmUser, PmNoRemove);
            _threadId = GetCurrentThreadId();
            _module = GetModuleHandle(null);
            hook = Install();
            timer = SetTimer(IntPtr.Zero, UIntPtr.Zero, ReinstallEveryMs, IntPtr.Zero);
            _ready.Set();

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WmTimer && msg.hwnd == IntPtr.Zero)
                {
                    if (!_active) continue;
                    var fresh = Install();
                    if (fresh == IntPtr.Zero) continue; // keep the old one
                    if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
                    hook = fresh;
                }
                else if (msg.message == WmLockWorkstation)
                {
                    if (_active) LockWorkStation();
                }
                else if (msg.message == WmReleaseWin)
                {
                    // Even when the lock is just ending: Windows must not keep the key held.
                    ReleaseWinInWindows((ushort)msg.wParam);
                }
            }
        }
        catch
        {
            // Keys stay usable; the lock window still covers the screen.
        }
        finally
        {
            if (timer != UIntPtr.Zero) KillTimer(IntPtr.Zero, timer);
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            _ready.Set();
        }
    }

    private IntPtr Install() => SetWindowsHookEx(WhKeyboardLl, _proc, _module, 0);

    /// <summary>
    /// Dummy key, then the Windows key-up, marked as ours (every lock hook lets them through): Windows
    /// no longer has the key held, and the dummy key in between keeps the Start menu closed.
    /// </summary>
    private static void ReleaseWinInWindows(ushort vk)
    {
        try
        {
            var inputs = new[]
            {
                KeyInput(DummyVk, 0u),
                KeyInput(DummyVk, KeyEventFKeyUp),
                KeyInput(vk, KeyEventFKeyUp | KeyEventFExtendedKey),
            };
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        }
        catch
        {
            // Windows keeps the key held until it is pressed again; the hook still blocks Win+keys.
        }
    }

    private static Input KeyInput(ushort vk, uint flags) => new()
    {
        Type = InputKeyboard,
        U = new InputUnion { Keyboard = new KeybdInput { Vk = vk, Flags = flags, ExtraInfo = InjectedMarker } },
    };

    /// <summary>Called by Windows for every key event on the PC. Decide only — nothing slow here.</summary>
    private IntPtr OnKey(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _active)
        {
            try
            {
                // Our own key-up fix-up (see ReleaseWinInWindows): always through.
                if (Marshal.ReadIntPtr(lParam, 16) == InjectedMarker) // KBDLLHOOKSTRUCT.dwExtraInfo
                    return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                var message = (int)wParam;
                var keyDown = message is WmKeyDown or WmSysKeyDown;
                var vk = Marshal.ReadInt32(lParam);          // KBDLLHOOKSTRUCT.vkCode
                var flags = Marshal.ReadInt32(lParam, 8);    // KBDLLHOOKSTRUCT.flags
                var now = Environment.TickCount64;
                // Key state as Windows sees it (keys this hook swallowed never reach it).
                var windowsHasWinDown = (GetAsyncKeyState(LockKeyPolicy.VkLWin) & 0x8000) != 0
                                        || (GetAsyncKeyState(LockKeyPolicy.VkRWin) & 0x8000) != 0;
                if (LockKeyPolicy.IsWinKey(vk))
                {
                    if (keyDown) _win.MarkDown(now);
                    else _win.MarkUp();
                    if (LockKeyPolicy.MustReleaseWinInWindows(vk, keyDown, (GetAsyncKeyState(vk) & 0x8000) != 0))
                        PostThreadMessage(_threadId, WmReleaseWin, (IntPtr)vk, IntPtr.Zero);
                }
                var alt = (flags & LlkhfAltDown) != 0;
                var ctrl = (GetAsyncKeyState(VkControl) & 0x8000) != 0;
                var winHeld = LockKeyPolicy.IsWinHeld(_win.LastDown(), now, windowsHasWinDown);
                switch (LockKeyPolicy.Decide(vk, keyDown, alt, ctrl, winHeld))
                {
                    case LockKeyVerdict.Block:
                        return (IntPtr)1;
                    case LockKeyVerdict.LockWorkstation:
                        _win.MarkUp(); // the keys are released on the Windows lock screen, never seen here
                        PostThreadMessage(_threadId, WmLockWorkstation, IntPtr.Zero, IntPtr.Zero);
                        return (IntPtr)1;
                }
            }
            catch
            {
                // Never let an exception out of a hook callback.
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    /// <summary>
    /// "Windows key held" shared by every lock process of this sign-in (face lock, ScreenGuard
    /// warning, policy screen may be up together, each with its own hook). The newest hook swallows
    /// the Windows key before the others see it, and each re-install changes which hook is newest,
    /// so the key-down and key-up can reach different processes; one shared value keeps Win+L
    /// working and never leaves a stale "held" behind. Falls back to this process only.
    /// </summary>
    private sealed class SharedWinKeyState : IDisposable
    {
        private readonly MemoryMappedFile? _map;
        private readonly MemoryMappedViewAccessor? _view;
        private long _local;

        public SharedWinKeyState()
        {
            try
            {
                _map = MemoryMappedFile.CreateOrOpen(client.Core.SingleInstanceService.PerSessionName("-lock-keys"), 16);
                _view = _map.CreateViewAccessor(0, 16);
            }
            catch
            {
                _view = null;
            }
        }

        public void MarkDown(long now) => Write(now);

        public void MarkUp() => Write(0);

        /// <summary>Tick of the last Windows-key down seen by any lock hook of this sign-in, 0 = released.</summary>
        public long LastDown() => Read();

        private long Read()
        {
            try
            {
                if (_view != null) return _view.ReadInt64(0);
            }
            catch { /* disposed / unavailable */ }
            return Interlocked.Read(ref _local);
        }

        private void Write(long value)
        {
            try
            {
                if (_view != null)
                {
                    _view.Write(0, value);
                    return;
                }
            }
            catch { /* disposed / unavailable */ }
            Interlocked.Exchange(ref _local, value);
        }

        public void Dispose()
        {
            try { _view?.Dispose(); } catch { /* ignore */ }
            try { _map?.Dispose(); } catch { /* ignore */ }
        }
    }

    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const uint WmQuit = 0x0012;
    private const uint WmTimer = 0x0113;
    private const uint WmUser = 0x0400;
    private const uint WmLockWorkstation = 0x8000 + 0x51; // WM_APP + n
    private const uint WmReleaseWin = 0x8000 + 0x52;
    private const uint PmNoRemove = 0x0000;
    private const int LlkhfAltDown = 0x20;
    private const int VkControl = 0x11;
    private const ushort DummyVk = 0xFF;                 // no key: only tells Windows "another key came"
    private const uint InputKeyboard = 1;
    private const uint KeyEventFExtendedKey = 0x0001;
    private const uint KeyEventFKeyUp = 0x0002;
    /// <summary>dwExtraInfo of the key events this hook injects itself ("ALKY").</summary>
    private static readonly IntPtr InjectedMarker = new(0x414C4B59);

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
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

    /// <summary>The native INPUT union: sized by its largest member (MOUSEINPUT) on x86 and x64.</summary>
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeybdInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion U;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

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

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIdEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hWnd, UIntPtr uIdEvent);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();
}
#endif
