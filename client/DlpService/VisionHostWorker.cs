using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace AlphaAITracker.Service;

/// <summary>
/// Starts and keeps alive the vision host — <c>client.exe --vision-host</c> — as LocalSystem in
/// Session 0 from boot. It owns the webcam and shares the picture machine-wide, so the Face Gate and
/// the employee's tracker never close and re-open the camera at sign-in (stage A of the
/// "0-second sign-in" redesign).
///
/// Pilot switch: <c>ALPHA_VISION_HOST=true|false</c>; when unset, only PCs listed in
/// <c>ALPHA_VISION_HOST_PCS</c> (comma-separated, default <c>TESTINTG</c>) run it. Every other PC
/// keeps today's behaviour exactly.
/// </summary>
public sealed class VisionHostWorker : BackgroundService
{
    private readonly ILogger<VisionHostWorker> _log;
    private readonly DlpConfig _cfg;
    private readonly IHttpClientFactory _http;
    private Process? _proc;
    private DateTimeOffset _nextModelSync = DateTimeOffset.MinValue;
    private Task? _modelTask;

    public VisionHostWorker(DlpConfig cfg, IHttpClientFactory http, ILogger<VisionHostWorker> log)
    {
        _cfg = cfg;
        _http = http;
        _log = log;
    }

    /// <summary>%ProgramData%\AlphaAITracker\vision — written by SYSTEM only, readable by signed-in users.</summary>
    internal static string VisionDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), ServiceIdentity.DataFolderName, "vision");
    internal static string ScreenGuardModelsDir => Path.Combine(VisionDir, "screenguard", "models");

    /// <summary>ScreenGuard model files the vision host needs (same names the tracker downloads).</summary>
    internal static readonly string[] ScreenGuardModelFiles =
    {
        "detector_model.onnx", "fusion_model.onnx", "fusion_config.json", "pose_model.onnx", "mouse_model.onnx",
    };

    internal static bool Enabled(string machineName, string? flag, string? pcs)
    {
        if (!string.IsNullOrWhiteSpace(flag))
            return !(flag.Equals("false", StringComparison.OrdinalIgnoreCase) || flag == "0" || flag.Equals("off", StringComparison.OrdinalIgnoreCase));
        var list = string.IsNullOrWhiteSpace(pcs) ? "TESTINTG" : pcs;
        return list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(n => string.Equals(n, machineName, StringComparison.OrdinalIgnoreCase));
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        var backoff = TimeSpan.FromSeconds(5);
        var loggedOff = false;
        while (!ct.IsCancellationRequested)
        {
            var on = Enabled(Environment.MachineName,
                Environment.GetEnvironmentVariable("ALPHA_VISION_HOST"),
                Environment.GetEnvironmentVariable("ALPHA_VISION_HOST_PCS"));
            if (!on)
            {
                Stop("switched off");
                if (!loggedOff) { _log.LogDebug("Vision host: not enabled on this PC"); loggedOff = true; }
                try { await Task.Delay(TimeSpan.FromMinutes(1), ct); } catch (OperationCanceledException) { break; }
                continue;
            }
            loggedOff = false;

            if (DateTimeOffset.UtcNow >= _nextModelSync && _modelTask is not { IsCompleted: false })
            {
                _nextModelSync = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30);
                _modelTask = Task.Run(() => SyncScreenGuardModelsAsync(ct), ct);
            }

            WritePausedEmployees();

            if (_proc is { HasExited: false })
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            if (_proc != null)
            {
                _log.LogWarning("Vision host exited (code {Code}) — restarting in {Sec} s", SafeExitCode(_proc), (int)backoff.TotalSeconds);
                _proc.Dispose();
                _proc = null;
                try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { break; }
                backoff = TimeSpan.FromSeconds(Math.Min(120, backoff.TotalSeconds * 2));
            }

            var exe = TrackerWatchdogWorker.ResolveClientExe();
            if (exe == null)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { break; }
                continue;
            }
            try
            {
                _proc = Process.Start(new ProcessStartInfo(exe, $"--vision-host --parent={Environment.ProcessId}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(exe)!,
                });
                _log.LogInformation("Vision host started (pid {Pid})", _proc?.Id);
                // Ran a good while: the next crash restarts quickly again.
                _ = Task.Run(async () =>
                {
                    try { await Task.Delay(TimeSpan.FromMinutes(5), ct); } catch { return; }
                    if (_proc is { HasExited: false }) backoff = TimeSpan.FromSeconds(5);
                }, ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Vision host could not start");
                try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { break; }
            }
        }
        Stop("service stopping");
    }

    /// <summary>The vision folder: SYSTEM + Administrators full control, Authenticated Users read
    /// only (the employee's tracker reads the host's ScreenGuard events; nobody else can forge them).</summary>
    internal static void EnsureVisionDir()
    {
        var dir = Directory.CreateDirectory(VisionDir);
        try
        {
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags inh = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl, inh, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl, inh, PropagationFlags.None, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                FileSystemRights.ReadAndExecute, inh, PropagationFlags.None, AccessControlType.Allow));
            dir.SetAccessControl(sec);
        }
        catch { /* best effort: retried on the next sync */ }
    }

    internal static string PausedPath => Path.Combine(VisionDir, "paused_employees.json");

    /// <summary>"Restrictions removed" on the web for these employees right now: the vision host does
    /// not analyse them (it runs as SYSTEM and cannot ask per Windows account like the tracker).</summary>
    private void WritePausedEmployees()
    {
        try
        {
            EnsureVisionDirOnce();
            var ids = TrackingStop.InForceEmployeeIds(TrackingStop.Accounts, DateTimeOffset.UtcNow);
            var json = System.Text.Json.JsonSerializer.Serialize(ids);
            if (File.Exists(PausedPath) && File.ReadAllText(PausedPath) == json) return;
            var tmp = PausedPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, PausedPath, overwrite: true);
        }
        catch { /* next round */ }
    }

    private bool _dirReady;
    private void EnsureVisionDirOnce()
    {
        if (_dirReady) return;
        EnsureVisionDir();
        _dirReady = true;
    }

    private sealed record SgModelEntry(string Name, long Size, string? Sha256);
    private sealed record SgManifest(List<SgModelEntry>? Models);

    /// <summary>
    /// Downloads the ScreenGuard models into <see cref="ScreenGuardModelsDir"/> with the PC's own
    /// token (no employee needs to be signed in). A copy whose size or SHA-256 differs from the
    /// server's is downloaded again; a short or damaged download is never installed.
    /// </summary>
    private async Task SyncScreenGuardModelsAsync(CancellationToken ct)
    {
        try
        {
            EnsureVisionDir();
            var auth = MachineAccountWorker.CurrentMachineAuth(_cfg);
            if (auth is not var (server, token)) return;
            var client = _http.CreateClient("update-download");
            SgManifest? manifest;
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{server}/api/v1/machines/self/screen-guard/models"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Machine", token);
                using var resp = await client.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    _log.LogWarning("Vision host: ScreenGuard model list failed ({Code})", (int)resp.StatusCode);
                    return;
                }
                manifest = await resp.Content.ReadFromJsonAsync<SgManifest>(cancellationToken: ct);
            }
            Directory.CreateDirectory(ScreenGuardModelsDir);
            foreach (var name in ScreenGuardModelFiles)
            {
                var entry = manifest?.Models?.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
                if (entry == null) continue; // not on this server (e.g. optional mouse model)
                var path = Path.Combine(ScreenGuardModelsDir, name);
                var want = entry.Sha256?.Trim().ToLowerInvariant();
                if (File.Exists(path) && new FileInfo(path).Length == entry.Size &&
                    (string.IsNullOrEmpty(want) || await Task.Run(() => Sha256Of(path), ct) == want))
                    continue;

                using var req = new HttpRequestMessage(HttpMethod.Get, $"{server}/api/v1/machines/self/screen-guard/models/{name}");
                req.Headers.Authorization = new AuthenticationHeaderValue("Machine", token);
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    _log.LogWarning("Vision host: ScreenGuard model {Name} download failed ({Code})", name, (int)resp.StatusCode);
                    continue;
                }
                var tmp = path + ".part";
                await using (var fs = File.Create(tmp)) await resp.Content.CopyToAsync(fs, ct);
                var got = new FileInfo(tmp).Length;
                var hash = await Task.Run(() => Sha256Of(tmp), ct);
                if (got != entry.Size || (!string.IsNullOrEmpty(want) && hash != want))
                {
                    File.Delete(tmp);
                    _log.LogWarning("Vision host: ScreenGuard model {Name} download damaged ({Got}/{Size} bytes) — will retry", name, got, entry.Size);
                    continue;
                }
                File.Move(tmp, path, overwrite: true);
                _log.LogInformation("Vision host: downloaded ScreenGuard model {Name} (verified)", name);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Vision host: ScreenGuard model sync failed");
            _nextModelSync = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(2);
        }
        catch (OperationCanceledException) { }
    }

    private static string Sha256Of(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private void Stop(string why)
    {
        var p = _proc;
        _proc = null;
        if (p == null) return;
        try { if (!p.HasExited) { p.Kill(entireProcessTree: true); _log.LogInformation("Vision host stopped ({Why})", why); } }
        catch { /* ignore */ }
        try { p.Dispose(); } catch { /* ignore */ }
    }

    private static string SafeExitCode(Process p)
    {
        try { return p.ExitCode.ToString(); } catch { return "?"; }
    }
}
