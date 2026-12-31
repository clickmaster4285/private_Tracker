#if FACE_WINFORMS_LOCKER
using System.Drawing;
using System.Runtime.Versioning;
using System.Windows.Forms;
using client.Services.FaceVerify.WinForms;

namespace client.Services.ScreenGuard.WinForms;

/// <summary>
/// Full-screen "screen capture detected" lock (client.exe --screenguard-lock). Covers every monitor,
/// stays on top, refuses to close, and pulls itself back to the front. It exits only when the
/// tracker deletes screenguard\lock.json after an administrator unlocked the PC from the web.
/// Like the face soft-lock this is an application window, not the Windows secure desktop.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ScreenGuardLockHost
{
    private static bool _appInit;

    private static void InitApp()
    {
        if (_appInit) return;
        _appInit = true;
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
    }

    /// <summary>
    /// Standby process: load WinForms, fonts and the lock form once (off-screen, never shown), so the
    /// real warning appears without the start-up delay.
    /// </summary>
    public static void Warmup()
    {
        try
        {
            InitApp();
            using var f = new LockForm(Screen.PrimaryScreen ?? Screen.AllScreens[0], true, null);
            f.CreateControl();
            f.AllowClose();
        }
        catch { /* the warning still works, just a bit slower */ }
    }

    public static void Run()
    {
        InitApp();
        Application.Run(new LockContext());
    }

    private sealed class LockContext : ApplicationContext
    {
        private readonly List<LockForm> _forms = new();
        private readonly System.Windows.Forms.Timer _timer;
        private LockForm? _main;
        // "Breathing" pulse: one dark → bright → dark cycle every 1.6 s. Cheap: at most ~12 frames a
        // second and a repaint only when the colour step changes (it repainted the whole screen 25×
        // a second on the UI thread; weak office PCs struggled).
        private const int PulseSteps = 20;
        private readonly System.Windows.Forms.Timer _pulse = new() { Interval = 80 };
        private readonly DateTime _pulseStart = DateTime.UtcNow;
        private int _pulseStep = -1;

        private bool _messageMode;
        // Same protection as the face lock: taskbar hidden, Windows key / Alt+Tab / Ctrl+Esc
        // blocked, kept in front and on the current virtual desktop (own threads, see LockGuard).
        private client.Services.FaceVerify.WinForms.LockScreenShield? _shield;

        private void EngageShield()
        {
            if (_main is null) return;
            _shield?.Dispose();
            _shield = new client.Services.FaceVerify.WinForms.LockScreenShield(_main, coverOtherScreens: false,
                extraWindows: _forms.Where(f => f != _main).ToList());
            _shield.Engage();
        }

        private void ReleaseShield()
        {
            try { _shield?.Dispose(); } catch { /* ignore */ }
            _shield = null;
        }
        // While the admin's message is shown, a new capture (tracker writes lock.json again) re-locks at once.
        private readonly System.Windows.Forms.Timer _relockWatch = new() { Interval = 300 };
        private bool _relocking;
        private int _frontTicks;

        public LockContext()
        {
            _timer = new System.Windows.Forms.Timer { Interval = 400 };
            _timer.Tick += (_, _) => Tick();
            _pulse.Tick += (_, _) => Pulse();
            _relockWatch.Tick += (_, _) =>
            {
                if (_messageMode && ScreenGuardLock.IsLocked) { Relock(); return; }
                // The face lock gives way while this message is up; keep the message itself in front
                // (once a second, no activation fight) until OK / the auto-close.
                if (_messageMode && _main is { IsDisposed: false } m && ++_frontTicks % 3 == 0)
                {
                    m.TopMost = true;
                    m.BringToFront();
                }
            };

            // Opened only to show the admin's unlock message (lock already lifted).
            if (!ScreenGuardLock.IsLocked && ScreenGuardLock.HasUnlockMessage)
            {
                var screen = Screen.PrimaryScreen ?? Screen.AllScreens[0];
                _main = new LockForm(screen, true, null);
                _forms.Add(_main);
                _main.Show();
                ShowMessage();
                return;
            }

            ShowLock();
        }

        private void ShowLock()
        {
            _messageMode = false;
            var state = ScreenGuardLock.Read();
            foreach (var screen in Screen.AllScreens)
            {
                var f = new LockForm(screen, screen.Primary, state);
                _forms.Add(f);
                if (screen.Primary) _main = f;
                f.Show();
            }
            _main ??= _forms.FirstOrDefault();
            _main?.Activate();
            EngageShield();
            _pulseStep = -1; // new forms: paint the current pulse colour at once
            _pulse.Start();
            _timer.Start();
        }

        /// <summary>Captured again while the unlock message was up: drop the message, lock again.</summary>
        private void Relock()
        {
            _relockWatch.Stop();
            _relocking = true;
            ScreenGuardLock.ClearUnlockMessage();
            foreach (var f in _forms.ToList()) f.AllowClose();
            _forms.Clear();
            _main = null;
            _relocking = false;
            ShowLock();
        }

        private void Pulse()
        {
            var t = (DateTime.UtcNow - _pulseStart).TotalSeconds;
            var phase = (1 - Math.Cos(2 * Math.PI * t / 1.6)) / 2; // 0..1, eased at both ends
            var step = (int)Math.Round(phase * PulseSteps);
            if (step == _pulseStep) return; // same colour: no repaint
            _pulseStep = step;
            foreach (var f in _forms) f.SetPulse((double)step / PulseSteps);
        }

        /// <summary>Lock lifted by an admin: turn the main screen into the admin's message.</summary>
        private void ShowMessage()
        {
            _messageMode = true;
            _timer.Stop();
            _pulse.Stop();
            ReleaseShield(); // unlocked: taskbar and keys back; the message needs the OK click
            var msg = ScreenGuardLock.ReadUnlockMessage() ?? new ScreenGuardUnlockMessage();
            foreach (var f in _forms.Where(f => f != _main).ToList())
            {
                f.AllowClose();
                _forms.Remove(f);
            }
            if (_main is null)
            {
                ScreenGuardLock.ClearUnlockMessage();
                ExitThread();
                return;
            }
            _relockWatch.Start();
            _main.ShowUnlockMessage(msg, () =>
            {
                if (_relocking) return; // the message form is being replaced by a new lock
                _relockWatch.Stop();
                ScreenGuardLock.ClearUnlockMessage();
                foreach (var f in _forms) f.AllowClose();
                ExitThread();
            });
        }

        private void Tick()
        {
            if (_messageMode) return;
            if (!ScreenGuardLock.IsLocked)
            {
                if (ScreenGuardLock.HasUnlockMessage)
                {
                    ShowMessage();
                    return;
                }
                _timer.Stop();
                _pulse.Stop();
                ReleaseShield();
                foreach (var f in _forms) f.AllowClose();
                ExitThread();
                return;
            }
            foreach (var f in _forms) f.KeepOnTop();
            if (_main is { } m && !m.ContainsFocus) m.Activate();
        }
    }

    /// <summary>Title, explanation and camera badge for each reason the ScreenGuard lock opens.</summary>
    internal static (string Title, string Why, string Badge) DescribeReason(string? reason) => (reason ?? "capture") switch
    {
        "multiple_persons" => ("MORE THAN ONE PERSON DETECTED",
        "This screen opened because more than one person was in front of the camera. "
            + "Only you may sit at this PC.", "Multiple Persons"),
        "camera_blocked" => ("YOUR CAMERA IS COVERED",
        "The camera cannot see anything. It is covered by a hand, tape, paper, a sticker or the "
            + "privacy shutter. Uncover the camera. It must see you at all times while you work.", "Camera Covered"),
        "wristwatch" => ("WRISTWATCH DETECTED",
        "This screen opened because a wristwatch or smartwatch was seen on you at this PC. "
            + "Watches and smartwatches are not allowed at the PC. Take it off and keep it away from the desk.", "Watch Detected"),
        "earbuds" => ("EARBUDS DETECTED",
        "This screen opened because earbuds or a handsfree were seen on you at this PC. "
            + "They are not allowed at the PC. Take them out and keep them away from the desk.", "Earbuds Detected"),
        "usb" => ("USB DEVICE DETECTED",
        "This screen opened because a USB storage device was plugged in to this PC. "
            + "USB drives are not allowed. Unplug it and give it to your administrator.", "USB Detected"),
        "unknown_person" => ("UNAUTHORISED PERSON DETECTED",
        "This screen opened because the person in front of the camera is not the employee "
            + "signed in to this PC.", "Face Not Recognized"),
        _ => ("SCREEN CAPTURE DETECTED",
        "This screen opened because a phone was pointed at the screen to photograph or record it. "
            + "This is not allowed.", "Phone Detected"),
    };

    private sealed class LockForm : Form
    {
        private bool _allowClose;
        private bool _locked = true;
        private CiisLockSurface? _surface;
        public LockForm(Screen screen, bool primary, ScreenGuardLockState? state)
        {
            Text = "Alpha AI Tracker — Screen locked";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = screen.Bounds;
            TopMost = true;
            ShowInTaskbar = false; // the taskbar is hidden while locked
            KeyPreview = true;
            BackColor = Color.FromArgb(4, 14, 34);
            DoubleBuffered = true;

            // CIIS / Alpha Monitoring design on every monitor, edge to edge.
            var lockedAt = state?.LockedAt.ToLocalTime().DateTime ?? DateTime.Now;
            // Title = what happened; why = why this screen opened and what the employee must do.
            var (title, why, badge) = DescribeReason(state?.Reason);
            _surface = new CiisLockSurface();
            var v = _surface.View;
            v.BannerTitle = title;
            v.BannerDetail = "This PC is locked by security policy. Your administrator has been notified.";
            v.BannerWarning = true;
            v.CameraBadge = badge;
            v.CenterTitle = primary ? "PC LOCKED" : "This screen is locked";
            v.CenterBody = why;
            v.CenterAccent = "Only an administrator can unlock this PC.";
            // Time in bold; no employee id on the screen (shoulder-surfing / photos of the lock screen).
            v.CenterFooter = $"Locked at {lockedAt:HH:mm:ss}  ·  {lockedAt:dd MMM yyyy}";
            v.Status = new[]
            {
                ("AI SURVEILLANCE", "ACTIVE"),
                ("SCREEN LOCKED", "FOR SECURITY"),
                ("ADMINISTRATOR", "UNLOCK REQUIRED"),
            };
            v.CameraLabel = "Camera: " + Environment.UserName;
            Controls.Add(_surface);
            if (primary) SirenStopPanel.Attach(this);
            // No network: the code to read to the administrator by phone appears by itself.
            if (primary && state is not null) OfflineUnlockPanel.Attach(this);

            FormClosing += (_, e) =>
            {
                if (_allowClose) return;
                e.Cancel = true;
                KeepOnTop();
            };
            KeyDown += (_, e) =>
            {
                if (e.Alt && e.KeyCode == Keys.F4) e.Handled = true;
            };
            Deactivate += (_, _) => { if (!_allowClose) KeepOnTop(); };
        }

        /// <summary>
        /// Replace the warning with the admin's unlock message. Closes on OK, or by itself after 30 s
        /// (no note) / 10 min (with a note).
        /// </summary>
        /// <summary>Breathing warning: the red banner fades dark ↔ bright (phase 0..1).</summary>
        public void SetPulse(double phase)
        {
            if (!_locked || IsDisposed) return;
            if (_surface is null) return;
            _surface.View.Pulse = phase;
            _surface.InvalidateBanner();
        }

        public void ShowUnlockMessage(ScreenGuardUnlockMessage msg, Action onDone)
        {
            _locked = false;
            _allowClose = true;
            SuspendLayout();
            Controls.Clear();
            _surface?.Dispose();
            _surface = null;
            BackColor = Color.FromArgb(14, 92, 52);
            var hasNote = !string.IsNullOrWhiteSpace(msg.Note);

            var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, Padding = new Padding(80) };
            panel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            for (var i = 0; i < 5; i++) panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            panel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            Label L(string text, float size, FontStyle style, Color color, int height) => new()
            {
                Text = text, AutoSize = false, Dock = DockStyle.Fill, Height = height,
                TextAlign = ContentAlignment.MiddleCenter, ForeColor = color, Font = new Font("Segoe UI", size, style),
            };
            panel.Controls.Add(new Label { Dock = DockStyle.Fill }, 0, 0);
            panel.Controls.Add(L("✔  This PC has been unlocked", 32, FontStyle.Bold, Color.White, 90), 0, 1);
            // No admin name on the employee screen: just the role and the time.
            panel.Controls.Add(L($"Unlocked by the administrator at {msg.UnlockedAt.ToLocalTime():HH:mm}", 16, FontStyle.Bold, Color.FromArgb(215, 255, 230), 50), 0, 2);
            panel.Controls.Add(L(hasNote ? "MESSAGE FROM YOUR ADMINISTRATOR" : "", 18, FontStyle.Bold, Color.FromArgb(255, 222, 110), hasNote ? 44 : 4), 0, 3);
            // The admin's instruction is the point of this screen: large bold text, no box behind it.
            var noteFont = new Font("Segoe UI", msg.Note.Trim().Length > 160 ? 24f : 30f, FontStyle.Bold);
            // Height = the wrapped text itself (+ a little air), so there is no big gap above / below it.
            var noteWidth = Math.Max(400, Bounds.Width - 160 - 80);
            var noteHeight = hasNote
                ? TextRenderer.MeasureText(msg.Note.Trim(), noteFont, new Size(noteWidth, int.MaxValue), TextFormatFlags.WordBreak).Height + 16
                : 4;
            var note = new Label
            {
                Text = hasNote ? msg.Note.Trim() : "",
                AutoSize = false, Dock = DockStyle.Fill, Height = noteHeight,
                TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.White,
                BackColor = Color.Transparent,
                Font = noteFont, Padding = new Padding(40, 4, 40, 4),
            };
            panel.Controls.Add(note, 0, 4);
            var ok = new Button
            {
                Text = "OK", Width = 220, Height = 56, Anchor = AnchorStyles.None,
                BackColor = Color.White, ForeColor = Color.FromArgb(14, 92, 52), FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 16, FontStyle.Bold), Margin = new Padding(0, 16, 0, 0),
            };
            var done = false;
            void Finish()
            {
                if (done) return;
                done = true;
                onDone();
            }
            ok.Click += (_, _) => Finish();
            panel.Controls.Add(ok, 0, 5);
            panel.Controls.Add(new Label { Dock = DockStyle.Fill }, 0, 6);
            Controls.Add(panel);
            ResumeLayout();
            AcceptButton = ok;
            Activate();
            ok.Focus();

            var auto = new System.Windows.Forms.Timer { Interval = hasNote ? 10 * 60_000 : 30_000 };
            auto.Tick += (_, _) => { auto.Stop(); Finish(); };
            auto.Start();
            FormClosed += (_, _) => Finish();
        }


        public void KeepOnTop()
        {
            if (_allowClose || IsDisposed) return;
            if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
            TopMost = true;
            BringToFront();
        }

        public void AllowClose()
        {
            _allowClose = true;
            Close();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Alt | Keys.F4)) return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
}
#endif
