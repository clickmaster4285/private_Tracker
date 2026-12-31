#if FACE_WINFORMS_LOCKER
using System.Drawing;
using System.Runtime.Versioning;
using System.Windows.Forms;
using client.Core;
using Microsoft.Extensions.Hosting;

namespace client.Services.FaceVerify.WinForms;

/// <summary>
/// Secret "stop siren" shortcut: Ctrl + Shift + F11 while the service's tamper siren sounds. Nothing on
/// the screen mentions it. It asks for the user name and password of a Windows administrator of this PC;
/// the service checks them (works offline).
/// It is a control INSIDE the lock screen / gate window, never a window of its own there: a second
/// window would lose the fight for the front against the lock.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SirenStopPanel : Panel
{
    private static string MarkerPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppInfo.DataFolderName, "dlp", "siren.on");

    /// <summary>The service refreshes the file about every 3 s while the siren plays.</summary>
    internal static bool Sounding()
    {
        try
        {
            return File.Exists(MarkerPath) && DateTime.UtcNow - File.GetLastWriteTimeUtc(MarkerPath) < TimeSpan.FromSeconds(12);
        }
        catch { return false; }
    }

    private readonly TextBox _user = new();
    private readonly TextBox _password = new();
    private readonly Label _status = new();
    private readonly Button _stop = new();
    private readonly Button _cancel = new();
    private readonly float _scale;

    /// <summary>Cancelled, or the siren was stopped.</summary>
    public event Action? Done;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    /// <summary>
    /// Ctrl + Shift + F11 held right now. Asked only while the siren sounds; read this way because a
    /// system-wide hot key registered by the tracker would never reach the lock screens.
    /// </summary>
    internal static bool ShortcutDown() =>
        GetAsyncKeyState(0x11) < 0 && GetAsyncKeyState(0x10) < 0 && GetAsyncKeyState(0x7A) < 0;
    private bool _busy;

    public SirenStopPanel(int dpi)
    {
        _scale = Math.Max(1f, dpi / 96f);
        BackColor = Color.FromArgb(10, 26, 56);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 11f);

        var title = MakeLabel("Windows administrator of this PC", 20, 14, 400, 26);
        title.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
        var userLabel = MakeLabel("User name", 20, 48, 400, 22);
        Place(_user, 20, 72, 400, 30);
        _user.MaxLength = 200;
        var passLabel = MakeLabel("Password", 20, 108, 400, 22);
        Place(_password, 20, 132, 400, 30);
        _password.MaxLength = 256;
        _password.UseSystemPasswordChar = true;
        Place(_status, 20, 168, 400, 44);
        _status.ForeColor = Color.FromArgb(255, 160, 130);
        Style(_stop, "Stop siren", Color.FromArgb(200, 24, 34));
        Place(_stop, 20, 216, 195, 40);
        _stop.Click += async (_, _) => await SubmitAsync();
        Style(_cancel, "Cancel", Color.FromArgb(40, 56, 90));
        Place(_cancel, 225, 216, 195, 40);
        _cancel.Click += (_, _) => Finish();
        foreach (var box in new[] { _user, _password })
            box.KeyDown += async (_, e) =>
            {
                if (e.KeyCode == Keys.Enter) { e.Handled = e.SuppressKeyPress = true; await SubmitAsync(); }
                else if (e.KeyCode == Keys.Escape) { e.Handled = e.SuppressKeyPress = true; Finish(); }
            };
        Size = new Size(S(440), S(272));
        Controls.AddRange(new Control[] { title, userLabel, _user, passLabel, _password, _status, _stop, _cancel });
    }

    /// <summary>Make the shortcut work on a lock screen / the gate. The box opens centred under the banner.</summary>
    public static void Attach(Form form)
    {
        SirenStopPanel? panel = null;
        var sounding = false;
        var tick = 0;
        void Remove()
        {
            if (panel is null) return;
            form.Controls.Remove(panel);
            panel.Dispose();
            panel = null;
        }
        var timer = new System.Windows.Forms.Timer { Interval = 100 };
        timer.Tick += (_, _) =>
        {
            if (form.IsDisposed) { timer.Dispose(); return; }
            if (tick++ % 10 == 0) sounding = Sounding();
            if (!sounding) { Remove(); return; }
            if (panel is not null || !ShortcutDown()) return;
            panel = new SirenStopPanel(form.DeviceDpi);
            panel.Done += Remove;
            panel.Location = new Point((form.ClientSize.Width - panel.Width) / 2, (int)(form.ClientSize.Height * 0.28));
            form.Controls.Add(panel);
            panel.BringToFront();
            panel.Start();
        };
        form.FormClosed += (_, _) => timer.Dispose();
        timer.Start();
    }

    public void Start()
    {
        FindForm()?.Activate();
        _user.Focus();
    }

    private void Finish()
    {
        if (!_busy && !IsDisposed) BeginInvoke(() => Done?.Invoke()); // not from inside our own key / click event
    }

    private async Task SubmitAsync()
    {
        if (_busy) return;
        var user = _user.Text.Trim();
        var password = _password.Text;
        if (user.Length == 0 || password.Length == 0)
        {
            _status.Text = "Type the administrator's user name and password.";
            return;
        }
        _busy = true;
        _stop.Enabled = false;
        _status.Text = "Checking.";
        DlpPipeClient.PipeCallResult r;
        try
        {
            // verifyServiceServer: the password goes only to the real service process. A normal user
            // may create a pipe with the same name to catch it.
            r = await DlpPipeClient.SendDetailedAsync(new { op = "StopSiren", user, password },
                connectTimeoutMs: 3_000, responseTimeoutMs: 15_000, verifyServiceServer: true);
        }
        catch (Exception ex)
        {
            r = new DlpPipeClient.PipeCallResult(false, false, "", ex.Message);
        }
        _busy = false;
        if (IsDisposed) return; // the siren ended meanwhile
        _stop.Enabled = true;
        _password.Clear();
        if (!r.Connected)
        {
            _status.Text = "The Alpha service could not be reached. Try again.";
            return;
        }
        var (ok, message) = Parse(r.Body);
        if (ok) { Finish(); return; }
        _status.Text = message.Length > 0 ? message : "No answer from the Alpha service. Try again.";
        _password.Focus();
    }

    private static (bool Ok, string Message) Parse(string body)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var root = doc.RootElement;
            return (root.TryGetProperty("ok", out var o) && o.ValueKind == System.Text.Json.JsonValueKind.True,
                root.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "");
        }
        catch { return (false, ""); }
    }

    private int S(int v) => (int)(v * _scale);

    private void Place(Control c, int x, int y, int w, int h)
    {
        c.Location = new Point(S(x), S(y));
        c.Size = new Size(S(w), S(h));
    }

    private Label MakeLabel(string text, int x, int y, int w, int h)
    {
        var l = new Label { Text = text, AutoSize = false };
        Place(l, x, y, w, h);
        return l;
    }

    private static void Style(Button b, string text, Color back)
    {
        b.Text = text;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderSize = 0;
        b.BackColor = back;
        b.ForeColor = Color.White;
        b.Cursor = Cursors.Hand;
    }
}

/// <summary>
/// The same shortcut on the normal desktop (tracker process): the box opens as a small window at the top
/// centre. While a lock screen is up that one answers the shortcut instead.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SirenStopService : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var sounding = SirenStopPanel.Sounding();
            for (var i = 0; sounding && i < 10 && !ct.IsCancellationRequested; i++)
            {
                if (SirenStopPanel.ShortcutDown() && !LockPriority.ScreenGuardWarningUp() && !LockPriority.FaceLockUp())
                {
                    await ShowAsync(ct).ConfigureAwait(false);
                    break;
                }
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
            }
            try { if (!sounding) await Task.Delay(1000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static Task ShowAsync(CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try { Application.Run(new Window(ct)); }
            catch { /* press the shortcut again */ }
            finally { done.TrySetResult(); }
        }) { IsBackground = true, Name = "siren-stop" };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        return done.Task;
    }

    private sealed class Window : Form
    {
        public Window(CancellationToken ct)
        {
            Text = "Stop siren";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            var panel = new SirenStopPanel(DeviceDpi) { Location = Point.Empty };
            Controls.Add(panel);
            ClientSize = panel.Size;
            var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + 24);
            panel.Done += Close;
            Shown += (_, _) => { BringToFront(); panel.Start(); };
            var timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += (_, _) =>
            {
                if (ct.IsCancellationRequested || !SirenStopPanel.Sounding()) Close();
            };
            FormClosed += (_, _) => timer.Dispose();
            timer.Start();
        }
    }
}
#endif
