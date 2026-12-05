#if FACE_WINFORMS_LOCKER
using System.Drawing;
using System.Runtime.Versioning;
using System.Windows.Forms;
using OpenCvSharp;
// Fully qualify WinForms Application to avoid clash if Avalonia is referenced.

namespace client.Services.FaceVerify.WinForms;

/// <summary>
/// Soft-lock WinForms UI for --face-verify. Not Windows Lock Screen / Credential Provider.
/// Shows immediately; models and camera initialize on background workers.
/// </summary>
[SupportedOSPlatform("windows")]
public static class FaceVerifyLockerHost
{
    public static void Run()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new FaceVerifyLockerForm());
    }
}

[SupportedOSPlatform("windows")]
internal sealed class FaceVerifyLockerForm : Form
{
    private readonly Label _reasonTitle;
    private readonly Label _reasonDetail;
    private readonly Panel _reasonPanel;
    private readonly Label _title;
    private readonly Label _status;
    private readonly Label _downloadMeta;
    private readonly ProgressBar _downloadBar;
    private readonly Panel _downloadPanel;
    private readonly PictureBox _preview;
    private readonly PictureBox _reference;
    private readonly Label _refLabel;
    private FaceVerifyController? _controller;
    private Bitmap? _previewBitmap;
    private readonly LockScreenShield _shield;

    public FaceVerifyLockerForm()
    {
        Text = FacePaths.LockerWindowTitle;
        FormBorderStyle = FormBorderStyle.None;
        WindowState = FormWindowState.Maximized;
        TopMost = true;
        BackColor = Color.FromArgb(18, 18, 22);
        ShowInTaskbar = false;
        KeyPreview = true;
        // The ScreenGuard warning (phone / other person, admin unlock) outranks the face lock: while
        // it is up the face lock stays behind it instead of both fighting for the front (flicker).
        // Only while its window really runs: a crashed warning must not leave the PC uncovered.
        _shield = new LockScreenShield(this, yieldTo: LockPriority.ScreenGuardWarningUp);
        // Cover every monitor, hide the taskbar, block Win / Alt+Tab, stay above every window.
        Shown += (_, _) => _shield.Engage();
        FormClosed += (_, _) => _shield.Dispose();

        // Why this lock opened (more than one person, unknown person, away, camera off, sign-in…).
        _reasonTitle = new Label
        {
            Dock = DockStyle.Top,
            Height = 54,
            Text = "",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 22, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleCenter,
        };
        _reasonDetail = new Label
        {
            Dock = DockStyle.Fill,
            Text = "",
            ForeColor = Color.FromArgb(255, 232, 232),
            Font = new Font("Segoe UI", 13f),
            TextAlign = ContentAlignment.TopCenter,
            Padding = new Padding(80, 0, 80, 0),
        };
        _reasonPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 118,
            Visible = false,
            BackColor = Color.FromArgb(150, 14, 28),
            Padding = new Padding(0, 8, 0, 8),
        };
        _reasonPanel.Controls.Add(_reasonDetail);
        _reasonPanel.Controls.Add(_reasonTitle);

        _title = new Label
        {
            Dock = DockStyle.Top,
            Height = 56,
            Text = "alpha-ai-tracker-face-verification",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 16, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.FromArgb(28, 28, 36),
        };
        _status = new Label
        {
            Dock = DockStyle.Top,
            Height = 48,
            Text = "Preparing…",
            ForeColor = Color.Gainsboro,
            Font = new Font("Segoe UI", 12f),
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.FromArgb(22, 22, 28),
        };
        _downloadPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 56,
            BackColor = Color.FromArgb(22, 22, 28),
            Visible = false,
            Padding = new Padding(80, 8, 80, 8),
        };
        _downloadBar = new ProgressBar
        {
            Dock = DockStyle.Top,
            Height = 14,
            Style = ProgressBarStyle.Marquee,
            MarqueeAnimationSpeed = 30,
            Minimum = 0,
            Maximum = 1000,
        };
        _downloadMeta = new Label
        {
            Dock = DockStyle.Fill,
            Text = "",
            ForeColor = Color.Silver,
            Font = new Font("Segoe UI", 10f),
            TextAlign = ContentAlignment.MiddleCenter,
        };
        _downloadPanel.Controls.Add(_downloadMeta);
        _downloadPanel.Controls.Add(_downloadBar);
        _preview = new PictureBox
        {
            Dock = DockStyle.Fill,
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.Black,
        };
        _refLabel = new Label
        {
            Text = "Reference",
            ForeColor = Color.Silver,
            Font = new Font("Segoe UI", 9f),
            AutoSize = true,
            Visible = false,
        };
        _reference = new PictureBox
        {
            Size = new System.Drawing.Size(160, 160),
            SizeMode = PictureBoxSizeMode.Zoom,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.Black,
            Visible = false,
        };

        Controls.Add(_preview);
        Controls.Add(_downloadPanel);
        Controls.Add(_status);
        Controls.Add(_title);
        Controls.Add(_reasonPanel);
        Controls.Add(_refLabel);
        Controls.Add(_reference);

        Load += async (_, _) => await OnLoadedAsync();
        FormClosing += OnFormClosing;
        Deactivate += (_, _) =>
        {
            if (_controller is { AllowClose: false } && !_shield.Yielding)
            {
                BeginInvoke(() =>
                {
                    TopMost = true;
                    Activate();
                });
            }
        };
        Resize += (_, _) => LayoutOverlay();
    }

    private void LayoutOverlay()
    {
        _reference.Location = new System.Drawing.Point(ClientSize.Width - _reference.Width - 24, 120);
        _refLabel.Location = new System.Drawing.Point(_reference.Left, _reference.Top - 22);
    }

    private async Task OnLoadedAsync()
    {
        LayoutOverlay();
        _controller = new FaceVerifyController();
        _controller.Changed += () =>
        {
            if (IsDisposed) return;
            BeginInvoke(() =>
            {
                var reason = _controller?.ReasonTitle ?? "";
                _reasonPanel.Visible = reason.Length > 0;
                if (reason.Length > 0)
                {
                    _reasonTitle.Text = (_controller!.ReasonIsWarning ? "⚠  " : "") + reason;
                    _reasonDetail.Text = _controller.ReasonDetail;
                    _reasonPanel.BackColor = _controller.ReasonIsWarning
                        ? Color.FromArgb(150, 14, 28)
                        : Color.FromArgb(24, 70, 130);
                }
                _title.Text = _controller?.StatusTitle ?? Text;
                _status.Text = _controller?.StatusDetail ?? "";
                var showDl = _controller?.ShowDownloadProgress == true;
                _downloadPanel.Visible = showDl;
                if (showDl)
                {
                    if (_controller!.DownloadIndeterminate)
                    {
                        _downloadBar.Style = ProgressBarStyle.Marquee;
                    }
                    else
                    {
                        _downloadBar.Style = ProgressBarStyle.Continuous;
                        _downloadBar.Value = (int)Math.Clamp(_controller.DownloadFraction * 1000, 0, 1000);
                    }
                    _downloadMeta.Text = _controller.DownloadMeta ?? "";
                }
                var refPath = _controller?.ReferenceImagePath ?? "";
                if (!string.IsNullOrWhiteSpace(refPath) && File.Exists(refPath))
                {
                    try
                    {
                        _reference.Image?.Dispose();
                        _reference.Image = Image.FromFile(refPath);
                        _reference.Visible = true;
                        _refLabel.Visible = true;
                    }
                    catch { /* ignore */ }
                }
                else
                {
                    _reference.Visible = false;
                    _refLabel.Visible = false;
                }
                LayoutOverlay();
            });
        };
        // Smooth ~15 fps preview (independent of ORT match cadence).
        _controller.PreviewFrame += mat =>
        {
            if (IsDisposed)
            {
                mat.Dispose();
                return;
            }
            try
            {
                if (mat.Empty())
                {
                    mat.Dispose();
                    return;
                }
                var bmp = MatToBitmap(mat);
                BeginInvoke(() =>
                {
                    if (IsDisposed)
                    {
                        bmp.Dispose();
                        return;
                    }
                    _previewBitmap?.Dispose();
                    _previewBitmap = bmp;
                    _preview.Image = _previewBitmap;
                });
            }
            catch
            {
                /* ignore preview errors */
            }
            finally
            {
                mat.Dispose();
            }
        };
        // Match results no longer drive the PictureBox (PreviewBgr is usually null).
        _controller.FrameProcessed += result =>
        {
            result.PreviewBgr?.Dispose();
        };
        _controller.Completed += () =>
        {
            if (IsDisposed) return;
            BeginInvoke(() =>
            {
                _shield.Release(); // taskbar + other monitors back before the desktop shows
                TopMost = false;
                Close();
            });
        };

        await _controller.StartAsync();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_controller is { AllowClose: false })
        {
            e.Cancel = true;
            TopMost = true;
            return;
        }
        _controller?.Dispose();
        _controller = null;
        _previewBitmap?.Dispose();
        _reference.Image?.Dispose();
    }

    private static Bitmap MatToBitmap(Mat bgr)
    {
        Cv2.ImEncode(".bmp", bgr, out var bytes);
        using var ms = new MemoryStream(bytes);
        return new Bitmap(ms);
    }
}
#endif
