#if FACE_WINFORMS_LOCKER
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows.Forms;
using Microsoft.Win32;

namespace client.Services.Watermark;

/// <summary>
/// A faint, click-through watermark tiled across every monitor — officer, seat/PC and the time —
/// so a phone photo of a screen identifies who (and when) it was taken. It never takes focus, never
/// blocks input (WS_EX_TRANSPARENT), and shows on the desktop only (hidden while an app window covers it). Run as <c>client.exe --watermark
/// --officer=.. --seat=.. --pc=.. --parent=&lt;pid&gt;</c>; it exits when the tracker (parent) exits.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WatermarkOverlay
{
    public static void Run(string officer, string seat, string pc, int parentPid)
    {
        if (!OperatingSystem.IsWindows()) return;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var forms = new List<WatermarkForm>();
        void Build()
        {
            foreach (var f in forms) { try { f.Close(); f.Dispose(); } catch { /* ignore */ } }
            forms.Clear();
            foreach (var s in Screen.AllScreens)
            {
                var f = new WatermarkForm(s.Bounds, officer, seat, pc);
                forms.Add(f);
                f.Show();
            }
        }
        Build();

        void Rebuild(object? _, EventArgs __) => Build();
        SystemEvents.DisplaySettingsChanged += Rebuild;

        var timer = new System.Windows.Forms.Timer { Interval = 1000 };
        var tick = 0;
        timer.Tick += (_, _) =>
        {
            tick++;
            // A full-screen topmost window owned by another process is a lock / sign-in gate
            // (the face lock, Face Gate or ScreenGuard lock, which re-assert topmost every ~400 ms).
            // Do NOT fight it for topmost — that makes the watermark flicker over a security screen.
            // Hide entirely while it is up; show again once the desktop is back.
            var blocked = ForeignFullscreenTopmostActive();
            foreach (var f in forms)
            {
                // Desktop only: hide while any app window covers the badge's spot (an app is open
                // over it); show again when the desktop there is visible.
                if (blocked || CoveredByAppWindow(f.Bounds))
                {
                    if (f.Visible) f.Visible = false;
                }
                else
                {
                    if (!f.Visible) { f.Visible = true; f.RefreshContent(); }
                    f.KeepOnTop();                 // stay above normal windows, never activate
                }
            }
            if (!blocked && tick % 15 == 0) foreach (var f in forms) f.RefreshContent(); // refresh the time
            if (parentPid > 0)
            {
                try { if (Process.GetProcessById(parentPid).HasExited) Application.Exit(); }
                catch { Application.Exit(); } // parent gone (sign-out / tracker stopped)
            }
        };
        timer.Start();

        try { Application.Run(); }
        finally { SystemEvents.DisplaySettingsChanged -= Rebuild; }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder buf, int max);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out int value, int size);
    private const uint GW_HWNDNEXT = 2;
    private const int DWMWA_CLOAKED = 14, WS_EX_TRANSPARENT_FLAG = 0x20, WS_EX_TOOLWINDOW_FLAG = 0x80;

    /// <summary>
    /// True when a visible app window lies over <paramref name="area"/> (walks the window stack from
    /// the top down to the desktop). Skips our own windows, the taskbar, minimized, hidden / cloaked
    /// (e.g. closed Start menu, other virtual desktops), click-through overlays and tool windows.
    /// </summary>
    private static bool CoveredByAppWindow(Rectangle area)
    {
        try
        {
            var me = (uint)Environment.ProcessId;
            var cls = new System.Text.StringBuilder(64);
            for (var h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDNEXT))
            {
                if (!IsWindowVisible(h) || IsIconic(h)) continue;
                GetWindowThreadProcessId(h, out var pid);
                if (pid == me) continue;
                cls.Clear(); GetClassName(h, cls, cls.Capacity);
                var c = cls.ToString();
                if (c is "Progman" or "WorkerW") return false;          // reached the desktop
                if (c is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") continue;
                var ex = GetWindowLong(h, GWL_EXSTYLE);
                if ((ex & (WS_EX_TRANSPARENT_FLAG | WS_EX_TOOLWINDOW_FLAG)) != 0) continue;
                if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
                if (!GetWindowRect(h, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) continue;
                if (Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom).IntersectsWith(area)) return true;
            }
        }
        catch { /* show it */ }
        return false;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out WinRect r);
    [StructLayout(LayoutKind.Sequential)] private struct WinRect { public int Left, Top, Right, Bottom; }
    private const int GWL_EXSTYLE = -20, WS_EX_TOPMOST_FLAG = 0x8;

    /// <summary>
    /// True when the foreground window belongs to another process, is marked topmost and covers its
    /// whole monitor — i.e. a lock / sign-in gate (face lock, Face Gate, ScreenGuard lock) is up.
    /// The watermark then hides instead of fighting it for topmost.
    /// </summary>
    private static bool ForeignFullscreenTopmostActive()
    {
        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            GetWindowThreadProcessId(fg, out var pid);
            if (pid == (uint)Environment.ProcessId) return false;          // one of our own forms
            if ((GetWindowLong(fg, GWL_EXSTYLE) & WS_EX_TOPMOST_FLAG) == 0) return false; // not topmost
            if (!GetWindowRect(fg, out var r)) return false;
            var scr = Screen.FromHandle(fg).Bounds;
            return (r.Right - r.Left) >= scr.Width - 8 && (r.Bottom - r.Top) >= scr.Height - 8;
        }
        catch { return false; }
    }

    // Per-pixel-alpha layered window: pure-black anti-aliased text on a fully transparent background,
    // with no colour-key fringing and no panel. Drawn as a small badge lifted off the taskbar in the
    // bottom-right corner of its monitor.
    [SupportedOSPlatform("windows")]
    private sealed class WatermarkForm : Form
    {
        private readonly string _line1;      // officer · seat/PC
        private const int WS_EX_LAYERED = 0x80000, WS_EX_TRANSPARENT = 0x20,
                          WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x80;
        private static readonly IntPtr HWND_TOPMOST = new(-1);
        private const uint SWP_NOMOVE = 0x2, SWP_NOSIZE = 0x1, SWP_NOACTIVATE = 0x10;
        private const int ULW_ALPHA = 0x2, PAD = 8, RIGHT_MARGIN = 30, TOP_MARGIN = 28; // top-right corner

        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDC, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hWnd, IntPtr screenDC, ref Pt dst, ref Sz size, IntPtr srcDC, ref Pt src, int key, ref Blend blend, int flags);
        [StructLayout(LayoutKind.Sequential)] private struct Pt { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct Sz { public int W, H; }
        [StructLayout(LayoutKind.Sequential)] private struct Blend { public byte Op, Flags, Alpha, Format; }

        public WatermarkForm(Rectangle monitor, string officer, string seat, string pc)
        {
            var place = string.IsNullOrWhiteSpace(seat) ? pc : seat;
            _line1 = string.Join("    •    ", new[] { officer, place }.Where(s => !string.IsNullOrWhiteSpace(s)));
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;

            // Size the window to the text, then pin it to the top-right corner of the monitor.
            using var measure = Graphics.FromImage(new Bitmap(1, 1));
            using var fTitle = Fonts.Title();
            using var fTime = Fonts.Time();
            var s1 = measure.MeasureString(_line1, fTitle);
            var s2 = measure.MeasureString(DateTime.Now.ToString("yyyy-MM-dd    HH:mm"), fTime);
            var w = (int)Math.Ceiling(Math.Max(s1.Width, s2.Width)) + PAD * 2;
            var h = (int)Math.Ceiling(s1.Height + 4 + s2.Height) + PAD * 2;
            Bounds = new Rectangle(monitor.Right - w - RIGHT_MARGIN, monitor.Top + TOP_MARGIN, w, h);
            TopMost = true;
            Enabled = false; // never receives input
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
                return cp;
            }
        }

        protected override void OnShown(EventArgs e) { base.OnShown(e); RefreshContent(); }

        public void KeepOnTop()
        {
            try { SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); }
            catch { /* ignore */ }
        }

        /// <summary>Repaint the pure-black text onto the transparent layered surface (e.g. to refresh the time).</summary>
        public void RefreshContent()
        {
            if (!IsHandleCreated || !Visible) return;
            try
            {
                using var bmp = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias; // alpha-correct, crisp
                    using var fTitle = Fonts.Title();
                    using var fTime = Fonts.Time();
                    using var ink = new SolidBrush(Color.Black); // pure black, bold
                    var s1 = g.MeasureString(_line1, fTitle);
                    g.DrawString(_line1, fTitle, ink, PAD, PAD);
                    g.DrawString(DateTime.Now.ToString("yyyy-MM-dd    HH:mm"), fTime, ink, PAD, PAD + s1.Height + 4);
                }
                PushLayered(bmp);
            }
            catch { /* ignore render errors */ }
        }

        private void PushLayered(Bitmap bmp)
        {
            var screen = GetDC(IntPtr.Zero);
            var mem = CreateCompatibleDC(screen);
            var hbmp = bmp.GetHbitmap(Color.FromArgb(0));
            var old = SelectObject(mem, hbmp);
            var size = new Sz { W = bmp.Width, H = bmp.Height };
            var src = new Pt { X = 0, Y = 0 };
            var dst = new Pt { X = Left, Y = Top };
            var blend = new Blend { Op = 0 /*AC_SRC_OVER*/, Flags = 0, Alpha = 255, Format = 1 /*AC_SRC_ALPHA*/ };
            UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, ULW_ALPHA);
            SelectObject(mem, old);
            DeleteObject(hbmp);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }

        private static class Fonts
        {
            // Times New Roman, bold (a classic, formal serif face).
            public static Font Title() => new("Times New Roman", 16f, FontStyle.Bold);
            public static Font Time() => new("Times New Roman", 14f, FontStyle.Bold);
        }
    }
}
#endif
