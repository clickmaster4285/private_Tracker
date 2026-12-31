#if FACE_WINFORMS_LOCKER
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.Versioning;
using client.Core;
using client.Services.ScreenGuard.WinForms;

namespace client.Services.FaceVerify.WinForms;

/// <summary>
/// <c>client.exe --lock-preview &lt;folder&gt; [width height]</c>: paints every lock screen (face lock,
/// Face Gate, ScreenGuard warning, extra-monitor cover) with its real texts into PNG files, so the
/// wording and layout can be reviewed without locking a PC. Nothing is locked and no camera is used.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class LockScreenPreview
{
    public static int Run(string folder, int width, int height)
    {
        Directory.CreateDirectory(folder);
        using var camera = FakeCamera();
        var n = 0;

        void Save(string name, Action<CiisLockView> fill, bool withCamera)
        {
            using var surface = new CiisLockSurface { Dock = System.Windows.Forms.DockStyle.None, Size = new Size(width, height) };
            var v = surface.View;
            v.CameraLabel = "Camera: Officer";
            fill(v);
            v.Camera = withCamera ? camera : null;
            using var bmp = new Bitmap(width, height);
            surface.DrawToBitmap(bmp, new Rectangle(0, 0, width, height));
            n++;
            bmp.Save(Path.Combine(folder, $"{n:00}-{name}.png"), ImageFormat.Png);
        }

        // ── Face lock: one screen per reason it opens, each with a different camera message ──
        var faceMessages = new (string Trigger, string Status, string Detail, bool Problem)[]
        {
            ("multiple_persons", "Look at the camera", "More than one person is in front of the camera. Only you may be in view. The screen unlocks once only your face is visible.", true),
            ("stranger", "Look at the camera", "Not matched (score 0.212). Keep looking.", true),
            ("away", "Look at the camera", "Sit 50 to 70 cm away and keep your face centered.", false),
            ("camera_off", "Look at the camera", "The camera is not available. Check that it is connected and switched on. The screen stays locked.", true),
            ("update", "Look at the camera", "Confirming your face: check 2 of 3 (score 0.874).", false),
            ("unlock", "Look at the camera", "Keep looking at the camera.", false),
            ("login", "Look at the camera", "Liveness check: slowly turn your head to your LEFT.", false),
            ("", "Look at the camera", "Too far. Please sit 50 to 70 cm from the camera.", true),
        };
        foreach (var m in faceMessages)
        {
            var (title, detail, warning) = FaceVerifyController.DescribeTrigger(m.Trigger);
            Save("face-lock-" + (m.Trigger.Length == 0 ? "default" : m.Trigger), v =>
            {
                v.BannerTitle = title;
                v.BannerDetail = detail;
                v.BannerWarning = warning;
                v.CameraBadge = m.Status;
                v.CameraBadgeRed = warning;
                v.CameraMessage = m.Detail;
                v.CameraMessageRed = m.Problem;
            }, withCamera: m.Trigger != "camera_off");
        }

        // ── Face lock without a camera picture: status in the middle of the screen ──
        var (baseTitle, baseDetail, _) = FaceVerifyController.DescribeTrigger("login");
        var states = new (string Name, string Title, string Detail, double? Progress)[]
        {
            ("preparing", "Preparing", "Starting the camera and face check.", null),
            ("camera-starting", "Look at the camera", "The camera is starting. The screen stays locked until your face is checked.", null),
            ("camera-missing", "Look at the camera", "The camera is not available. Check that it is connected and switched on. The screen stays locked.", null),
            ("no-shift", ShiftUnlockGate.NoShiftTitle, ShiftUnlockGate.NoShiftMessage, null),
            ("shift-not-loaded", ShiftUnlockGate.NoShiftTitle, "Your shift could not be loaded. " + ShiftUnlockGate.NoShiftMessage, null),
            ("outside-shift", "Outside your shift: PC locked", "Your shift starts tomorrow at 09:00 (in 14 h 25 min). This PC unlocks then.", null),
            ("no-face-data", "No local face data", "Meet HR to enroll, then keep this PC online once to sync.", null),
            ("face-data-sync", "Syncing face data", "Your face data is being downloaded to this PC. Please wait.", null),
            ("download", "Downloading face models", "Downloading the face recognition model: 84.2 / 166.0 MB · ~35s left", 0.5),
            ("antivirus-repair", "Repairing antivirus access", "Antivirus blocked the face engine. The tracker's own files are being restored.", null),
            ("starting-protection", "PC locked: starting protection", "Please wait: waiting for the security service and the network protection. The face check starts as soon as everything runs.", null),
            ("verified", "Verified", "Welcome. Score 0.912", null),
            ("restrictions-removed", "Restrictions removed", "An administrator removed the restrictions for you on this PC.", null),
        };
        foreach (var s in states)
            Save("face-lock-status-" + s.Name, v =>
            {
                v.BannerTitle = baseTitle;
                v.BannerDetail = baseDetail;
                v.BannerWarning = false;
                v.CameraBadge = s.Title;
                v.CameraBadgeRed = false;
                v.CenterTitle = s.Title;
                v.CenterBody = s.Detail;
                v.Progress = s.Progress;
            }, withCamera: false);

        // ── Extra monitor while the face lock is up ──
        Save("extra-monitor-cover", v =>
        {
            v.BannerTitle = "SCREEN LOCKED";
            v.BannerDetail = "This PC is locked for security. Look at the camera on the main screen to continue.";
            v.CenterTitle = "This screen is locked";
            v.CenterBody = "Face verification is running on the main screen.";
        }, withCamera: false);

        // ── Face Gate (Windows sign-in by face) ──
        void Gate(CiisLockView v)
        {
            v.BannerTitle = "CAU SECURE LOGIN";
            v.BannerDetail = "Your face opens your own Windows profile. Only employees assigned to this PC can sign in here.";
            v.BannerWarning = false;
            v.CameraBadge = "Face sign-in";
            v.CameraBadgeRed = false;
            v.Status = new[] { ("FACE SIGN-IN", "ACTIVE"), ("THIS PC", "PROTECTED"), ("AUTHORIZED", "EMPLOYEES ONLY") };
            v.InfoPrefix = "Only ";
            v.InfoHighlight = "employees assigned to this PC";
            v.InfoSuffix = " can sign in here.";
            v.CameraLabel = "Camera: " + Environment.MachineName;
            v.Hint = "One-time password: F2     Administrator: Ctrl + Shift + F12";
        }
        Save("gate-starting", v => { Gate(v); v.CenterTitle = "Starting the camera"; v.CenterBody = "Face sign-in is getting ready."; }, false);
        Save("gate-ready", v => { Gate(v); v.CameraMessage = "Ready. 3 employee(s) can sign in here."; }, true);
        var people = new Dictionary<string, string> { ["CIIS-0018"] = "Sohaib Mushtaq", ["CIIS-0017"] = "Muhammad Umer Farooq Khan", ["CIIS-0021"] = "Bilal Ahmed", ["CIIS-0022"] = "Talha Fayyaz", ["CIIS-0025"] = "Amir Khan" };
        void Roster(string name, int count, bool on, string day) => Save("gate-roster-" + name, v =>
        {
            Gate(v);
            v.CameraMessage = "Look at the camera.";
            FaceGateForm.FillRoster(v, people.Keys.Take(count).Select(id => new FaceGateForm.RosterRow(id, "Day Shift", on, "07:00 to 14:59", day)).ToList(), people);
        }, true);
        Roster("on-shift", 2, true, "today");
        Roster("many", 5, true, "today");
        Roster("next", 1, false, "tomorrow");
        Roster("none", 0, false, "today");
        Save("gate-hold-still", v => { Gate(v); v.CameraMessage = "Hold still while your face is verified."; }, true);
        Save("gate-not-recognised", v => { Gate(v); v.CameraMessage = "Face not recognised."; v.CameraMessageRed = true; }, true);
        Save("gate-welcome", v =>
        {
            Gate(v);
            v.BannerTitle = "WELCOME, AMIR KHAN";
            v.BannerDetail = "Your profile is opening. Please wait.";
            v.CameraLabel = "Camera: Amir Khan";
            v.CameraMessage = "Welcome, Amir Khan. Your profile is opening.";
        }, true);
        foreach (var (name, message) in new[]
                 {
                     ("gate-refused-pc-in-use", "This PC is in use by Bilal Ahmed until 14:00."),
                     ("gate-refused-outside-shift", "Your shift starts tomorrow at 09:00."),
                     ("gate-refused-no-shift", "No shift is assigned to you. Go to HR and update your shift."),
                 })
            Save(name, v =>
            {
                Gate(v);
                v.BannerTitle = "NOT NOW, AMIR KHAN";
                v.BannerDetail = message;
                v.BannerWarning = true;
                v.CameraBadgeRed = true;
                v.CameraMessage = message;
                v.CameraMessageRed = true;
            }, true);
        Save("gate-service-not-running", v =>
        {
            Gate(v);
            v.CameraMessage = "Recognised Amir Khan, but the Alpha service is not running, so no profile can open. Administrator: Ctrl + Shift + F12.";
        }, true);
        Save("gate-admin-sign-out", v =>
        {
            Gate(v);
            v.CameraMessage = "The Alpha service is not running. Press and HOLD the Shift key now. Signing out in 8 s. Keep holding Shift until the Windows sign-in appears.";
        }, true);
        Save("gate-downloading", v =>
        {
            Gate(v);
            v.CenterTitle = "Please wait";
            v.CenterBody = "Getting this PC ready: face data is downloading. Please wait.";
        }, false);

        // ── ScreenGuard warning (administrator unlock) ──
        foreach (var reason in new[] { "capture", "multiple_persons", "unknown_person", "camera_blocked", "wristwatch", "earbuds", "usb" })
        {
            var (title, why, badge) = ScreenGuardLockHost.DescribeReason(reason);
            Save("screenguard-" + reason, v =>
            {
                v.BannerTitle = title;
                v.BannerDetail = "This PC is locked by security policy. Your administrator has been notified.";
                v.BannerWarning = true;
                v.Pulse = 0.6;
                v.CameraBadge = badge;
                v.CenterTitle = "PC LOCKED";
                v.CenterBody = why;
                v.CenterAccent = "Only an administrator can unlock this PC.";
                v.CenterFooter = $"Locked at {DateTime.Now:HH:mm:ss}  ·  {DateTime.Now:dd MMM yyyy}";
                v.Status = new[] { ("AI SURVEILLANCE", "ACTIVE"), ("SCREEN LOCKED", "FOR SECURITY"), ("ADMINISTRATOR", "UNLOCK REQUIRED") };
            }, withCamera: false);
        }
        // ── ScreenGuard lock with no network: the phone-code box ──
        foreach (var (name, online, wait) in new[] { ("offline", false, 0), ("offline-connection-back", true, 0), ("offline-too-many", false, 240) })
        {
            using var surface = new CiisLockSurface { Dock = System.Windows.Forms.DockStyle.None, Size = new Size(width, height) };
            var v = surface.View;
            var (title, why, badge) = ScreenGuardLockHost.DescribeReason("usb");
            v.BannerTitle = title;
            v.BannerDetail = "This PC is locked by security policy. Your administrator has been notified.";
            v.BannerWarning = true;
            v.CameraBadge = badge;
            v.CameraLabel = "Camera: Officer";
            v.CenterTitle = "PC LOCKED";
            v.CenterBody = why;
            v.CenterAccent = "Only an administrator can unlock this PC.";
            v.CenterFooter = $"Locked at {DateTime.Now:HH:mm:ss}  ·  {DateTime.Now:dd MMM yyyy}";
            v.Status = new[] { ("AI SURVEILLANCE", "ACTIVE"), ("SCREEN LOCKED", "FOR SECURITY"), ("ADMINISTRATOR", "UNLOCK REQUIRED") };
            var at = client.Services.ScreenGuard.WinForms.OfflineUnlockPanel.PlaceOn(new Size(width, height));
            using var box = new client.Services.ScreenGuard.WinForms.OfflineUnlockPanel(at.Size) { Location = at.Location };
            box.Apply(new client.Services.ScreenGuard.WinForms.OfflineUnlockPanel.Status(true, online, "The network cable of this PC is not connected.", "4827-1953", wait));
            using var host = new System.Windows.Forms.Form
            {
                FormBorderStyle = System.Windows.Forms.FormBorderStyle.None, ShowInTaskbar = false,
                StartPosition = System.Windows.Forms.FormStartPosition.Manual, Location = new Point(-9000, -9000), ClientSize = new Size(width, height),
            };
            host.Controls.Add(surface);
            host.Controls.Add(box);
            box.BringToFront();
            host.Show();
            host.Update();
            // A window draws its controls back to front in the wrong order: draw the two layers ourselves.
            using var bmp = new Bitmap(width, height);
            surface.DrawToBitmap(bmp, new Rectangle(0, 0, width, height));
            using var boxBmp = new Bitmap(at.Width, at.Height);
            box.DrawToBitmap(boxBmp, new Rectangle(0, 0, at.Width, at.Height));
            using (var g = Graphics.FromImage(bmp)) g.DrawImageUnscaled(boxBmp, at.Location);
            n++;
            bmp.Save(Path.Combine(folder, $"{n:00}-screenguard-{name}.png"), ImageFormat.Png);
        }
        // ── Ctrl + Shift + F11 while the siren sounds ──
        using (var siren = new SirenStopPanel(96))
        using (var bmp = new Bitmap(siren.Width, siren.Height))
        {
            // Text boxes paint only on a shown window: show it off-screen.
            using var host = new System.Windows.Forms.Form
            {
                FormBorderStyle = System.Windows.Forms.FormBorderStyle.None, ShowInTaskbar = false,
                StartPosition = System.Windows.Forms.FormStartPosition.Manual, Location = new Point(-5000, -5000), ClientSize = siren.Size,
            };
            host.Controls.Add(siren);
            host.Show();
            host.Update();
            siren.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
            n++;
            bmp.Save(Path.Combine(folder, $"{n:00}-siren-stop-box.png"), ImageFormat.Png);
        }
        return n;
    }

    /// <summary>Stand-in for the live camera picture (plain backdrop with a head-and-shoulders outline).</summary>
    private static Bitmap FakeCamera()
    {
        var bmp = new Bitmap(1280, 720);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var bg = new LinearGradientBrush(new Rectangle(0, 0, 1280, 720), Color.FromArgb(92, 104, 118), Color.FromArgb(46, 54, 64), LinearGradientMode.Vertical))
            g.FillRectangle(bg, 0, 0, 1280, 720);
        using var person = new SolidBrush(Color.FromArgb(150, 160, 172));
        g.FillEllipse(person, 540, 150, 200, 240);
        g.FillPie(person, 390, 400, 500, 640, 180, 180);
        return bmp;
    }
}
#endif
