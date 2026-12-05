#if FACE_WINFORMS_LOCKER
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace client.Services.ShiftNotice;

/// <summary>
/// One dedicated STA thread with a WinForms message loop that shows the shift cards. Created on
/// first use; cards are stacked at the bottom-right of the primary screen's working area, at most
/// <see cref="MaxVisible"/> at a time (the oldest closes). Every public call is posted to that
/// thread and returns at once.
/// </summary>
internal static class ShiftNoticeCardHost
{
    private const int MaxVisible = 3;
    private const int Margin = 12;
    private const int Gap = 8;

    private static readonly object Gate = new();
    private static WinForms.Control? _invoker;
    private static readonly List<ShiftNoticeCard> Open = new(); // UI thread only

    /// <summary>Show a card; returns a handle for <see cref="Update"/> / <see cref="Close"/>.</summary>
    public static object Show(string title, string message, int seconds)
    {
        var card = new CardHandle();
        Post(() =>
        {
            var form = new ShiftNoticeCard(title, message, seconds);
            card.Form = form;
            form.FormClosed += (_, _) =>
            {
                Open.Remove(form);
                Layout();
            };
            Open.Add(form);
            while (Open.Count > MaxVisible)
            {
                var oldest = Open[0];
                Open.RemoveAt(0);
                try { oldest.Close(); } catch { /* ignore */ }
            }
            Layout();
            form.Show();
        });
        return card;
    }

    public static void Update(object handle, string message)
    {
        if (handle is not CardHandle h) return;
        Post(() =>
        {
            if (h.Form is { IsDisposed: false } f) f.SetMessage(message);
        });
    }

    public static void Close(object handle)
    {
        if (handle is not CardHandle h) return;
        Post(() =>
        {
            if (h.Form is { IsDisposed: false } f) f.Close();
        });
    }

    private sealed class CardHandle
    {
        public ShiftNoticeCard? Form; // set on the UI thread before any later posted call runs
    }

    private static void Layout()
    {
        Drawing.Rectangle area;
        try { area = WinForms.Screen.PrimaryScreen?.WorkingArea ?? new Drawing.Rectangle(0, 0, 1280, 720); }
        catch { area = new Drawing.Rectangle(0, 0, 1280, 720); }
        var bottom = area.Bottom - Margin;
        // Newest at the bottom, older ones above it.
        for (var i = Open.Count - 1; i >= 0; i--)
        {
            var f = Open[i];
            if (f.IsDisposed) continue;
            var y = bottom - f.Height;
            f.Location = new Drawing.Point(area.Right - Margin - f.Width, y);
            bottom = y - Gap;
        }
    }

    private static void Post(Action action)
    {
        var invoker = EnsureThread();
        if (invoker == null) return;
        try
        {
            invoker.BeginInvoke(() =>
            {
                try { action(); }
                catch { /* a card is never worth a crash */ }
            });
        }
        catch { /* thread gone */ }
    }

    private static ManualResetEventSlim? _starting; // set while the UI thread is being created

    private static WinForms.Control? EnsureThread()
    {
        ManualResetEventSlim ready;
        lock (Gate)
        {
            if (_invoker is { IsDisposed: false, IsHandleCreated: true }) return _invoker;
            if (_starting != null)
            {
                ready = _starting; // a thread is already coming up: wait for that one
            }
            else
            {
                // Never disposed: the UI thread may signal it after the waiter gave up.
                ready = _starting = new ManualResetEventSlim(false);
                var thread = new Thread(() =>
                {
                    try
                    {
                        var invoker = new WinForms.Control();
                        _ = invoker.Handle; // force the window handle on this thread
                        lock (Gate)
                        {
                            _invoker = invoker; // kept even when it arrives after the wait timed out
                            _starting = null;
                        }
                        ready.Set();
                        WinForms.Application.Run(new WinForms.ApplicationContext());
                    }
                    catch
                    {
                        lock (Gate)
                        {
                            if (ReferenceEquals(_starting, ready)) _starting = null;
                        }
                        try { ready.Set(); } catch { /* ignore */ }
                    }
                })
                {
                    IsBackground = true,
                    Name = "ShiftNoticeCards",
                };
                thread.SetApartmentState(ApartmentState.STA);
                try { thread.Start(); }
                catch
                {
                    _starting = null;
                    return null;
                }
            }
        }
        ready.Wait(TimeSpan.FromSeconds(5));
        lock (Gate)
            return _invoker is { IsDisposed: false, IsHandleCreated: true } ? _invoker : null;
    }
}

/// <summary>Borderless dark card that never takes focus; click closes it.</summary>
internal sealed class ShiftNoticeCard : WinForms.Form
{
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private readonly WinForms.Label _message;
    private readonly WinForms.Timer? _timer;

    public ShiftNoticeCard(string title, string message, int seconds)
    {
        FormBorderStyle = WinForms.FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = WinForms.FormStartPosition.Manual;
        AutoScaleMode = WinForms.AutoScaleMode.None;
        Size = new Drawing.Size(360, 96);
        BackColor = Drawing.Color.FromArgb(32, 36, 44);
        Padding = new WinForms.Padding(0);

        var accent = new WinForms.Panel
        {
            Dock = WinForms.DockStyle.Left,
            Width = 5,
            BackColor = Drawing.Color.FromArgb(245, 166, 35),
        };
        var titleLabel = new WinForms.Label
        {
            Text = title,
            ForeColor = Drawing.Color.White,
            Font = new Drawing.Font("Segoe UI", 10.5f, Drawing.FontStyle.Bold),
            AutoSize = false,
            Location = new Drawing.Point(18, 10),
            Size = new Drawing.Size(330, 24),
            AutoEllipsis = true,
        };
        _message = new WinForms.Label
        {
            Text = message,
            ForeColor = Drawing.Color.FromArgb(214, 219, 228),
            Font = new Drawing.Font("Segoe UI", 9.5f, Drawing.FontStyle.Regular),
            AutoSize = false,
            Location = new Drawing.Point(18, 36),
            Size = new Drawing.Size(330, 52),
            AutoEllipsis = true,
        };
        Controls.Add(_message);
        Controls.Add(titleLabel);
        Controls.Add(accent);

        void CloseOnClick(object? s, EventArgs e) => Close();
        Click += CloseOnClick;
        titleLabel.Click += CloseOnClick;
        _message.Click += CloseOnClick;
        accent.Click += CloseOnClick;

        if (seconds > 0)
        {
            _timer = new WinForms.Timer { Interval = seconds * 1000 };
            _timer.Tick += (_, _) =>
            {
                _timer.Stop();
                Close();
            };
            _timer.Start();
        }
    }

    public void SetMessage(string message) => _message.Text = message;

    protected override bool ShowWithoutActivation => true;

    protected override WinForms.CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer?.Dispose();
        base.Dispose(disposing);
    }
}
#endif
