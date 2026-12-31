#if FACE_WINFORMS_LOCKER
using System.Drawing;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Windows.Forms;

namespace client.Services.ScreenGuard.WinForms;

/// <summary>
/// "No connection to the server" box on the ScreenGuard lock screen. It appears as soon as the Alpha
/// service says the server cannot be reached, shows the request code to read to the administrator by
/// phone, and takes the 6-digit answer. The service checks the answer (it holds this PC's secret); on
/// yes the lock opens exactly as after an unlock from the web. Once shown it stays until the lock ends.
/// A control inside the lock window, never a window of its own (it would lose the front to the lock).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class OfflineUnlockPanel : Panel
{
    private readonly Label _title = new();
    private readonly Label _cause = new();
    private readonly Label _ask = new();
    private readonly Label _code = new();
    private readonly Label _answerLabel = new();
    private readonly TextBox _answer = new();
    private readonly Button _unlock = new();
    private readonly Label _status = new();
    private bool _busy;

    /// <summary>The lock this box belongs to (alert id).</summary>
    internal string EventId = "";

    /// <summary>The service accepted the answer.</summary>
    public event Action? Unlocked;

    public OfflineUnlockPanel(Size size)
    {
        Size = size;
        BackColor = Color.FromArgb(14, 32, 66);
        ForeColor = Color.White;
        BorderStyle = BorderStyle.FixedSingle;
        var f = size.Height / 162f; // drawn for 1123 x 162, scaled with the screen
        Font Px(float px, FontStyle style = FontStyle.Regular) => new("Segoe UI", Math.Max(9f, px * f), style, GraphicsUnit.Pixel);
        void Place(Control c, float x, float y, float w, float h)
        {
            c.Location = new Point((int)(x * f), (int)(y * f));
            c.Size = new Size((int)(w * f), (int)(h * f));
        }
        Label Make(Label l, string text, Font font, Color color, float x, float y, float w, float h)
        {
            l.Text = text; l.Font = font; l.ForeColor = color; l.AutoSize = false; l.BackColor = Color.Transparent;
            Place(l, x, y, w, h);
            return l;
        }
        var total = size.Width / f;
        var right = total * 0.56f;
        Make(_title, "NO CONNECTION TO THE SERVER", Px(20, FontStyle.Bold), Color.FromArgb(255, 204, 64), 22, 8, right - 30, 30);
        Make(_cause, "", Px(14), Color.FromArgb(190, 205, 230), 22, 38, right - 30, 22);
        Make(_ask, "Phone your administrator and read this code:", Px(16), Color.White, 22, 64, right - 30, 26);
        Make(_code, "", Px(46, FontStyle.Bold), Color.White, 18, 88, right - 30, 64);
        Make(_answerLabel, "Then type the 6-digit answer here:", Px(16), Color.White, right, 10, total - right - 20, 26);
        _answer.Font = Px(30, FontStyle.Bold);
        _answer.MaxLength = 7;
        _answer.TextAlign = HorizontalAlignment.Center;
        _answer.BorderStyle = BorderStyle.FixedSingle;
        Place(_answer, right, 42, 220, 50);
        _unlock.Text = "Unlock";
        _unlock.Font = Px(18, FontStyle.Bold);
        _unlock.FlatStyle = FlatStyle.Flat;
        _unlock.FlatAppearance.BorderSize = 0;
        _unlock.BackColor = Color.FromArgb(22, 140, 84);
        _unlock.ForeColor = Color.White;
        _unlock.Cursor = Cursors.Hand;
        Place(_unlock, right + 234, 42, total - right - 234 - 22, 50);
        Make(_status, "", Px(14), Color.FromArgb(255, 170, 140), right, 100, total - right - 20, 54);
        _unlock.Click += async (_, _) => await SubmitAsync();
        _answer.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.Handled = e.SuppressKeyPress = true;
            await SubmitAsync();
        };
        // Digits only (and the space people type between the two halves).
        _answer.KeyPress += (_, e) => { if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar) && e.KeyChar != ' ') e.Handled = true; };
        Controls.AddRange(new Control[] { _title, _cause, _ask, _code, _answerLabel, _answer, _unlock, _status });
    }

    /// <summary>What the service said (see OfflineUnlock.StatusJson).</summary>
    internal sealed record Status(bool Ok, bool Online, string Cause, string Code, int WaitSec);

    internal static Status? Parse(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            string S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            bool B(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
            int I(string n) => r.TryGetProperty(n, out var v) && v.TryGetInt32(out var i) ? i : 0;
            return new Status(B("ok"), B("online"), S("cause"), S("code"), I("waitSec"));
        }
        catch { return null; }
    }

    public void Apply(Status s)
    {
        _title.Text = s.Online ? "CONNECTION IS BACK" : "NO CONNECTION TO THE SERVER";
        _title.ForeColor = s.Online ? Color.FromArgb(120, 230, 160) : Color.FromArgb(255, 204, 64);
        _cause.Text = s.Online ? "Your administrator can now unlock this PC from the office. The code still works." : s.Cause;
        _code.Text = s.Code;
        if (_busy) return;
        if (s.WaitSec > 0)
        {
            _unlock.Enabled = false;
            _status.Text = $"Too many wrong codes. Wait {Math.Max(1, (s.WaitSec + 59) / 60)} minute(s).";
        }
        else if (!_unlock.Enabled)
        {
            _unlock.Enabled = true;
            _status.Text = "";
        }
    }

    private async Task SubmitAsync()
    {
        if (_busy || !_unlock.Enabled) return;
        var answer = new string(_answer.Text.Where(char.IsDigit).ToArray());
        if (answer.Length != 6)
        {
            _status.Text = "Type the 6 digits your administrator gave you.";
            return;
        }
        _busy = true;
        _unlock.Enabled = false;
        _status.Text = "Checking.";
        DlpPipeClient.PipeCallResult r;
        try
        {
            // verifyServiceServer: only the real service may say "yes". A user program can open a pipe
            // with the same name and would answer yes to anything.
            r = await DlpPipeClient.SendDetailedAsync(new { op = "OfflineUnlock", action = "verify", eventId = EventId, answer },
                connectTimeoutMs: 3_000, responseTimeoutMs: 10_000, verifyServiceServer: true);
        }
        catch (Exception ex)
        {
            r = new DlpPipeClient.PipeCallResult(false, false, "", ex.Message);
        }
        _busy = false;
        if (IsDisposed) return;
        _unlock.Enabled = true;
        _answer.Clear();
        if (!r.Connected)
        {
            _status.Text = "The Alpha service could not be reached. Try again.";
            return;
        }
        var ok = false;
        var message = "";
        try
        {
            using var doc = JsonDocument.Parse(r.Body);
            ok = doc.RootElement.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
            message = doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        }
        catch { /* message stays empty */ }
        if (ok) { Unlocked?.Invoke(); return; }
        _status.Text = message.Length > 0 ? message : "No answer from the Alpha service. Try again.";
        _answer.Focus();
    }

    /// <summary>Where the box sits on the lock screen: the free lower part of the centre box.</summary>
    internal static Rectangle PlaceOn(Size screen) => new(
        (int)(screen.Width * 0.2075), (int)(screen.Height * 0.655), (int)(screen.Width * 0.585), (int)(screen.Height * 0.15));

    /// <summary>
    /// Watch the connection from the lock window: ask the service every 3 s (first after 0.3 s) and
    /// show the box the moment the server is not reachable.
    /// </summary>
    public static void Attach(Form form)
    {
        OfflineUnlockPanel? panel = null;
        var asking = false;
        void Remove()
        {
            if (panel is null) return;
            if (!form.IsDisposed) form.Controls.Remove(panel);
            panel.Dispose();
            panel = null;
        }
        var timer = new System.Windows.Forms.Timer { Interval = 300 };
        timer.Tick += async (_, _) =>
        {
            timer.Interval = 3000;
            if (form.IsDisposed) { timer.Dispose(); return; }
            var state = ScreenGuardLock.IsLocked ? ScreenGuardLock.Read() : null;
            if (state is null || string.IsNullOrEmpty(state.EventId)) { Remove(); return; }
            if (asking) return;
            asking = true;
            Status? s = null;
            try
            {
                var r = await DlpPipeClient.SendDetailedAsync(new { op = "OfflineUnlock", action = "status", eventId = state.EventId },
                    connectTimeoutMs: 1_500, responseTimeoutMs: 6_000, verifyServiceServer: true);
                if (r.Connected) s = Parse(r.Body);
            }
            catch { /* service not reachable: no box */ }
            finally { asking = false; }
            if (form.IsDisposed || s is null || !s.Ok || s.Code.Length == 0) return;
            if (panel is not null && panel.Parent is null) Remove(); // the window was rebuilt
            if (panel is null)
            {
                if (s.Online) return; // connected: the administrator unlocks from the web
                var at = PlaceOn(form.ClientSize);
                panel = new OfflineUnlockPanel(at.Size) { Location = at.Location };
                panel.Unlocked += () =>
                {
                    // Same hand-over as an unlock from the web: green message, then the window closes.
                    ScreenGuardLock.WriteUnlockMessage(new ScreenGuardUnlockMessage { UnlockedAt = DateTimeOffset.UtcNow });
                    ScreenGuardLock.Clear();
                    form.BeginInvoke(Remove);
                };
                form.Controls.Add(panel);
                panel.BringToFront();
            }
            panel.EventId = state.EventId;
            panel.Apply(s);
        };
        form.FormClosed += (_, _) => timer.Dispose();
        timer.Start();
    }
}
#endif
