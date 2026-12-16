using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// Offline Windows + Microsoft Defender updates (server migration 127). The PCs have no internet,
/// so Windows Update and Defender's own definition download never work. An administrator copies
/// Microsoft's update files to the server; every PC:
/// <list type="bullet">
/// <item>asks <c>GET /machines/self/os-updates/manifest</c> (machine token — works with nobody
///   signed in) for the files that fit its Windows build and CPU type;</item>
/// <item>downloads each new file (resumable), checks size + SHA-256 against the server's list;</item>
/// <item>Defender definitions (<c>mpam-fe.exe</c>): must carry a valid Microsoft signature, then it
///   is run — Microsoft's own silent definition installer;</item>
/// <item>Windows updates (<c>.msu</c>): installed with Windows' own <c>wusa.exe /quiet /norestart</c>.
///   Windows itself decides whether an update fits ("not applicable" / "already installed") and
///   checks Microsoft's signature on the package. The PC is never restarted by this worker; an
///   update that needs a restart is reported as "restart needed";</item>
/// <item>reports the result of every file to <c>POST /machines/self/os-updates/report</c>.</item>
/// </list>
/// A failed file is tried again after 2 hours, at most 3 times; a replaced file on the server
/// (new SHA-256) starts fresh. Windows only. Local switch <c>ALPHA_OS_UPDATES</c> (default true).
/// </summary>
public sealed class OsUpdateWorker : BackgroundService
{
    private const int MaxTries = 3;
    private static readonly TimeSpan RetryFailedAfter = TimeSpan.FromHours(2);
    private static readonly TimeSpan DefenderLimit = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan WindowsUpdateLimit = TimeSpan.FromMinutes(120);

    private readonly DlpConfig _cfg;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<OsUpdateWorker> _log;

    public OsUpdateWorker(DlpConfig cfg, IHttpClientFactory httpFactory, ILogger<OsUpdateWorker> log)
    {
        _cfg = cfg;
        _httpFactory = httpFactory;
        _log = log;
    }

    private sealed record UpdateFile(long Id, string Kind, string Name, string? Kb, long Size, string Sha256);
    private sealed record Manifest(string? Rev, int CheckEveryMin, UpdateFile? Defender, UpdateFile[]? Windows);

    private sealed class FileState
    {
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "windows";
        public string Kb { get; set; } = "";
        public string Result { get; set; } = ""; // installed | already_installed | not_applicable | failed
        public long ExitCode { get; set; }
        public string Detail { get; set; } = "";
        public int Tries { get; set; }
        public DateTimeOffset At { get; set; }
    }

    private sealed class State
    {
        public string DefenderSha { get; set; } = "";
        public DateTimeOffset? DefenderInstalledAt { get; set; }
        public Dictionary<string, FileState> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static string StatePath => Path.Combine(DlpDataPaths.DlpRoot, "os_updates.json");
    /// <summary>Sub-folder of the updater's folder: AppLocker lets only SYSTEM run files from there.</summary>
    private static string StageDir => Path.Combine(DlpDataPaths.UpdatesRoot, "os");

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!_cfg.OsUpdates)
        {
            _log.LogInformation("OsUpdateWorker parked (ALPHA_OS_UPDATES=false)");
            return;
        }
        // Stable per-PC start offset so a fleet switched on together does not ask at the same second.
        var offset = TimeSpan.FromSeconds(240 + (uint)Environment.MachineName.GetHashCode(StringComparison.OrdinalIgnoreCase) % 300);
        try { await Task.Delay(offset, ct); } catch (OperationCanceledException) { return; }

        var every = TimeSpan.FromMinutes(30);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var min = await TickAsync(ct);
                if (min > 0) every = TimeSpan.FromMinutes(Math.Clamp(min, 5, 24 * 60));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { _log.LogWarning(ex, "OS updates: check failed"); }
            await OsUpdateSignals.WaitAsync(every, ct);
        }
    }

    /// <summary>One pass. Returns the server's "check every N minutes" (0 = unknown).</summary>
    private async Task<int> TickAsync(CancellationToken ct)
    {
        if (RemoteUninstall.Active || UpdatePaths.IsUpdateInProgress() || TeardownGate.IsTrusted(_cfg.DataDir)) return 0;
        if (MachineAccountWorker.CurrentMachineAuth(_cfg) is not { } auth) return 0;

        var build = Environment.OSVersion.Version.Build;
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x64",
        };
        var family = build >= 22000 ? "11" : "10";
        var manifest = await GetManifestAsync(auth, build, family, arch, ct);
        if (manifest == null) return 0; // older server, or the server is not reachable

        var windows = manifest.Windows ?? [];
        var state = LoadState();
        // Forget files that are no longer on the server (a replaced file has a new SHA-256).
        var offered = new HashSet<string>(windows.Select(f => f.Sha256), StringComparer.OrdinalIgnoreCase);
        if (manifest.Defender != null) offered.Add(manifest.Defender.Sha256);
        foreach (var gone in state.Files.Keys.Where(k => !offered.Contains(k)).ToList()) state.Files.Remove(gone);
        CleanStageDir(offered);

        var error = "";
        var busy = false;

        // 1. Defender definitions.
        if (manifest.Defender is { } def && !SameSha(state.DefenderSha, def.Sha256) && ShouldTry(state, def.Sha256))
        {
            var r = await InstallDefenderAsync(auth, def, ct);
            if (r == null) busy = true;
            else
            {
                Record(state, def, r);
                if (r.Result is "installed" or "already_installed")
                {
                    state.DefenderSha = def.Sha256.ToLowerInvariant();
                    state.DefenderInstalledAt = DateTimeOffset.UtcNow;
                }
                SaveState(state);
                await ReportAsync(auth, manifest, state, build, arch, "", ct);
            }
        }

        // 2. Windows updates, oldest first (the server sorts them), one at a time.
        foreach (var f in windows)
        {
            ct.ThrowIfCancellationRequested();
            if (busy || !ShouldTry(state, f.Sha256)) continue;
            if (UpdatePaths.IsUpdateInProgress()) break; // the tracker's own update comes first
            var r = await InstallWindowsUpdateAsync(auth, f, ct);
            if (r == null) { busy = true; continue; }
            if (r.Result == "") { error = r.Detail; continue; } // could not start now (disk space): try next pass
            Record(state, f, r);
            SaveState(state);
            await ReportAsync(auth, manifest, state, build, arch, error, ct);
        }

        SaveState(state);
        await ReportAsync(auth, manifest, state, build, arch, error, ct);
        return manifest.CheckEveryMin;
    }

    private sealed record Outcome(string Result, long ExitCode, string Detail);

    private static bool SameSha(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool Final(string result) => result is "installed" or "already_installed" or "not_applicable";

    /// <summary>New file, or a failed one that may be tried again (2 h apart, 3 tries).</summary>
    private static bool ShouldTry(State state, string sha)
    {
        if (!state.Files.TryGetValue(sha, out var fs)) return true;
        if (Final(fs.Result)) return false;
        return fs.Tries < MaxTries && DateTimeOffset.UtcNow - fs.At >= RetryFailedAfter;
    }

    private static void Record(State state, UpdateFile f, Outcome r)
    {
        state.Files.TryGetValue(f.Sha256, out var prev);
        state.Files[f.Sha256] = new FileState
        {
            Name = f.Name, Kind = f.Kind, Kb = f.Kb ?? "", Result = r.Result, ExitCode = r.ExitCode,
            Detail = r.Detail, Tries = (prev?.Tries ?? 0) + 1, At = DateTimeOffset.UtcNow,
        };
    }

    // ─── Defender definitions ───────────────────────────────────────────────

    /// <summary>null = the server is busy (try again next pass, not counted as a try).</summary>
    private async Task<Outcome?> InstallDefenderAsync((string ServerUrl, string Token) auth, UpdateFile f, CancellationToken ct)
    {
        var before = await Task.Run(DefenderGuard.ReadStatus, ct);
        if (!before.Available)
            return new Outcome("not_applicable", 0, "Microsoft Defender is not available on this PC");

        var (path, err, serverBusy) = await DownloadAsync(auth, f, ct);
        if (serverBusy) return null;
        if (path == null) return new Outcome("failed", 0, err);
        try
        {
            var sig = MicrosoftSignature.Check(path);
            if (sig != MicrosoftSignature.Verdict.Microsoft)
                return new Outcome("failed", 0, $"The definition package is not signed by Microsoft ({sig}) — not run");

            _log.LogInformation("OS updates: installing Defender definitions {Name}", f.Name);
            var code = await RunAsync(path, [], DefenderLimit, ct);
            var after = await Task.Run(DefenderGuard.ReadStatus, ct);
            if (code != 0)
                return new Outcome("failed", code, code == 1460
                    ? "The definition installer did not finish in 20 minutes"
                    : $"The definition installer ended with code {code}");
            var detail = after.SignatureVersion == before.SignatureVersion
                ? $"Definitions stay at {after.SignatureVersion} (the PC already had this version or a newer one)"
                : $"Definitions {before.SignatureVersion} → {after.SignatureVersion}";
            _log.LogInformation("OS updates: Defender definitions done — {Detail}", detail);
            return new Outcome(after.SignatureVersion == before.SignatureVersion ? "already_installed" : "installed", 0, detail);
        }
        finally
        {
            TryDelete(path);
        }
    }

    // ─── Windows updates (.msu) ─────────────────────────────────────────────

    // wusa.exe / Windows Update Agent result codes.
    private const long RebootRequired = 3010;                 // ERROR_SUCCESS_REBOOT_REQUIRED
    private const long RebootInitiated = 1641;
    private const long AlreadyInstalled = 0x00240006;         // WU_S_ALREADY_INSTALLED
    private const long NotApplicable = unchecked((int)0x80240017); // WU_E_NOT_APPLICABLE
    private const long ServiceDisabled = unchecked((int)0x80070422);

    /// <summary>null = server busy. Result "" = could not start now (no try counted).</summary>
    private async Task<Outcome?> InstallWindowsUpdateAsync((string ServerUrl, string Token) auth, UpdateFile f, CancellationToken ct)
    {
        // The update is unpacked next to the download and into the component store: keep 3× its size
        // + 2 GB free on the Windows drive, else Windows can run out of space half-way.
        try
        {
            var sys = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
            var need = f.Size * 3 + 2L * 1024 * 1024 * 1024;
            if (sys.AvailableFreeSpace < need)
                return new Outcome("", 0,
                    $"Not enough free space on {sys.Name} for {f.Name}: {sys.AvailableFreeSpace / (1024 * 1024)} MB free, {need / (1024 * 1024)} MB needed");
        }
        catch { /* cannot measure: let Windows decide */ }

        var (path, err, serverBusy) = await DownloadAsync(auth, f, ct);
        if (serverBusy) return null;
        if (path == null) return new Outcome("failed", 0, err);
        try
        {
            // A wrong or tampered signature is refused here. A package format this check cannot
            // read is left to Windows: wusa verifies Microsoft's signature before installing.
            var sig = MicrosoftSignature.Check(path);
            if (sig is MicrosoftSignature.Verdict.Invalid or MicrosoftSignature.Verdict.OtherSigner)
                return new Outcome("failed", 0, $"The update file is not a genuine Microsoft package ({sig}) — not installed");

            _log.LogInformation("OS updates: installing {Name} ({Kb})", f.Name, f.Kb);
            var wusa = Path.Combine(Environment.SystemDirectory, "wusa.exe");
            var code = (long)await RunAsync(wusa, [path, "/quiet", "/norestart"], WindowsUpdateLimit, ct);
            _log.LogInformation("OS updates: {Name} → wusa exit {Code} (0x{Hex:X8})", f.Name, code, (int)code);
            return code switch
            {
                0 => new Outcome("installed", code, "Installed"),
                RebootRequired or RebootInitiated => new Outcome("installed", code, "Installed — finishes at the next restart of the PC"),
                AlreadyInstalled => new Outcome("already_installed", code, "This update was already on the PC"),
                NotApplicable => new Outcome("not_applicable", code, "Windows says this update is not for this PC"),
                ServiceDisabled => new Outcome("failed", code, "The Windows Update service is disabled on this PC — it is needed to install an update file"),
                1460 => new Outcome("failed", code, "The update did not finish in 2 hours"),
                _ => new Outcome("failed", code, $"Windows refused the update (code 0x{(int)code:X8})"),
            };
        }
        finally
        {
            TryDelete(path);
        }
    }

    /// <summary>
    /// Windows' own "restart needed" markers (servicing stack / Windows Update). Read-only.
    /// </summary>
    private static bool PendingReboot()
    {
        try
        {
            foreach (var key in new[]
                     {
                         @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending",
                         @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired",
                     })
            {
                using var k = Registry.LocalMachine.OpenSubKey(key);
                if (k != null) return true;
            }
        }
        catch { /* unreadable = unknown = no */ }
        return false;
    }

    private static string OsVersionText()
    {
        var v = Environment.OSVersion.Version;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (k?.GetValue("UBR") is int ubr) return $"{v.Major}.{v.Minor}.{v.Build}.{ubr}";
        }
        catch { /* fall through */ }
        return $"{v.Major}.{v.Minor}.{v.Build}";
    }

    // ─── Process ────────────────────────────────────────────────────────────

    /// <summary>Exit code; -1 = could not start, 1460 = stopped after the time limit.</summary>
    private async Task<int> RunAsync(string exe, string[] args, TimeSpan limit, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = new Process { StartInfo = psi };
        try { proc.Start(); }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "OS updates: {Exe} did not start", Path.GetFileName(exe));
            return -1;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Service stopping: leave a running Windows update alone — ending wusa half-way is worse
            // than letting it finish; the next pass sees "already installed".
            if (ct.IsCancellationRequested) throw;
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            return 1460; // ERROR_TIMEOUT
        }
        return proc.ExitCode;
    }

    // ─── Download ───────────────────────────────────────────────────────────

    private static string StagedName(UpdateFile f) =>
        f.Sha256[..Math.Min(12, f.Sha256.Length)].ToLowerInvariant() + "-" + Path.GetFileName(f.Name);

    /// <summary>Path of the verified file, or an error; Busy = the server asked to come back later.</summary>
    private async Task<(string? Path, string Error, bool Busy)> DownloadAsync(
        (string ServerUrl, string Token) auth, UpdateFile f, CancellationToken ct)
    {
        Directory.CreateDirectory(StageDir);
        var dest = Path.Combine(StageDir, StagedName(f));
        var part = dest + ".part";
        var url = $"{auth.ServerUrl}/api/v1/machines/self/os-updates/file/{f.Id}";

        for (var attempt = 1; attempt <= 6; attempt++)
        {
            long existing = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (existing > f.Size) { TryDelete(part); existing = 0; }
            if (existing < f.Size)
            {
                var http = _httpFactory.CreateClient("update-download");
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
                if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);
                try
                {
                    using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    if ((int)resp.StatusCode is 429 or 503)
                    {
                        var wait = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(60);
                        if (attempt >= 3) return (null, "", true);
                        await Task.Delay(wait > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : wait, ct);
                        continue;
                    }
                    if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                        return (null, "The file is no longer on the server", false);
                    if (resp.StatusCode != System.Net.HttpStatusCode.PartialContent) resp.EnsureSuccessStatusCode();
                    var append = resp.StatusCode == System.Net.HttpStatusCode.PartialContent && existing > 0;
                    await using var src = await resp.Content.ReadAsStreamAsync(ct);
                    await using var dst = new FileStream(part, append ? FileMode.Append : FileMode.Create,
                        FileAccess.Write, FileShare.None, 256 * 1024);
                    await src.CopyToAsync(dst, 256 * 1024, ct);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException ||
                                           (ex is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    // Connection dropped: the next attempt continues from what is on disk.
                    _log.LogDebug(ex, "OS updates: download of {Name} interrupted (attempt {N})", f.Name, attempt);
                    await Task.Delay(TimeSpan.FromSeconds(10 * attempt), ct);
                    continue;
                }
            }

            if (new FileInfo(part).Length != f.Size || !SameSha(await Sha256Async(part, ct), f.Sha256))
            {
                // The file was replaced on the server during the download, or the copy is damaged.
                TryDelete(part);
                if (attempt >= 2) return (null, "The downloaded file does not match the server's file (size / SHA-256)", false);
                continue;
            }
            File.Move(part, dest, overwrite: true);
            return (dest, "", false);
        }
        return (null, "The download kept breaking off", false);
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
    }

    /// <summary>Removes leftovers; keeps only a half-finished download of a file still offered.</summary>
    private static void CleanStageDir(HashSet<string> offeredShas)
    {
        try
        {
            if (!Directory.Exists(StageDir)) return;
            var keep = offeredShas.Select(s => s[..Math.Min(12, s.Length)].ToLowerInvariant()).ToHashSet();
            foreach (var p in Directory.EnumerateFiles(StageDir))
            {
                var name = Path.GetFileName(p);
                var prefix = name.Split('-')[0];
                if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && keep.Contains(prefix)) continue;
                TryDelete(p);
            }
        }
        catch { /* best effort */ }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* in use: removed on a later pass */ }
    }

    // ─── Server ─────────────────────────────────────────────────────────────

    private async Task<Manifest?> GetManifestAsync((string ServerUrl, string Token) auth, int build, string family,
        string arch, CancellationToken ct)
    {
        try
        {
            var client = _httpFactory.CreateClient("dlp");
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"{auth.ServerUrl}/api/v1/machines/self/os-updates/manifest?build={build}&family={family}&arch={arch}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null; // 404 = server without this feature
            return await resp.Content.ReadFromJsonAsync<Manifest>(JsonOpts, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogDebug(ex, "OS updates: manifest fetch failed");
            return null;
        }
    }

    private string _lastReport = "";
    private DateTimeOffset _lastReportAt = DateTimeOffset.MinValue;

    private async Task ReportAsync((string ServerUrl, string Token) auth, Manifest manifest, State state,
        int build, string arch, string error, CancellationToken ct)
    {
        try
        {
            var av = await Task.Run(DefenderGuard.ReadStatus, ct);
            var windows = manifest.Windows ?? [];
            bool Done(string sha) => state.Files.TryGetValue(sha, out var fs) && Final(fs.Result);
            bool GaveUp(string sha) => state.Files.TryGetValue(sha, out var fs) && fs.Result == "failed" && fs.Tries >= MaxTries;
            var pending = windows.Count(f => !Done(f.Sha256) && !GaveUp(f.Sha256));
            if (manifest.Defender is { } d && !SameSha(state.DefenderSha, d.Sha256) && !Done(d.Sha256) && !GaveUp(d.Sha256))
                pending++;
            var payload = new
            {
                osVersion = OsVersionText(),
                osBuild = build.ToString(),
                arch,
                signatureVersion = av.Available ? av.SignatureVersion : "",
                signatureUpdatedAt = av.Available ? av.SignatureUpdatedAt?.UtcDateTime : null,
                defenderSha = state.DefenderSha,
                defenderInstalledAt = state.DefenderInstalledAt?.UtcDateTime,
                sourceRev = manifest.Rev ?? "",
                pendingUpdates = pending,
                failedUpdates = state.Files.Values.Count(f => f.Result == "failed"),
                pendingReboot = PendingReboot(),
                error,
                installs = state.Files.Select(kv => new
                {
                    sha256 = kv.Key.ToLowerInvariant(), name = kv.Value.Name, kind = kv.Value.Kind, kb = kv.Value.Kb,
                    result = kv.Value.Result, exitCode = kv.Value.ExitCode, detail = kv.Value.Detail,
                }).ToArray(),
            };
            // Unchanged state: tell the server once an hour that it is still true, not every pass.
            var json = JsonSerializer.Serialize(payload);
            if (json == _lastReport && DateTimeOffset.UtcNow - _lastReportAt < TimeSpan.FromHours(1)) return;

            var client = _httpFactory.CreateClient("dlp");
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/os-updates/report")
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
            using var resp = await client.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                _lastReport = json;
                _lastReportAt = DateTimeOffset.UtcNow;
            }
            else
            {
                _log.LogDebug("OS updates: report answered {Code}", (int)resp.StatusCode);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogDebug(ex, "OS updates: report failed");
        }
    }

    // ─── State ──────────────────────────────────────────────────────────────

    private static State LoadState()
    {
        try
        {
            if (File.Exists(StatePath))
            {
                var s = JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath), JsonOpts) ?? new State();
                s.Files = new Dictionary<string, FileState>(s.Files ?? [], StringComparer.OrdinalIgnoreCase);
                return s;
            }
        }
        catch { /* unreadable: start over (Windows answers "already installed" for what was done) */ }
        return new State();
    }

    private void SaveState(State s)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            var tmp = StatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s));
            File.Move(tmp, StatePath, overwrite: true);
        }
        catch (Exception ex) { _log.LogDebug(ex, "OS updates: state not saved"); }
    }
}

/// <summary>Wakes <see cref="OsUpdateWorker"/> for an immediate pass (web "Update signatures").</summary>
internal static class OsUpdateSignals
{
    private static readonly SemaphoreSlim Wake = new(0, 1);

    public static void Request()
    {
        try { Wake.Release(); } catch (SemaphoreFullException) { /* already asked */ }
    }

    public static async Task WaitAsync(TimeSpan max, CancellationToken ct)
    {
        try { await Wake.WaitAsync(max, ct); }
        catch (OperationCanceledException) { /* the worker loop sees the token */ }
    }
}

/// <summary>
/// Authenticode check that works without internet (no revocation download): is the file signed,
/// is the signature intact and chained to a root this Windows trusts, and is the signer Microsoft.
/// </summary>
internal static class MicrosoftSignature
{
    public enum Verdict
    {
        /// <summary>Valid signature, signer is Microsoft Corporation.</summary>
        Microsoft,
        /// <summary>Valid signature of somebody else.</summary>
        OtherSigner,
        /// <summary>Signature broken, not trusted, or the file was changed after signing.</summary>
        Invalid,
        /// <summary>No signature this check can read (unsigned, or a package format without one).</summary>
        Unreadable,
    }

    public static Verdict Check(string path)
    {
        if (!OperatingSystem.IsWindows()) return Verdict.Unreadable;
        int hr;
        try { hr = Verify(path); }
        catch { return Verdict.Unreadable; }
        const int TrustNoSignature = unchecked((int)0x800B0100);
        const int TrustSubjectFormUnknown = unchecked((int)0x800B0003);
        const int TrustProviderUnknown = unchecked((int)0x800B0001);
        if (hr is TrustNoSignature or TrustSubjectFormUnknown or TrustProviderUnknown) return Verdict.Unreadable;
        if (hr != 0) return Verdict.Invalid;
        try
        {
#pragma warning disable SYSLIB0057 // the signer certificate of a signed file: no replacement API reads it
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            // The chain was verified above against the roots this Windows trusts; the organisation in a
            // trusted certificate is checked by its issuer. (The name differs per product: ".NET",
            // "Microsoft Windows", "Microsoft Corporation" — the organisation does not.)
            var microsoft = (cert.Subject ?? "").Split(',')
                .Any(part => part.Trim().Equals("O=Microsoft Corporation", StringComparison.OrdinalIgnoreCase));
            return microsoft ? Verdict.Microsoft : Verdict.OtherSigner;
        }
        catch
        {
            return Verdict.Invalid;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public int cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public int cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public int dwUIChoice;
        public int fdwRevocationChecks;
        public int dwUnionChoice;
        public IntPtr pFile;
        public int dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public int dwProvFlags;
        public int dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    private static int Verify(string path)
    {
        const int WTD_UI_NONE = 2, WTD_REVOKE_NONE = 0, WTD_CHOICE_FILE = 1;
        const int WTD_STATEACTION_VERIFY = 1, WTD_STATEACTION_CLOSE = 2;
        const int WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000; // never go to the network (the PC has none)
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2

        var file = new WINTRUST_FILE_INFO { cbStruct = Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = path };
        var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(file, pFile, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = WTD_REVOKE_NONE,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = pFile,
                dwStateAction = WTD_STATEACTION_VERIFY,
                dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL,
            };
            var hr = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            data.dwStateAction = WTD_STATEACTION_CLOSE;
            WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            return hr;
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile);
            Marshal.FreeHGlobal(pFile);
        }
    }
}
