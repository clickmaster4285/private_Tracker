#if FACE_WINFORMS_LOCKER
using System.Drawing;
using System.Runtime.Versioning;
using System.Windows.Forms;
using Microsoft.Win32;

namespace client.Services.FaceVerify.WinForms;

/// <summary>
/// Makes a lock window really cover the PC while it is up:
///   • taskbar hidden on every monitor (shown again on release, unless another lock still holds it),
///   • every other monitor blacked out — also one plugged in while the lock is up,
///   • the Windows key and every Win+key, Alt+Tab, Alt+Shift+Tab, Alt+Esc, Alt+F4, Alt+Space,
///     Ctrl+Esc, Ctrl+Shift+Esc, the menu key and Print Screen swallowed; Win+L still locks Windows
///     and Ctrl+Alt+Del cannot be blocked by any program (Windows design),
///   • pushed back on top / into the foreground / onto the virtual desktop the user is on.
/// The keyboard hook and the "keep in front" work run on their own threads (<see cref="LockGuard"/>),
/// so a busy or painting UI thread cannot switch them off. The mouse keeps working (buttons such
/// as Retry / OK stay clickable).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class LockScreenShield : IDisposable
{
    private readonly Form _main;
    private readonly List<CoverForm> _covers = new();
    private readonly List<Form> _extra;
    private readonly bool _coverOtherScreens;
    private readonly bool _fitPrimaryScreen;
    private readonly Func<bool>? _yieldTo;
    private LockGuard? _guard;
    private bool _engaged;

    /// <param name="coverOtherScreens">false when the caller already puts its own window on every monitor.</param>
    /// <param name="yieldTo">
    /// True while a more important lock is up (the ScreenGuard warning over the face lock): this one
    /// then stays behind it instead of both pushing to the front (they flickered). Called from a
    /// background thread several times a second: must be thread-safe and fast.
    /// </param>
    /// <param name="fitPrimaryScreen">
    /// false = keep the main window's own size and position (a window that already spans every
    /// monitor); true = exactly the primary monitor, above the taskbar's area too.
    /// </param>
    /// <param name="extraWindows">The caller's own windows on the other monitors (kept in front / on the desktop too).</param>
    public LockScreenShield(Form main, bool coverOtherScreens = true, Func<bool>? yieldTo = null,
        bool fitPrimaryScreen = true, IEnumerable<Form>? extraWindows = null)
    {
        _main = main;
        _coverOtherScreens = coverOtherScreens;
        _yieldTo = yieldTo;
        _fitPrimaryScreen = fitPrimaryScreen;
        _extra = extraWindows?.Where(f => f != main).ToList() ?? new List<Form>();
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

        if (_main.ShowInTaskbar) _main.ShowInTaskbar = false;
        FitMain();
        _main.TopMost = true;

        foreach (var f in new[] { _main }.Concat(_extra))
        {
            f.HandleCreated += OnHandleChanged;
            f.HandleDestroyed += OnHandleChanged;
        }
        if (_coverOtherScreens)
        {
            foreach (var s in Screen.AllScreens)
                if (!s.Primary) AddCover(s);
        }
        try { SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged; }
        catch { /* no monitor hot-plug handling; the screens at start stay covered */ }

        try
        {
            _guard = new LockGuard(_yieldTo);
            PublishWindows();
            _guard.Start();
        }
        catch
        {
            // Keys stay usable; the window still covers the screen.
        }
    }

    public void Release()
    {
        if (!_engaged) return;
        _engaged = false;
        // Keys and taskbar first, before the desktop shows.
        try { _guard?.Stop(); } catch { /* ignore */ }
        _guard = null;
        try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { /* ignore */ }
        foreach (var f in Tracked())
        {
            f.HandleCreated -= OnHandleChanged;
            f.HandleDestroyed -= OnHandleChanged;
        }
        foreach (var f in _covers) CloseCover(f);
        _covers.Clear();
    }

    public void Dispose() => Release();

    private void FitMain()
    {
        if (!_fitPrimaryScreen) return;
        // Main window: exactly the primary monitor, above the taskbar's area too.
        var primary = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        if (_main.WindowState != FormWindowState.Normal) _main.WindowState = FormWindowState.Normal;
        _main.StartPosition = FormStartPosition.Manual;
        if (_main.Bounds != primary.Bounds) _main.Bounds = primary.Bounds;
    }

    private void AddCover(Screen s)
    {
        var f = new CoverForm(s.Bounds);
        f.FormClosing += (_, e) => { if (_engaged && !f.AllowClose) e.Cancel = true; };
        f.HandleCreated += OnHandleChanged;
        f.HandleDestroyed += OnHandleChanged;
        _covers.Add(f);
        f.Show();
    }

    private static void CloseCover(CoverForm f)
    {
        try
        {
            f.AllowClose = true;
            f.Close();
            f.Dispose();
        }
        catch { /* ignore */ }
    }

    /// <summary>
    /// Monitor plugged in / removed / primary changed while locked: the main window follows the
    /// primary monitor and every monitor that nothing of this lock covers gets a black cover.
    /// </summary>
    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        try
        {
            if (!_engaged || _main.IsDisposed || !_main.IsHandleCreated) return;
            if (_main.InvokeRequired) _main.BeginInvoke(RefreshScreens);
            else RefreshScreens();
        }
        catch { /* closing */ }
    }

    private void RefreshScreens()
    {
        if (!_engaged) return;
        try
        {
            FitMain();
            var screens = Screen.AllScreens;
            foreach (var c in _covers.ToList())
            {
                if (screens.Any(s => s.Bounds == c.Bounds)) continue;
                c.HandleCreated -= OnHandleChanged;
                c.HandleDestroyed -= OnHandleChanged;
                _covers.Remove(c);
                CloseCover(c); // its monitor is gone
            }
            foreach (var s in screens)
                if (!CoveredByUs(s.Bounds)) AddCover(s);
            PublishWindows();
        }
        catch { /* the guard keeps what is there in front */ }
    }

    /// <summary>One of this lock's windows covers (almost) all of <paramref name="screen"/>.</summary>
    private bool CoveredByUs(Rectangle screen)
    {
        long area = (long)screen.Width * screen.Height;
        if (area <= 0) return true;
        foreach (var f in Tracked())
        {
            if (f.IsDisposed || !f.Visible) continue;
            var i = Rectangle.Intersect(f.Bounds, screen);
            if ((long)i.Width * i.Height * 100 >= area * 95) return true;
        }
        return false;
    }

    private IEnumerable<Form> Tracked() => new[] { _main }.Concat(_covers).Concat(_extra);

    private void OnHandleChanged(object? sender, EventArgs e) => PublishWindows();

    /// <summary>Window handles for the guard threads (UI thread only: Handle is not thread-safe).</summary>
    private void PublishWindows()
    {
        var guard = _guard;
        if (guard == null) return;
        var list = new List<IntPtr>();
        foreach (var f in Tracked())
        {
            var alive = !f.IsDisposed && f.IsHandleCreated && !f.RecreatingHandle;
            if (f == _main) list.Add(alive ? f.Handle : IntPtr.Zero); // main stays first
            else if (alive) list.Add(f.Handle);
        }
        guard.SetWindows(list.ToArray());
    }

    /// <summary>Branded lock window over one extra monitor.</summary>
    private sealed class CoverForm : Form
    {
        public bool AllowClose;

        public CoverForm(Rectangle bounds)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            BackColor = Color.FromArgb(4, 14, 34);
            ShowInTaskbar = false;
            TopMost = true;
            // Same CIIS design as the main lock screen, edge to edge on this monitor.
            var surface = new CiisLockSurface();
            surface.View.BannerTitle = "SCREEN LOCKED";
            surface.View.BannerDetail = "This PC is locked for security. Look at the camera on the main screen to continue.";
            surface.View.CameraBadge = "";
            surface.View.CameraLabel = "Camera: " + Environment.UserName;
            surface.View.CenterTitle = "This screen is locked";
            surface.View.CenterBody = "Face verification is running on the main screen.";
            Controls.Add(surface);
        }

        /// <summary>The lock window keeps the keyboard focus when a cover appears.</summary>
        protected override bool ShowWithoutActivation => true;
    }
}

/// <summary>
/// Which lock is in front when several are up at once:
/// ScreenGuard warning (admin unlock) &gt; face lock &gt; policy screen.
/// Thread-safe and cheap (a file check and a named-mutex check). An error never means
/// "yield": a lock that cannot tell stays in front.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class LockPriority
{
    /// <summary>
    /// The ScreenGuard warning — or, after the admin unlocked, its green unlock message — is showing
    /// in this Windows sign-in. The message counts too: otherwise the face lock pulled itself in front
    /// of it every 150 ms the moment the lock was lifted, and both screens flickered.
    /// </summary>
    public static bool ScreenGuardWarningUp()
    {
        try
        {
            return (client.Services.ScreenGuard.ScreenGuardLock.IsLocked || UnlockMessageShowing())
                   && client.Services.ScreenGuard.ScreenGuardLock.IsWindowRunning();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Unlock message file present and young: the message closes by itself after at most 10 min,
    /// so an older file is a leftover and must never keep the face lock giving way.
    /// </summary>
    private static bool UnlockMessageShowing()
    {
        var path = client.Services.ScreenGuard.ScreenGuardLock.MessagePath;
        return File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromMinutes(11);
    }

    /// <summary>The face lock screen is up in this Windows sign-in.</summary>
    public static bool FaceLockUp()
    {
        try
        {
            if (!Mutex.TryOpenExisting(FacePaths.MutexName, out var existing)) return false;
            existing.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // exists, held by the face lock process
        }
        catch
        {
            return false;
        }
    }
}
#endif
