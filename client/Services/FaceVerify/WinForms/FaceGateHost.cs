#if FACE_WINFORMS_LOCKER
using System.Drawing;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Windows.Forms;
using OpenCvSharp;

// Fully qualify WinForms Application to avoid clash if Avalonia is referenced.
using WinApplication = System.Windows.Forms.Application;

namespace client.Services.FaceVerify.WinForms;

/// <summary>
/// Face Gate screen (client.exe --face-gate). The ONLY program of the hidden AlphaGate
/// Windows account (its shell). Recognises which employee assigned to this PC is at the
/// camera and asks the DLP service to open that employee's Windows profile. Ctrl+Shift+F12
/// asks for the normal Windows sign-in (admin / IT).
///
/// Data written by the service (SYSTEM): %ProgramData%\AlphaAITracker\gate\faces.json and
/// gate\face\models\*.onnx (FacePaths root is pointed there by Program.cs).
/// </summary>
[SupportedOSPlatform("windows")]
public static class FaceGateHost
{
    public static void Run()
    {
        StartLog();
        // One gate per session: Windows starts it as the account's shell and the service starts it
        // when it is missing. Two copies fight over the webcam ("Could not open webcam" loop).
        using var single = new Mutex(true, @"Local\AlphaAITracker-FaceGate", out var first);
        if (!first)
        {
            Console.Error.WriteLine("[gate] another gate screen already runs in this session, exiting");
            return;
        }
        Console.Error.WriteLine($"[gate] start pid={Environment.ProcessId} session={System.Diagnostics.Process.GetCurrentProcess().SessionId} user={Environment.UserName}");
        WinApplication.EnableVisualStyles();
        WinApplication.SetCompatibleTextRenderingDefault(false);
        WinApplication.Run(new FaceGateForm());
        Console.Error.WriteLine("[gate] screen closed, process exits");
    }

    /// <summary>
    /// The gate has no console: everything it writes to stdout / stderr goes to
    /// %LOCALAPPDATA%\AlphaAITracker\gate.log of the gate account (timestamped, kept under 1 MB),
    /// which the remote diagnostics collect.
    /// </summary>
    private static void StartLog()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlphaAITracker");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "gate.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000)
                File.Move(path, path + ".old", overwrite: true);
            var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var w = new GateLogWriter(new StreamWriter(fs) { AutoFlush = true });
            Console.SetError(w);
            Console.SetOut(w);
        }
        catch { /* no log: the gate still runs */ }
    }

    private sealed class GateLogWriter(StreamWriter inner) : TextWriter
    {
        private readonly object _lock = new();
        public override System.Text.Encoding Encoding => inner.Encoding;
        public override void Write(char value) { lock (_lock) inner.Write(value); }
        public override void Write(string? value) { lock (_lock) inner.Write(value); }
        public override void WriteLine(string? value)
        {
            lock (_lock) inner.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {value}");
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class FaceGateForm : Form
{
    private sealed record GateFile(List<GateEmployee>? Employees);
    private sealed record GateEmployee(string EmployeeId, string Name, string WindowsUser, List<GateTemplate>? Templates);
    private sealed record GateTemplate(string? PoseId, float[]? Vector);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private const double GateThreshold = 0.6;
    private const double GateMargin = 0.1;

    private const string SignInTitle = "CAU SECURE LOGIN";
    private const string SignInDetail = "Your face opens your own Windows profile. Only employees assigned to this PC can sign in here.";
    private readonly CiisLockSurface _surface;
    private Bitmap? _frame;
    private readonly string _facesPath;
    private DateTime _facesStamp;
    private Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private FaceRecognitionEngine? _engine;
    private volatile bool _stop;
    private bool _allowClose;

    public FaceGateForm()
    {
        _facesPath = Path.Combine(Path.GetDirectoryName(FacePaths.RootDirectory)!, "faces.json");

        Text = "Alpha AI Tracker";
        FormBorderStyle = FormBorderStyle.None;
        WindowState = FormWindowState.Maximized;
        TopMost = true;
        ShowInTaskbar = false;
        KeyPreview = true;
        BackColor = Color.FromArgb(4, 14, 34);
        ForeColor = Color.White;

        // Same CIIS / Alpha Monitoring design as the face lock and the ScreenGuard warning.
        _surface = new CiisLockSurface();
        var v = _surface.View;
        v.BannerTitle = SignInTitle;
        v.BannerDetail = SignInDetail;
        v.BannerWarning = false;
        v.CameraBadge = "Face sign-in";
        v.CameraBadgeRed = false;
        v.CenterTitle = "Starting the camera";
        v.CenterBody = "Face sign-in is getting ready.";
        v.Status = new[]
        {
            ("FACE SIGN-IN", "ACTIVE"),
            ("THIS PC", "PROTECTED"),
            ("AUTHORIZED", "EMPLOYEES ONLY"),
        };
        v.InfoPrefix = "Only ";
        v.InfoHighlight = "employees assigned to this PC";
        v.InfoSuffix = " can sign in here.";
        // Nobody signed in yet: the camera label shows this PC's name.
        v.CameraLabel = "Camera: " + Environment.MachineName;
        v.CameraMessage = "The camera is starting.";
        v.Hint = "One-time password: F2     Administrator: Ctrl + Shift + F12";
        Controls.Add(_surface);

        KeyDown += OnKeyDown;
        Shown += (_, _) => new Thread(Loop) { IsBackground = true, Name = "face-gate" }.Start();
        Shown += (_, _) => new Thread(RosterLoop) { IsBackground = true, Name = "gate-roster" }.Start();
        SirenStopPanel.Attach(this);
    }

    private sealed record RosterReply(bool Ok, List<RosterRow>? Employees);
    internal sealed record RosterRow(string EmployeeId, string Shift, bool OnNow, string Time, string Day);

    /// <summary>"On shift now" panel, refreshed every 10 s from the service (its own shift store, so offline too).</summary>
    private void RosterLoop()
    {
        while (!_stop)
        {
            try
            {
                var (ok, body) = DlpPipeClient.SendAsync(new { op = "GateRoster" },
                    connectTimeoutMs: 3_000, responseTimeoutMs: 5_000).GetAwaiter().GetResult();
                if (ok && JsonSerializer.Deserialize<RosterReply>(body, Json) is { Ok: true } reply)
                {
                    var rows = reply.Employees ?? new List<RosterRow>();
                    BeginInvokeSafe(() =>
                    {
                        FillRoster(_surface.View, rows, _names);
                        _surface.Invalidate();
                    });
                }
            }
            catch (Exception ex) { Console.Error.WriteLine("[gate] shift list: " + ex.Message); }
            for (var i = 0; i < 20 && !_stop; i++) Thread.Sleep(500);
        }
    }

    internal static void FillRoster(CiisLockView v, IReadOnlyList<RosterRow> rows, IReadOnlyDictionary<string, string> names)
    {
        v.RosterTitle = rows.Count == 0 || rows[0].OnNow ? "ON SHIFT NOW" : "NEXT SHIFT";
        v.RosterEmpty = "No shift is planned for the employees of this PC.";
        v.Roster = rows.Select(r => (
            names.TryGetValue(r.EmployeeId, out var n) ? n : r.EmployeeId,
            r.Shift.Length > 0 ? $"{r.EmployeeId}  •  {r.Shift}" : r.EmployeeId,
            r.OnNow || r.Day == "today" ? r.Time : char.ToUpperInvariant(r.Day[0]) + r.Day[1..] + ", " + r.Time)).ToList();
    }

    // The gate is the session's shell: it must not be closed by the user (Alt+F4 etc.).
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            return;
        }
        _stop = true;
        base.OnFormClosing(e);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool ExitWindowsEx(uint flags, uint reason);

    /// <summary>Sign the gate session out (EWX_LOGOFF | EWX_FORCE).</summary>
    private static void SignOutThisSession() => ExitWindowsEx(0x0 | 0x4, 0x80000000);

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Control && e.Shift && e.KeyCode == Keys.F12)
        {
            e.Handled = true;
            SetStatus("Opening the administrator sign-in.");
            _ = Task.Run(async () =>
            {
                var r = await DlpPipeClient.SendDetailedAsync(new { op = "GateAdmin" },
                    connectTimeoutMs: 3_000, responseTimeoutMs: 10_000);
                if (r.Connected && !r.TimedOut && r.Body.Contains("\"ok\":true")) return;
                if (!r.Connected)
                {
                    // The Alpha service is not running, so it cannot switch Windows to the normal
                    // sign-in. Never leave the PC with no way in: sign this gate session out; with
                    // Shift held Windows skips the automatic gate sign-in and shows the sign-in screen.
                    for (var i = 8; i > 0; i--)
                    {
                        SetStatus($"The Alpha service is not running. Press and HOLD the Shift key now. Signing out in {i} s. Keep holding Shift until the Windows sign-in appears.");
                        await Task.Delay(1000);
                    }
                    SignOutThisSession();
                    return;
                }
                SetStatus("The administrator sign-in could not be opened. Please try again.");
            });
        }
        else if (e.KeyCode == Keys.F2 && !e.Control && !e.Alt)
        {
            // No working camera / face not enrolled: user name + a one-time password that the
            // administrator created on the web for this employee on this PC.
            e.Handled = true;
            ShowPasswordDialog();
        }
        else if (e.Alt && e.KeyCode == Keys.F4)
        {
            e.Handled = true;
        }
    }

    private bool _passwordDialogOpen;

    private void ShowPasswordDialog()
    {
        if (_passwordDialogOpen || _stop) return;
        _passwordDialogOpen = true;
        try
        {
            using var dlg = new GatePasswordDialog();
            dlg.ShowDialog(this);
            if (!dlg.Accepted) return;
            _stop = true; // the service signs this gate session out in a moment
            SetBanner("WELCOME", "Your profile is opening. Please wait.", warning: false);
            SetStatus("Password accepted. Your profile is opening.");
        }
        finally
        {
            _passwordDialogOpen = false;
        }
    }

    /// <summary>
    /// F2 on the gate screen: user name + one-time password. The password is checked by the
    /// server (through the Alpha service), works once and ends after 5 wrong tries.
    /// </summary>
    private sealed class GatePasswordDialog : Form
    {
        private readonly TextBox _user = new();
        private readonly TextBox _password = new();
        private readonly Label _status = new();
        private readonly Button _signIn = new();
        private readonly Button _cancel = new();
        private readonly System.Windows.Forms.Timer _idle = new() { Interval = 1000 };
        private DateTime _lastInput = DateTime.UtcNow;
        private bool _busy;

        /// <summary>True when the service accepted the password and is opening the profile.</summary>
        public bool Accepted { get; private set; }

        public GatePasswordDialog()
        {
            Text = "Sign in with a one-time password";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 11f);
            BackColor = Color.FromArgb(10, 26, 56);
            ForeColor = Color.White;
            ClientSize = new System.Drawing.Size(520, 330);
            Padding = new Padding(24);

            var info = new Label
            {
                Text = "Ask your administrator for a one-time password. It works once and only for a few minutes.",
                Location = new System.Drawing.Point(24, 20),
                Size = new System.Drawing.Size(472, 48),
                ForeColor = Color.FromArgb(190, 205, 230),
            };
            var userLabel = new Label { Text = "User name", Location = new System.Drawing.Point(24, 78), AutoSize = true };
            _user.Location = new System.Drawing.Point(24, 104);
            _user.Size = new System.Drawing.Size(472, 30);
            _user.MaxLength = 100;
            var passLabel = new Label { Text = "One-time password (8 digits)", Location = new System.Drawing.Point(24, 146), AutoSize = true };
            _password.Location = new System.Drawing.Point(24, 172);
            _password.Size = new System.Drawing.Size(472, 30);
            _password.MaxLength = 12;
            _password.UseSystemPasswordChar = true;

            _status.Location = new System.Drawing.Point(24, 212);
            _status.Size = new System.Drawing.Size(472, 52);
            _status.ForeColor = Color.FromArgb(255, 150, 120);

            _signIn.Text = "Sign in";
            _signIn.Size = new System.Drawing.Size(150, 40);
            _signIn.Location = new System.Drawing.Point(186, 272);
            _signIn.FlatStyle = FlatStyle.Flat;
            _signIn.BackColor = Color.FromArgb(30, 110, 220);
            _signIn.Click += async (_, _) => await SubmitAsync();

            _cancel.Text = "Cancel";
            _cancel.Size = new System.Drawing.Size(150, 40);
            _cancel.Location = new System.Drawing.Point(346, 272);
            _cancel.FlatStyle = FlatStyle.Flat;
            _cancel.BackColor = Color.FromArgb(40, 56, 90);
            _cancel.Click += (_, _) => { if (!_busy) Close(); };

            Controls.AddRange(new Control[] { info, userLabel, _user, passLabel, _password, _status, _signIn, _cancel });
            AcceptButton = _signIn;
            CancelButton = _cancel;

            _user.TextChanged += (_, _) => _lastInput = DateTime.UtcNow;
            _password.TextChanged += (_, _) => _lastInput = DateTime.UtcNow;
            // Left open with nobody typing: close, so a half-typed user name does not stay on the screen.
            _idle.Tick += (_, _) =>
            {
                if (!_busy && DateTime.UtcNow - _lastInput > TimeSpan.FromSeconds(90)) Close();
            };
            Shown += (_, _) =>
            {
                _idle.Start();
                Activate();
                _user.Focus();
            };
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_busy) e.Cancel = true; // an answer is on its way
            base.OnFormClosing(e);
        }

        private async Task SubmitAsync()
        {
            if (_busy) return;
            var user = _user.Text.Trim();
            var password = _password.Text.Trim();
            if (user.Length == 0 || password.Length == 0)
            {
                ShowProblem("Type your user name and the one-time password.");
                return;
            }
            SetBusy(true, "Checking the password.");
            DlpPipeClient.PipeCallResult r;
            try
            {
                // The service asks the server (up to ~15 s) before it answers.
                r = await DlpPipeClient.SendDetailedAsync(new { op = "GatePassword", user, password },
                    connectTimeoutMs: 3_000, responseTimeoutMs: 30_000);
            }
            catch (Exception ex)
            {
                SetBusy(false, "");
                ShowProblem("Could not check the password (" + ex.Message + ").");
                return;
            }
            SetBusy(false, "");
            _lastInput = DateTime.UtcNow;
            if (!r.Connected)
            {
                ShowProblem("The Alpha service is not running, so the password cannot be checked. Administrator: Ctrl + Shift + F12.");
                return;
            }
            if (r.TimedOut)
            {
                ShowProblem("No answer in time. Try again.");
                return;
            }
            var (accepted, message) = ParseGateReply(r.Body);
            if (accepted)
            {
                Accepted = true;
                Close();
                return;
            }
            _password.Clear();
            _password.Focus();
            ShowProblem(message.Length > 0 ? message : "The password was not accepted. Try again.");
        }

        private void SetBusy(bool busy, string text)
        {
            _busy = busy;
            _user.Enabled = _password.Enabled = _signIn.Enabled = _cancel.Enabled = !busy;
            _status.ForeColor = Color.FromArgb(190, 205, 230);
            _status.Text = text;
        }

        private void ShowProblem(string text)
        {
            _status.ForeColor = Color.FromArgb(255, 150, 120);
            _status.Text = text;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _idle.Dispose();
            base.Dispose(disposing);
        }
    }

    private void Loop()
    {
        try
        {
            if (!LoadEngine()) return;
            var lastCompare = DateTime.MinValue;
            while (!_stop)
            {
                if (_engine!.TryGrabPreview(out var mat) && mat != null)
                {
                    using (mat)
                    {
                        var bmp = MatToBitmap(mat);
                        BeginInvokeSafe(() =>
                        {
                            var old = _frame;
                            _frame = bmp;
                            _surface.View.Camera = bmp;
                            old?.Dispose();
                            _surface.InvalidateCamera();
                        });
                    }
                }

                if (DateTime.UtcNow - lastCompare > TimeSpan.FromMilliseconds(250))
                {
                    lastCompare = DateTime.UtcNow;
                    var r = _engine.CompareLatest();
                    r.PreviewBgr?.Dispose();
                    if (r.Matched && r.MatchedEmployeeId.Length > 0)
                    {
                        if (OpenProfile(r.MatchedEmployeeId)) return;
                        _engine.ResetMatchStreak();
                    }
                    else
                    {
                        SetStatus(Describe(r), problem: IsProblem(r));
                    }
                }

                // New / removed employees or re-enrolled faces → restart with the new list.
                if (File.Exists(_facesPath) && File.GetLastWriteTimeUtc(_facesPath) != _facesStamp)
                {
                    RestartSoon("Updating the list of employees.", 500);
                    return;
                }
                Thread.Sleep(30);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[gate] camera failure: " + ex);
            RestartSoon("The camera stopped (" + ex.Message + (ex.InnerException is { } ie ? ": " + ie.Message : "") + "). The camera is restarting.", 5000);
        }
    }

    private bool LoadEngine()
    {
        if (!File.Exists(_facesPath) || !File.Exists(FacePaths.DetPath) || !File.Exists(FacePaths.RecPath))
        {
            RestartSoon("Getting this PC ready: face data is downloading. Please wait.", 15000);
            return false;
        }

        _facesStamp = File.GetLastWriteTimeUtc(_facesPath);
        var file = JsonSerializer.Deserialize<GateFile>(File.ReadAllText(_facesPath), Json);
        var templates = new List<LocalFaceTemplate>();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var emp in file?.Employees ?? [])
        {
            names[emp.EmployeeId] = string.IsNullOrWhiteSpace(emp.Name) ? emp.WindowsUser : emp.Name;
            foreach (var t in emp.Templates ?? [])
            {
                if (t.Vector is { Length: > 0 })
                    templates.Add(new LocalFaceTemplate { EmployeeId = emp.EmployeeId, PoseId = t.PoseId, Vector = t.Vector });
            }
        }
        _names = names;
        if (templates.Count == 0)
        {
            RestartSoon("No employee with an enrolled face is assigned to this PC yet.", 30000);
            return false;
        }

        // No tracker runs in the gate session, so nobody publishes shared webcam frames here:
        // open the camera at once instead of waiting 4 s for frames that never come.
        _engine = new FaceRecognitionEngine { DirectCameraOnly = true, RequireHeadTurn = true };
        // Real enrolments (CIIS photos vs this webcam) score 0.6–0.8 for the right person and
        // ~0.1–0.3 for someone else, so 0.8 almost never let anyone in. The gate only picks
        // between the employees of THIS PC, needs a clear lead over the next one, several frames
        // in a row and head movement (anti-photo).
        _engine.Initialize(templates, GateThreshold, floor: GateThreshold, ownerMargin: GateMargin);
        SetStatus($"Ready. {names.Count} employee(s) can sign in here.");
        return true;
    }

    private bool OpenProfile(string employeeId)
    {
        var name = _names.TryGetValue(employeeId, out var n) ? n : employeeId;
        SetStatus($"Welcome, {name}. Your profile is opening.");
        var (ok, body) = DlpPipeClient.SendAsync(new { op = "GateMatched", employeeId },
            connectTimeoutMs: 3_000, responseTimeoutMs: 10_000).GetAwaiter().GetResult();
        var (accepted, message) = ParseGateReply(ok ? body : "");
        if (accepted)
        {
            // Signed in: the camera label shows the employee instead of the PC name.
            BeginInvokeSafe(() =>
            {
                _surface.View.CameraLabel = "Camera: " + name;
                _surface.Invalidate();
            });
            SetBanner($"WELCOME, {name.ToUpperInvariant()}", "Your profile is opening. Please wait.", warning: false);
            _stop = true; // the service signs this gate session out in a moment
            return true;
        }
        if (message.Length > 0)
        {
            // Refused for a reason the employee should read (PC in use by another shift,
            // outside the shift, no shift): show it for a few seconds, then scan again.
            SetBanner($"NOT NOW, {name.ToUpperInvariant()}", message, warning: true);
            SetStatus(message, problem: true);
            Thread.Sleep(6000);
            SetBanner(SignInTitle, SignInDetail, warning: false);
            SetStatus("Look at the camera.");
            return false;
        }
        SetStatus(ok
            ? $"Recognised {name}, but the profile could not be opened. Trying again."
            : $"Recognised {name}, but the Alpha service is not running, so no profile can open. Administrator: Ctrl + Shift + F12.");
        Thread.Sleep(2000);
        return false;
    }

    /// <summary>Pipe reply of GateMatched → (ok, message shown to the employee or "").</summary>
    private static (bool Ok, string Message) ParseGateReply(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (false, "");
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (false, "");
            var accepted = root.TryGetProperty("ok", out var o) && o.ValueKind == JsonValueKind.True;
            var message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                ? (m.GetString() ?? "").Trim()
                : "";
            return (accepted, message);
        }
        catch (JsonException)
        {
            return (false, "");
        }
    }

    private static string Describe(FaceMatchResult r) => r.Detail switch
    {
        "no_face" => "Look at the camera.",
        "multiple_faces" => "One person at a time, please.",
        "too_far" => "Come a little closer to the camera.",
        "too_close" => "Move a little further from the camera.",
        "low_quality" => "Face the camera directly, in good light.",
        "failed" => r.Score > 0.3 ? "Almost. Face the camera directly, in good light." : "Face not recognised.",
        "pad_static" => "Please move your head slightly.",
        "turn_head" => "Slowly turn your head left, then right.",
        "spacing" => "Please hold still.",
        "camera_frame_empty" => "Waiting for the camera.",
        _ when r.Detail.StartsWith("streak_", StringComparison.Ordinal) => "Hold still while your face is verified.",
        _ => "Look at the camera.",
    };

    /// <summary>A face-check problem the person must fix (shown red on the camera).</summary>
    private static bool IsProblem(FaceMatchResult r) =>
        r.Detail is "multiple_faces" or "too_far" or "too_close" or "low_quality" or "failed" or "pad_static";

    /// <summary>Exit; the DLP service starts the gate screen again within ~2 s.</summary>
    private void RestartSoon(string message, int delayMs)
    {
        SetStatus(message);
        Thread.Sleep(delayMs);
        BeginInvokeSafe(() =>
        {
            _allowClose = true;
            Close();
        });
    }

    private void SetStatus(string text, bool problem = false) => BeginInvokeSafe(() =>
    {
        var v = _surface.View;
        v.CameraMessage = text;
        v.CameraMessageRed = problem;
        v.CameraBadge = "Face sign-in";
        v.CenterTitle = text.Length <= 40 ? text : "Please wait";
        v.CenterBody = text.Length <= 40 ? "" : text;
        _surface.Invalidate();
    });

    private void SetBanner(string title, string detail, bool warning) => BeginInvokeSafe(() =>
    {
        var v = _surface.View;
        v.BannerTitle = title;
        v.BannerDetail = detail;
        v.BannerWarning = warning;
        v.CameraBadgeRed = warning;
        _surface.Invalidate();
    });

    private void BeginInvokeSafe(Action a)
    {
        try
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(a);
        }
        catch { /* closing */ }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop = true;
            try { _engine?.Dispose(); } catch { /* ignore */ }
            _surface.View.Camera = null;
            _frame?.Dispose();
        }
        base.Dispose(disposing);
    }

    private static Bitmap MatToBitmap(Mat bgr)
    {
        Cv2.ImEncode(".bmp", bgr, out var bytes);
        using var ms = new MemoryStream(bytes);
        return new Bitmap(ms);
    }
}
#endif
