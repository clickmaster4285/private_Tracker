using System.Diagnostics;
using System.Management;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// Runtime Policies "Block screenshots &amp; screen recording" (<c>screenCaptureBlock</c>, migration 111).
///
/// Why a separate worker: on Windows 11 the Print Screen key and Win+Shift+S start Snipping Tool
/// through the shell, and AppLocker's packaged-app rules did NOT refuse that start (lab PC .240:
/// no 8022 event, SnippingTool ran and saved a screenshot; the 10 s app sweep closed it only after
/// the picture was saved). So, while the switch is on and a standard user is at the PC:
///   1. the Store apps that capture the screen (Snipping Tool, Xbox Game Bar, Clipchamp) are removed
///      for every account and de-provisioned (new accounts do not get them);
///   2. machine policies: Game DVR off, Edge / Chrome screen capture off (websites cannot record or
///      share the screen), Edge's own screenshot tool off, legacy Snipping Tool off;
///   3. a process-start watch (WMI Win32_ProcessStartTrace, plus a 2 s sweep as backup) closes any
///      screen-capture program the moment it starts, with one alert.
/// The tracker in the user session swallows Print Screen / Win+Shift+S / Win+Alt+R / Win+G
/// (client ScreenCaptureKeyBlocker) — together nothing is left to take the picture.
///
/// Off, an administrator at the PC, or restrictions removed for this account → policies are removed
/// (only values holding our own value) and nothing is closed. Removed apps are not put back.
/// </summary>
internal sealed class ScreenCaptureBlockWorker : BackgroundService
{
    // Store apps that take screenshots / record the screen (package family names, not user software
    // detection — this is the deny list of one policy).
    internal static readonly string[] CapturePackages =
        ["Microsoft.ScreenSketch", "Microsoft.XboxGamingOverlay", "Clipchamp.Clipchamp"];

    // Programs closed on start (lower-case process names, no .exe).
    internal static readonly HashSet<string> CaptureProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "snippingtool", "screenclippinghost", "screensketch",
        "gamebar", "gamebarftserver", "gamebarpresencewriter",
        "clipchamp", "obs64", "obs32", "obs", "sharex", "greenshot", "lightshot",
        "bandicam", "bdcam", "camtasia", "camrec", "screenpresso", "flashbackrecorder",
        "apowerrec", "icecreamscreenrecorder", "screenrec", "loom",
    };

    // (key under HKLM, value name, our value)
    private static readonly (string Key, string Name, int Value)[] Policies =
    [
        (@"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0),
        (@"SOFTWARE\Policies\Microsoft\Edge", "ScreenCaptureAllowed", 0),
        (@"SOFTWARE\Policies\Microsoft\Edge", "WebCaptureEnabled", 0),
        (@"SOFTWARE\Policies\Google\Chrome", "ScreenCaptureAllowed", 0),
        (@"SOFTWARE\Policies\Microsoft\TabletPC", "DisableSnippingTool", 1),
    ];

    private readonly DlpConfig _cfg;
    private readonly PolicyStore _store;
    private readonly ILogger<ScreenCaptureBlockWorker> _logger;
    private ManagementEventWatcher? _watcher;
    private DateTime _watcherRetryAt = DateTime.MinValue;
    private bool _watcherFailLogged;
    private volatile bool _armed;
    private bool? _lastWant;
    private DateTime _nextPackageCheck = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> _lastAlert = new(StringComparer.OrdinalIgnoreCase);

    public ScreenCaptureBlockWorker(DlpConfig cfg, PolicyStore store, ILogger<ScreenCaptureBlockWorker> logger)
    {
        _cfg = cfg;
        _store = store;
        _logger = logger;
    }

    /// <summary>The switch as published (null = server before migration 111 → leave screen capture alone).</summary>
    internal static bool WebOn => ClientFlagsStore.Current is { } f && f.DlpEnabled && (f.ScreenCaptureBlock ?? false);

    /// <summary>Pure rule (unit-tested).</summary>
    internal static bool Want(bool dlpLocal, bool webOn, bool consolePause, bool removing) =>
        dlpLocal && webOn && !consolePause && !removing;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return;
        _logger.LogInformation("ScreenCaptureBlockWorker running");
        // Like every other DLP worker: the store must be open before the first audit write
        // ("PolicyStore not initialized" right after a service start / update otherwise).
        while (!ct.IsCancellationRequested)
        {
            try { await _store.InitializeAsync(ct); break; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Screen capture block: waiting for the policy store");
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { return; }
            }
        }
        var lastSweep = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var want = Want(_cfg.Enabled, WebOn, ConsolePause.Active,
                    RemoteUninstall.Active || TeardownGate.IsTrusted(_cfg.DataDir));
                _armed = want;
                if (want != _lastWant)
                {
                    _lastWant = want;
                    _logger.LogInformation("Screen capture block: {State}", want ? "ON" : "off");
                    await _store.AuditAsync("screen_capture_block", want ? "on" : $"off ({ConsolePause.Reason ?? "switch off"})", ct);
                    _nextPackageCheck = DateTime.MinValue;
                }

                if (want)
                {
                    EnsurePolicies(true);
                    StartWatcher();
                    if (DateTime.UtcNow - lastSweep >= TimeSpan.FromSeconds(2))
                    {
                        lastSweep = DateTime.UtcNow;
                        Sweep();
                    }
                    if (DateTime.UtcNow >= _nextPackageCheck)
                        _nextPackageCheck = DateTime.UtcNow + (await RemovePackagesAsync(ct)
                            ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(10));
                }
                else
                {
                    StopWatcher();
                    EnsurePolicies(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Screen capture block pass failed");
            }
            try { await Task.Delay(TimeSpan.FromMilliseconds(500), ct); } catch (OperationCanceledException) { break; }
        }
        StopWatcher();
    }

    // ── 1. Store apps ─────────────────────────────────────────────────────────

    /// <summary>Removes the capture apps when any is installed. True = none left (or nothing to do).</summary>
    [SupportedOSPlatform("windows")]
    private async Task<bool> RemovePackagesAsync(CancellationToken ct)
    {
        var present = InstalledCapturePackages();
        if (present.Count == 0)
            return true;
        var list = string.Join(",", CapturePackages.Select(n => "'" + n + "'"));
        var ps =
            "$ErrorActionPreference='SilentlyContinue';" +
            $"foreach($n in @({list})){{" +
            " Get-AppxPackage -AllUsers -Name $n | ForEach-Object { Remove-AppxPackage -Package $_.PackageFullName -AllUsers };" +
            " Get-AppxProvisionedPackage -Online | Where-Object DisplayName -eq $n | ForEach-Object { Remove-AppxProvisionedPackage -Online -PackageName $_.PackageName | Out-Null } };" +
            $"(Get-AppxPackage -AllUsers | Where-Object {{ @({list}) -contains $_.Name }} | ForEach-Object Name) -join ','";
        var (exit, stdout, stderr) = await Task.Run(() => RunPowerShell(ps), ct);
        var left = stdout.Trim();
        _logger.LogWarning("Screen capture block: removed capture apps ({Was}); still installed: {Left} (exit {Exit} {Err})",
            string.Join(", ", present), left.Length == 0 ? "none" : left, exit, Trim(stderr, 200));
        await _store.AuditAsync("screen_capture_apps_removed",
            $"was={string.Join(",", present)} left={(left.Length == 0 ? "none" : left)} exit={exit}", ct);
        return left.Length == 0;
    }

    /// <summary>Capture apps present under WindowsApps (cheap folder check; PowerShell only when needed).</summary>
    internal static List<string> InstalledCapturePackages()
    {
        var found = new List<string>();
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            foreach (var n in CapturePackages)
                if (Directory.EnumerateDirectories(root, n + "_*").Any(d => !d.Contains("_neutral_", StringComparison.OrdinalIgnoreCase)
                        || File.Exists(Path.Combine(d, "AppxManifest.xml"))))
                    found.Add(n);
        }
        catch
        {
            // Folder not readable → let PowerShell decide.
            found.AddRange(CapturePackages);
        }
        return found;
    }

    // ── 2. Machine policies ──────────────────────────────────────────────────

    [SupportedOSPlatform("windows")]
    private void EnsurePolicies(bool on)
    {
        var changed = false;
        foreach (var (key, name, value) in Policies)
        {
            try
            {
                if (on)
                {
                    using var k = Registry.LocalMachine.CreateSubKey(key, writable: true);
                    if (k.GetValue(name) is int cur && cur == value) continue;
                    k.SetValue(name, value, RegistryValueKind.DWord);
                    changed = true;
                }
                else
                {
                    using var k = Registry.LocalMachine.OpenSubKey(key, writable: true);
                    if (k?.GetValue(name) is int cur && cur == value)
                    {
                        k.DeleteValue(name, throwOnMissingValue: false);
                        changed = true;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Screen capture policy {Key}\\{Name}", key, name);
            }
        }
        if (changed)
        {
            try { RefreshPolicyEx(true, 0); } catch { /* browsers re-read within ~15 min anyway */ }
            _logger.LogInformation("Screen capture policies {State}", on ? "set" : "removed");
        }
    }

    [System.Runtime.InteropServices.DllImport("userenv.dll", SetLastError = true)]
    private static extern bool RefreshPolicyEx(bool bMachine, uint dwOptions);

    // ── 3. Close capture programs at start ───────────────────────────────────

    [SupportedOSPlatform("windows")]
    private void StartWatcher()
    {
        if (_watcher != null) return;
        // The loop runs every 500 ms. Before, a failing watch was retried — and logged as a
        // warning — on every pass (~1,900 Application-log warnings per PC every 2 h). Now a
        // failure is retried every 10 min and logged once; the 2 s sweep keeps blocking meanwhile.
        if (DateTime.UtcNow < _watcherRetryAt) return;
        // Win32_ProcessStartTrace (kernel trace) fails with "Invalid parameter" on many of these
        // PCs; the WMI instance-creation event works everywhere (1 s polling inside WMI).
        (string Query, bool Trace)[] queries =
        [
            ("SELECT * FROM Win32_ProcessStartTrace", true),
            ("SELECT * FROM __InstanceCreationEvent WITHIN 1 WHERE TargetInstance ISA 'Win32_Process'", false),
        ];
        Exception? last = null;
        foreach (var (query, trace) in queries)
        {
            ManagementEventWatcher? w = null;
            try
            {
                w = new ManagementEventWatcher(new WqlEventQuery(query));
                w.EventArrived += (_, e) =>
                {
                    try
                    {
                        if (!_armed) return;
                        string rawName; int pid;
                        if (trace)
                        {
                            rawName = e.NewEvent["ProcessName"]?.ToString() ?? "";
                            pid = Convert.ToInt32(e.NewEvent["ProcessID"]);
                        }
                        else
                        {
                            if (e.NewEvent["TargetInstance"] is not ManagementBaseObject ti) return;
                            rawName = ti["Name"]?.ToString() ?? "";
                            pid = Convert.ToInt32(ti["ProcessId"]);
                        }
                        var name = Path.GetFileNameWithoutExtension(rawName);
                        if (!CaptureProcesses.Contains(name)) return;
                        using var p = Process.GetProcessById(pid);
                        Close(p);
                    }
                    catch { /* already gone */ }
                };
                w.Start();
                _watcher = w;
                _watcherFailLogged = false;
                _logger.LogInformation("Screen capture block: process-start watch on ({Kind})",
                    trace ? "process trace" : "WMI instance events");
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                try { w?.Dispose(); } catch { /* ignore */ }
            }
        }
        _watcher = null;
        _watcherRetryAt = DateTime.UtcNow + TimeSpan.FromMinutes(10);
        if (!_watcherFailLogged)
        {
            _watcherFailLogged = true;
            _logger.LogWarning(last, "Screen capture block: process-start watch unavailable — 2 s sweep only (retry every 10 min)");
        }
        else
        {
            _logger.LogDebug(last, "Screen capture block: process-start watch still unavailable");
        }
    }

    private void StopWatcher()
    {
        if (_watcher == null) return;
        try { _watcher.Stop(); _watcher.Dispose(); } catch { /* ignore */ }
        _watcher = null;
    }

    private void Sweep()
    {
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.SessionId != 0 && CaptureProcesses.Contains(p.ProcessName))
                        Close(p);
                }
                catch { /* gone */ }
            }
        }
    }

    private void Close(Process p)
    {
        if (p.SessionId == 0) return; // never a service
        var name = p.ProcessName;
        string path;
        try { path = p.MainModule?.FileName ?? name; } catch { path = name; }
        try { p.Kill(entireProcessTree: true); } catch { return; }
        _logger.LogWarning("Screen capture block: closed {Name} ({Path})", name, path);
        _ = _store.AuditAsync("screen_capture_kill", $"{name} {path}", CancellationToken.None);
        lock (_lastAlert)
        {
            if (_lastAlert.TryGetValue(name, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(2)) return;
            _lastAlert[name] = DateTime.UtcNow;
        }
        MachineAccountWorker.RaiseSecurityAlert("app_blocked", "high",
            $"Tried to take a screenshot / record the screen with {name} — closed (screen capture is blocked). Path: {path}");
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static (int Exit, string StdOut, string StdErr) RunPowerShell(string command)
    {
        var psExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(psExe)) psExe = "powershell.exe";
        var psi = new ProcessStartInfo
        {
            FileName = psExe,
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" +
                        command.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi);
        if (proc is null) return (-1, "", "process_start_failed");
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(180_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* ignore */ }
            return (-1, "", "timeout");
        }
        return (proc.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
    }

    private static string Trim(string s, int max) => s.Length <= max ? s.Trim() : s[..max].Trim();
}
