#if FACE_WINFORMS_LOCKER
using System.Drawing;
using System.Runtime.Versioning;
using System.Windows.Forms;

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
    public static void Run()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new LockContext());
    }

    private sealed class LockContext : ApplicationContext
    {
        private readonly List<LockForm> _forms = new();
        private readonly System.Windows.Forms.Timer _timer;
        private LockForm? _main;

        public LockContext()
        {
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

            _timer = new System.Windows.Forms.Timer { Interval = 400 };
            _timer.Tick += (_, _) => Tick();
            _timer.Start();
        }

        private void Tick()
        {
            if (!ScreenGuardLock.IsLocked)
            {
                _timer.Stop();
                foreach (var f in _forms) f.AllowClose();
                ExitThread();
                return;
            }
            foreach (var f in _forms) f.KeepOnTop();
            if (_main is { } m && !m.ContainsFocus) m.Activate();
        }
    }

    private sealed class LockForm : Form
    {
        private bool _allowClose;

        public LockForm(Screen screen, bool primary, ScreenGuardLockState? state)
        {
            Text = "Alpha AI Tracker — Screen locked";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = screen.Bounds;
            TopMost = true;
            ShowInTaskbar = primary;
            KeyPreview = true;
            BackColor = Color.FromArgb(120, 10, 16);

            if (primary)
            {
                var panel = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 1,
                    RowCount = 7,
                    BackColor = Color.Transparent,
                    Padding = new Padding(60),
                };
                panel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
                for (var i = 0; i < 5; i++) panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                panel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

                Label L(string text, float size, FontStyle style, Color color) => new()
                {
                    Text = text,
                    AutoSize = false,
                    Dock = DockStyle.Fill,
                    Height = (int)(size * 2.6),
                    TextAlign = ContentAlignment.MiddleCenter,
                    ForeColor = color,
                    Font = new Font("Segoe UI", size, style),
                };

                var when = state?.LockedAt.ToLocalTime().ToString("dd MMM yyyy HH:mm:ss") ?? DateTime.Now.ToString("dd MMM yyyy HH:mm:ss");
                panel.Controls.Add(new Label { Dock = DockStyle.Fill }, 0, 0);
                panel.Controls.Add(L("⚠  SCREEN CAPTURE DETECTED", 34, FontStyle.Bold, Color.White), 0, 1);
                panel.Controls.Add(L("A phone was pointed at this screen to photograph or record it. This is not allowed.", 16, FontStyle.Regular, Color.FromArgb(255, 225, 225)), 0, 2);
                panel.Controls.Add(L("This PC is locked by the security policy and the incident has been reported to your administrator.", 16, FontStyle.Regular, Color.FromArgb(255, 225, 225)), 0, 3);
                panel.Controls.Add(L("Only an administrator can unlock this PC.", 22, FontStyle.Bold, Color.FromArgb(255, 215, 90)), 0, 4);
                panel.Controls.Add(L($"Employee: {state?.EmployeeId ?? "-"}    ·    Locked at: {when}    ·    Ref: {Short(state?.EventId)}", 11, FontStyle.Regular, Color.FromArgb(255, 200, 200)), 0, 5);
                panel.Controls.Add(new Label { Dock = DockStyle.Fill }, 0, 6);
                Controls.Add(panel);
            }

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

        private static string Short(string? id) => string.IsNullOrEmpty(id) ? "-" : id.Length > 8 ? id[..8] : id;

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
