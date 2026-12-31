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
    private readonly CiisLockSurface _surface;
    private Image? _referenceImage;
    private string _referencePath = "";
    private FaceVerifyController? _controller;
    private Bitmap? _previewBitmap;
    private readonly LockScreenShield _shield;

    public FaceVerifyLockerForm()
    {
        Text = FacePaths.LockerWindowTitle;
        FormBorderStyle = FormBorderStyle.None;
        WindowState = FormWindowState.Maximized;
        TopMost = true;
        BackColor = Color.FromArgb(4, 14, 34);
        ShowInTaskbar = false;
        KeyPreview = true;
        // The ScreenGuard warning (phone / other person, admin unlock) outranks the face lock: while
        // it is up the face lock stays behind it instead of both fighting for the front (flicker).
        // Only while its window really runs: a crashed warning must not leave the PC uncovered.
        _shield = new LockScreenShield(this, yieldTo: LockPriority.ScreenGuardWarningUp);
        // Cover every monitor, hide the taskbar, block Win / Alt+Tab, stay above every window.
        Shown += (_, _) => _shield.Engage();
        FormClosed += (_, _) => _shield.Dispose();

        // CIIS / Alpha Monitoring design: one painted surface, full screen, no gaps.
        _surface = new CiisLockSurface();
        _surface.View.BannerTitle = "FACE CHECK REQUIRED";
        _surface.View.BannerDetail = "Look at the camera to confirm it is you.";
        _surface.View.BannerWarning = false;
        _surface.View.CameraBadge = "Preparing";
        _surface.View.CameraBadgeRed = false;
        // The face lock runs inside a signed-in Windows session: label the camera with that user.
        _surface.View.CameraLabel = "Camera: " + Environment.UserName;
        _surface.View.CenterTitle = "Preparing";
        _surface.View.CenterBody = "Starting the camera and face check.";
        Controls.Add(_surface);
        SirenStopPanel.Attach(this);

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
    }

    private async Task OnLoadedAsync()
    {
        _controller = new FaceVerifyController();
        _controller.Changed += () =>
        {
            if (IsDisposed) return;
            BeginInvoke(() =>
            {
                if (_controller is not { } c) return;
                var v = _surface.View;
                var reason = c.ReasonTitle ?? "";
                if (reason.Length > 0)
                {
                    v.BannerTitle = reason;
                    v.BannerDetail = c.ReasonDetail ?? "";
                    v.BannerWarning = c.ReasonIsWarning;
                }
                else
                {
                    v.BannerTitle = (c.StatusTitle ?? "FACE CHECK").ToUpperInvariant();
                    v.BannerDetail = c.StatusDetail ?? "";
                    v.BannerWarning = false;
                }
                v.CameraBadge = c.StatusTitle ?? "";
                v.CameraBadgeRed = c.ReasonIsWarning;
                v.CenterTitle = c.StatusTitle ?? "";
                v.CenterBody = c.StatusDetail ?? "";
                v.CameraMessage = c.StatusDetail ?? "";
                v.CameraMessageRed = c.StatusIsProblem;
                v.Progress = c.ShowDownloadProgress
                    ? (c.DownloadIndeterminate ? -1 : Math.Clamp(c.DownloadFraction, 0, 1))
                    : null;
                if (c.ShowDownloadProgress && !string.IsNullOrWhiteSpace(c.DownloadMeta))
                {
                    v.CameraMessage = c.DownloadMeta;
                    v.CameraMessageRed = false;
                }
                var refPath = c.ReferenceImagePath ?? "";
                if (refPath != _referencePath)
                {
                    _referencePath = refPath;
                    _referenceImage?.Dispose();
                    _referenceImage = null;
                    if (!string.IsNullOrWhiteSpace(refPath) && File.Exists(refPath))
                    {
                        try
                        {
                            using var img = Image.FromFile(refPath);
                            _referenceImage = new Bitmap(img); // do not keep the file open
                        }
                        catch { /* ignore */ }
                    }
                    v.Reference = _referenceImage;
                }
                _surface.Invalidate();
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
                    var old = _previewBitmap;
                    _previewBitmap = bmp;
                    _surface.View.Camera = _previewBitmap;
                    old?.Dispose();
                    _surface.InvalidateCamera();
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
        _surface.View.Camera = null;
        _surface.View.Reference = null;
        _previewBitmap?.Dispose();
        _referenceImage?.Dispose();
    }

    private static Bitmap MatToBitmap(Mat bgr)
    {
        Cv2.ImEncode(".bmp", bgr, out var bytes);
        using var ms = new MemoryStream(bytes);
        return new Bitmap(ms);
    }
}
#endif
