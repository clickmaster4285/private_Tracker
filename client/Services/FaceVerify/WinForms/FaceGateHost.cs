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
        WinApplication.EnableVisualStyles();
        WinApplication.SetCompatibleTextRenderingDefault(false);
        WinApplication.Run(new FaceGateForm());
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

    private readonly PictureBox _preview;
    private readonly Label _title;
    private readonly Label _status;
    private readonly Label _hint;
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
        BackColor = Color.FromArgb(15, 18, 25);
        ForeColor = Color.White;

        _title = new Label
        {
            Dock = DockStyle.Top,
            Height = 110,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 26f, FontStyle.Bold),
            Text = "Look at the camera to sign in",
        };
        _status = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 90,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 16f),
            ForeColor = Color.FromArgb(190, 200, 215),
            Text = "Starting the camera…",
        };
        _hint = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 30,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI", 9f),
            ForeColor = Color.FromArgb(90, 100, 115),
            Text = "Administrator: Ctrl + Shift + F12",
        };
        _preview = new PictureBox
        {
            Dock = DockStyle.Fill,
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.Black,
            Margin = new Padding(40),
        };
        Controls.Add(_preview);
        Controls.Add(_hint);
        Controls.Add(_status);
        Controls.Add(_title);

        KeyDown += OnKeyDown;
        Shown += (_, _) => new Thread(Loop) { IsBackground = true, Name = "face-gate" }.Start();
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
            SetStatus("Opening the administrator sign-in…");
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
                        SetStatus($"The Alpha service is not running. Press and HOLD the Shift key now — signing out in {i} s. Keep holding Shift until the Windows sign-in appears.");
                        await Task.Delay(1000);
                    }
                    SignOutThisSession();
                    return;
                }
                SetStatus("Could not open the administrator sign-in — try again.");
            });
        }
        else if (e.Alt && e.KeyCode == Keys.F4)
        {
            e.Handled = true;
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
                            var old = _preview.Image;
                            _preview.Image = bmp;
                            old?.Dispose();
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
                        SetStatus(Describe(r));
                    }
                }

                // New / removed employees or re-enrolled faces → restart with the new list.
                if (File.Exists(_facesPath) && File.GetLastWriteTimeUtc(_facesPath) != _facesStamp)
                {
                    RestartSoon("Updating the list of employees…", 500);
                    return;
                }
                Thread.Sleep(30);
            }
        }
        catch (Exception ex)
        {
            RestartSoon("The camera stopped (" + ex.Message + ") — restarting…", 5000);
        }
    }

    private bool LoadEngine()
    {
        if (!File.Exists(_facesPath) || !File.Exists(FacePaths.DetPath) || !File.Exists(FacePaths.RecPath))
        {
            RestartSoon("Getting this PC ready (downloading face data)… please wait.", 15000);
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
        _engine = new FaceRecognitionEngine { DirectCameraOnly = true };
        // Real enrolments (CIIS photos vs this webcam) score 0.6–0.8 for the right person and
        // ~0.1–0.3 for someone else, so 0.8 almost never let anyone in. The gate only picks
        // between the employees of THIS PC, needs a clear lead over the next one, several frames
        // in a row and head movement (anti-photo).
        _engine.Initialize(templates, GateThreshold, floor: GateThreshold, ownerMargin: GateMargin);
        SetStatus($"Ready — {names.Count} employee(s) can sign in here.");
        return true;
    }

    private bool OpenProfile(string employeeId)
    {
        var name = _names.TryGetValue(employeeId, out var n) ? n : employeeId;
        SetStatus($"Welcome, {name}! Opening your profile…");
        var (ok, body) = DlpPipeClient.SendAsync(new { op = "GateMatched", employeeId },
            connectTimeoutMs: 3_000, responseTimeoutMs: 10_000).GetAwaiter().GetResult();
        var (accepted, message) = ParseGateReply(ok ? body : "");
        if (accepted)
        {
            BeginInvokeSafe(() => _title.Text = $"Welcome, {name}");
            _stop = true; // the service signs this gate session out in a moment
            return true;
        }
        if (message.Length > 0)
        {
            // Refused for a reason the employee should read (PC in use by another shift,
            // outside the shift, no shift): show it for a few seconds, then scan again.
            BeginInvokeSafe(() => _title.Text = $"Not now, {name}");
            SetStatus(message);
            Thread.Sleep(6000);
            BeginInvokeSafe(() => _title.Text = "Look at the camera to sign in");
            SetStatus("Look at the camera.");
            return false;
        }
        SetStatus(ok
            ? $"Recognised {name}, but the profile could not be opened. Trying again…"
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
        "failed" => r.Score > 0.3 ? "Almost — face the camera directly, in good light." : "Face not recognised.",
        "pad_static" => "Please move your head slightly.",
        "spacing" => "Hold still…",
        "camera_frame_empty" => "Waiting for the camera…",
        _ when r.Detail.StartsWith("streak_", StringComparison.Ordinal) => "Hold still… verifying.",
        _ => "Look at the camera.",
    };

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

    private void SetStatus(string text) => BeginInvokeSafe(() => _status.Text = text);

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
