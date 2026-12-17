using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace AlphaAITracker.Service;

/// <summary>
/// Power button: the PC must not switch off and the press must sound the siren.
/// 1. Sets the power-button action (all power plans, AC and battery) to "Turn off the display"
///    and the display idle timeout to "never", re-applied every 10 minutes.
/// 2. Watches the console display state (GUID_CONSOLE_DISPLAY_STATE). With the idle timeout off,
///    the display only goes dark when the power button is pressed: siren + critical alert.
/// Holding the button about 4 s is a hardware power-off that Windows cannot block; the server then
/// raises its normal "PC disconnected" alert.
/// </summary>
internal static class PowerButtonGuard
{
    private static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;

    private static ILogger? _log;
    private static WndProc? _proc; // kept alive for the native window
    private static int _lastState = -1;
    private static DateTime _lastSirenUtc = DateTime.MinValue;
    private static int _started;

    internal static void Start(ILogger log)
    {
        if (!OperatingSystem.IsWindows() || Interlocked.Exchange(ref _started, 1) == 1) return;
        _log = log;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try { ApplyPowerSettings(); }
                catch (Exception ex) { _log?.LogDebug(ex, "Power button settings failed"); }
                await Task.Delay(TimeSpan.FromMinutes(10));
            }
        });
        var t = new Thread(WindowThread) { IsBackground = true, Name = "Alpha-PowerButton" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    private static void ApplyPowerSettings()
    {
        // 4 = turn off the display; VIDEOIDLE 0 = never turn the display off on idle.
        foreach (var scheme in ListSchemes())
        {
            foreach (var mode in new[] { "/setacvalueindex", "/setdcvalueindex" })
            {
                Powercfg($"{mode} {scheme} SUB_BUTTONS PBUTTONACTION 4");
                Powercfg($"{mode} {scheme} SUB_VIDEO VIDEOIDLE 0");
            }
        }
        Powercfg("/setactive SCHEME_CURRENT");
    }

    private static List<string> ListSchemes()
    {
        var list = new List<string>();
        var output = Powercfg("/list");
        foreach (var line in output.Split('\n'))
        {
            var i = line.IndexOf(':');
            if (i < 0) continue;
            var rest = line[(i + 1)..].Trim();
            var sp = rest.IndexOf(' ');
            var id = sp > 0 ? rest[..sp] : rest;
            if (Guid.TryParse(id, out _)) list.Add(id);
        }
        if (list.Count == 0) list.Add("SCHEME_CURRENT");
        return list;
    }

    private static string Powercfg(string args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "powercfg.exe"), args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi);
        if (p == null) return "";
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit(15000);
        return o;
    }

    private static void OnDisplayState(int state)
    {
        var prev = _lastState;
        _lastState = state;
        // 0 = off, 1 = on, 2 = dimmed. The first notification is only the current state.
        if (prev != 1 || state != 0) return;
        if (ConsolePause.Active || TrackingStop.Active) return; // admin maintenance
        if ((DateTime.UtcNow - _lastSirenUtc).TotalSeconds < 30) return;
        _lastSirenUtc = DateTime.UtcNow;
        _log?.LogWarning("Power button pressed (display switched off) — siren");
        try
        {
            MachineAccountWorker.RaiseSecurityAlert(
                "power_button", "critical",
                "Power button pressed on this PC. The PC stayed on and the siren sounded.",
                action: "alerted");
        }
        catch (Exception ex) { _log?.LogDebug(ex, "Power button alert failed"); }
        if (OfflineTamperGuard.SirenEnabled && !OfflineTamperGuard.SirenSnoozed)
            TamperSiren.Sound(_log, seconds: 60);
    }

    private static void WindowThread()
    {
        try
        {
            _proc = Proc;
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = GetModuleHandle(null),
                lpszClassName = "AlphaPowerButtonWatch",
            };
            if (RegisterClassEx(ref wc) == 0) { _log?.LogWarning("Power button watch: RegisterClassEx failed"); return; }
            var hwnd = CreateWindowEx(0, wc.lpszClassName, "", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) { _log?.LogWarning("Power button watch: CreateWindowEx failed"); return; }
            var g = ConsoleDisplayState;
            if (RegisterPowerSettingNotification(hwnd, ref g, 0) == IntPtr.Zero)
            {
                _log?.LogWarning("Power button watch: RegisterPowerSettingNotification failed");
                return;
            }
            _log?.LogInformation("Power button watch running (siren on press, PC stays on)");
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch (Exception ex) { _log?.LogWarning(ex, "Power button watch stopped"); }
    }

    private static IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_POWERBROADCAST && wParam.ToInt64() == PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
        {
            try
            {
                var s = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
                if (s.PowerSetting == ConsoleDisplayState && s.DataLength >= 4)
                    OnDisplayState(s.Data);
            }
            catch { /* ignore */ }
            return new IntPtr(1);
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public int DataLength;
        public int Data;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid setting, int flags);
    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
}
