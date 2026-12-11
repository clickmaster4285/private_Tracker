using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AlphaAITracker.Service;

/// <summary>
/// PC Backup (server migration 108). Every <c>intervalDays</c> (web /backups) the service backs up
/// every fixed NTFS / ReFS partition with restic (shipped as <c>Service\tools\restic.exe</c>):
/// <list type="bullet">
/// <item><c>--use-fs-snapshot</c> = a VSS snapshot, so open / locked files (Outlook PST, databases)
///   are read consistently. Needs SYSTEM, which this service is.</item>
/// <item>restic splits files into chunks and uploads only chunks the server does not have yet:
///   after the first run every backup is incremental, yet each snapshot restores as a full copy.</item>
/// <item>The repository lives on the API server (<c>/api/v1/backup/repo/</c>, Basic auth with this
///   PC's machine token) and is append-only for the PC; old snapshots are pruned by the server.</item>
/// </list>
/// Also runs the web's "Backup now" and "Restore to PC" machine commands (handed over by
/// <see cref="MachineAccountWorker"/> through <see cref="BackupSignals"/>). Windows only.
/// </summary>
public sealed class BackupWorker : BackgroundService
{
    internal static string ResticPath => Path.Combine(AppContext.BaseDirectory, "tools", "restic.exe");

    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(2);
    private static readonly TimeSpan MaxRun = TimeSpan.FromHours(23);

    private readonly DlpConfig _cfg;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<BackupWorker> _log;
    private DateTimeOffset _lastFailureAt = DateTimeOffset.MinValue;

    public BackupWorker(DlpConfig cfg, IHttpClientFactory httpFactory, ILogger<BackupWorker> log)
    {
        _cfg = cfg;
        _httpFactory = httpFactory;
        _log = log;
    }

    /// <summary><c>Drives</c> = the drives an admin chose on the web; null = not chosen yet (no backup).</summary>
    private sealed record BackupConfig(bool Enabled, int IntervalDays, int UploadKbps, string[]? Excludes,
        string RepoPath, string RepoPassword, bool RepoReady, DateTimeOffset? LastBackupAt, string[]? Drives = null);

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { await Task.Delay(TimeSpan.FromMinutes(2), ct); } catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Backup: check failed");
            }
            await BackupSignals.WaitAsync(CheckEvery, ct);
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (RemoteUninstall.Active || UpdatePaths.IsUpdateInProgress()) return;
        var auth = MachineAccountWorker.CurrentMachineAuth(_cfg);
        if (auth == null) return;

        var restore = BackupSignals.TakeRestore();
        var forced = BackupSignals.TakeBackupNow();
        var cfg = await GetConfigAsync(auth.Value, ct);
        if (cfg == null)
        {
            if (restore != null) BackupSignals.Report(restore.CommandId, "failed", "Backup settings unavailable from the server");
            return;
        }
        if (!File.Exists(ResticPath))
        {
            const string msg = "restic.exe is missing from the install folder";
            _log.LogWarning("Backup: {Msg} ({Path})", msg, ResticPath);
            if (restore != null) BackupSignals.Report(restore.CommandId, "failed", msg);
            if (forced || cfg.Enabled) await ReportAsync(auth.Value, Failed(DateTimeOffset.UtcNow, msg), ct);
            return;
        }

        await ReportDrivesAsync(auth.Value, ct);

        if (restore != null)
        {
            var err = await RestoreAsync(auth.Value, cfg, restore, ct);
            BackupSignals.Report(restore.CommandId, err == null ? "applied" : "failed", err ?? "");
        }

        if (forced && (cfg.Drives == null || cfg.Drives.Length == 0))
        {
            await ReportAsync(auth.Value, Failed(DateTimeOffset.UtcNow,
                "No drives chosen for this PC — pick the drives to back up on the web (PC Backups → Drives) first"), ct);
            return;
        }
        if (forced || IsDue(cfg))
            await BackupAsync(auth.Value, cfg, ct);
    }

    private string _lastDrivesSent = "";
    private DateTimeOffset _lastDrivesAt = DateTimeOffset.MinValue;

    /// <summary>Tells the server which drives this PC has (on change, else every 6 h).</summary>
    private async Task ReportDrivesAsync((string ServerUrl, string Token) auth, CancellationToken ct)
    {
        var sys = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var drives = new List<object>();
        foreach (var d in FixedDrives())
        {
            try
            {
                var di = new DriveInfo(d.Root);
                drives.Add(new
                {
                    root = d.Root, label = di.VolumeLabel ?? "", fileSystem = di.DriveFormat ?? "",
                    totalBytes = di.TotalSize, freeBytes = di.TotalFreeSpace,
                    system = d.Root.Equals(sys, StringComparison.OrdinalIgnoreCase),
                });
            }
            catch { /* drive vanished */ }
        }
        var json = JsonSerializer.Serialize(drives);
        // Free space changes all the time; resend only when the drive SET changed or 6 h passed.
        var key = string.Join("|", FixedDrives().Select(d => d.Root));
        if (key == _lastDrivesSent && DateTimeOffset.UtcNow - _lastDrivesAt < TimeSpan.FromHours(6)) return;
        try
        {
            var client = _httpFactory.CreateClient("dlp");
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/backup/drives")
            {
                Content = new StringContent($"{{\"drives\":{json}}}", Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
            using var resp = await client.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                _lastDrivesSent = key;
                _lastDrivesAt = DateTimeOffset.UtcNow;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug(ex, "Backup: drive report failed");
        }
    }

    private bool IsDue(BackupConfig cfg)
    {
        if (!cfg.Enabled || cfg.Drives == null || cfg.Drives.Length == 0) return false; // admin picks drives first
        if (DateTimeOffset.UtcNow - _lastFailureAt < RetryAfterFailure) return false;
        if (cfg.LastBackupAt is { } last &&
            DateTimeOffset.UtcNow - last < TimeSpan.FromDays(Math.Max(1, cfg.IntervalDays)))
            return false;
        // Scheduled runs wait for mains power on a laptop; "Backup now" does not.
        return !OnBattery();
    }

    // ─── Server calls ───────────────────────────────────────────────────────

    private async Task<BackupConfig?> GetConfigAsync((string ServerUrl, string Token) auth, CancellationToken ct)
    {
        try
        {
            var client = _httpFactory.CreateClient("dlp");
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{auth.ServerUrl}/api/v1/machines/self/backup/config");
            req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _log.LogDebug("Backup: config answered {Code}", (int)resp.StatusCode);
                return null; // older API without backups, or not registered yet
            }
            return await resp.Content.ReadFromJsonAsync<BackupConfig>(JsonOpts, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug(ex, "Backup: config fetch failed");
            return null;
        }
    }

    private async Task ReportAsync((string ServerUrl, string Token) auth, object report, CancellationToken ct)
    {
        try
        {
            var client = _httpFactory.CreateClient("dlp");
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/backup/report")
            {
                Content = JsonContent.Create(report),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                _log.LogWarning("Backup: report answered {Code}", (int)resp.StatusCode);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Backup: report failed");
        }
    }

    private static object Failed(DateTimeOffset started, string error) => new
    {
        status = "failed", startedAt = started, endedAt = DateTimeOffset.UtcNow, error,
    };

    // ─── restic ─────────────────────────────────────────────────────────────

    private string CacheDir => Path.Combine(DlpDataPaths.DlpRoot, "backup", "cache");

    private ProcessStartInfo Restic((string ServerUrl, string Token) auth, BackupConfig cfg, IEnumerable<string> args) =>
        Restic(auth, cfg.RepoPath, cfg.RepoPassword, args);

    private ProcessStartInfo Restic((string ServerUrl, string Token) auth, string repoPath, string repoPassword, IEnumerable<string> args)
    {
        var baseUri = new Uri(auth.ServerUrl.TrimEnd('/') + "/");
        var repoUri = new UriBuilder(new Uri(baseUri, repoPath.TrimStart('/')))
        {
            UserName = "pc",
            Password = auth.Token, // mach_tok_<hex>: URL-safe as is
        };
        var psi = new ProcessStartInfo(ResticPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["RESTIC_REPOSITORY"] = "rest:" + repoUri.Uri.AbsoluteUri;
        psi.Environment["RESTIC_PASSWORD"] = repoPassword; // env only — never written to disk
        psi.Environment["RESTIC_CACHE_DIR"] = CacheDir;
        psi.Environment["RESTIC_PROGRESS_FPS"] = "0.016"; // one status line a minute is plenty
        return psi;
    }

    /// <summary>
    /// <paramref name="FileErrors"/> = restic's per-file JSON error lines (with --json they go to
    /// STDERR, not stdout); <paramref name="FirstFileError"/> the first of them;
    /// <paramref name="Fatal"/> the plain-text lines (e.g. "Fatal: …") that explain a failed run.
    /// </summary>
    private sealed record RunResult(int ExitCode, List<string> StdoutLines, string Stderr,
        int FileErrors = 0, string? FirstFileError = null, string Fatal = "");

    private async Task<RunResult> RunAsync(ProcessStartInfo psi, TimeSpan timeout, CancellationToken ct)
    {
        Directory.CreateDirectory(CacheDir);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("restic did not start");
        try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* already exited */ }
        var lines = new List<string>();
        var err = new StringBuilder();
        var fatal = new StringBuilder();
        var fileErrors = 0;
        string? firstFileError = null;
        var outTask = Task.Run(async () =>
        {
            while (await p.StandardOutput.ReadLineAsync(ct) is { } l)
                if (!l.Contains("\"message_type\":\"status\"")) lock (lines) lines.Add(l); // keep summaries / errors
        }, ct);
        var errTask = Task.Run(async () =>
        {
            while (await p.StandardError.ReadLineAsync(ct) is { } l)
            {
                if (l.Contains("\"message_type\":\"error\""))
                {
                    fileErrors++;
                    firstFileError ??= l;
                    continue; // thousands of these must not push the real reason out of the buffer
                }
                if (fatal.Length < 4_000 && !string.IsNullOrWhiteSpace(l)) fatal.AppendLine(l);
                if (err.Length < 16_000) err.AppendLine(l);
            }
        }, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* gone */ }
            if (ct.IsCancellationRequested) throw;
            return new RunResult(-1, lines, "timed out after " + timeout, fileErrors, firstFileError, "timed out after " + timeout);
        }
        try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromSeconds(10), ct); } catch { /* drained enough */ }
        return new RunResult(p.ExitCode, lines, err.ToString(), fileErrors, firstFileError, fatal.ToString());
    }

    private async Task<bool> EnsureRepoAsync((string ServerUrl, string Token) auth, BackupConfig cfg, CancellationToken ct)
    {
        if (cfg.RepoReady) return true;
        var r = await RunAsync(Restic(auth, cfg, ["init"]), TimeSpan.FromMinutes(5), ct);
        if (r.ExitCode == 0 || r.Stderr.Contains("already", StringComparison.OrdinalIgnoreCase)) return true;
        _log.LogWarning("Backup: restic init failed ({Code}): {Err}", r.ExitCode, Trim(r.Stderr));
        return false;
    }

    internal sealed record BackupDrive(string Root, bool Vss);

    /// <summary>The present drives the admin chose ("C:\", "d:", "D" all mean D:\).</summary>
    internal static List<BackupDrive> SelectDrives(IEnumerable<BackupDrive> present, IEnumerable<string>? chosen)
    {
        if (chosen == null) return [];
        var want = chosen.Select(c => c.Trim().TrimEnd('\\', '/').TrimEnd(':').ToUpperInvariant())
            .Where(c => c.Length == 1).ToHashSet();
        return present.Where(d => want.Contains(d.Root[..1].ToUpperInvariant())).ToList();
    }

    /// <summary>
    /// Every internal partition with a drive letter (C:, D:, E: …), whatever its file system.
    /// NTFS / ReFS are read through a VSS snapshot (open / locked files included); FAT32 / exFAT
    /// have no VSS, so they are listed in <c>vss.exclude-volumes</c> and read directly.
    /// USB sticks / external disks (Removable), network and CD drives are never backed up; a locked
    /// BitLocker drive is not ready and is skipped. The system drive comes first.
    /// </summary>
    internal static List<BackupDrive> FixedDrives()
    {
        var list = new List<BackupDrive>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady || d.TotalSize <= 0) continue;
                var fs = d.DriveFormat ?? "";
                var vss = fs.Equals("NTFS", StringComparison.OrdinalIgnoreCase) ||
                          fs.Equals("ReFS", StringComparison.OrdinalIgnoreCase);
                list.Add(new BackupDrive(d.RootDirectory.FullName, vss)); // "C:\"
            }
            catch { /* drive vanished */ }
        }
        var sys = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        return list.OrderBy(x => !x.Root.Equals(sys, StringComparison.OrdinalIgnoreCase))
            .ThenBy(x => x.Root, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The web skip list as restic exclude-file lines. restic expands $VARIABLES in exclude files,
    /// so "$Recycle.Bin" became ".Bin" and never matched — every '$' is written as "$$" (a literal $).
    /// </summary>
    internal static IEnumerable<string> ExcludeFileLines(IEnumerable<string>? excludes) =>
        (excludes ?? []).Select(e => e.Trim()).Where(e => e.Length > 0).Select(e => e.Replace("$", "$$"));

    /// <summary>restic arguments for one backup run (pure, unit-tested).</summary>
    internal static List<string> BackupArgs(IReadOnlyList<BackupDrive> drives, string excludeFile, int uploadKbps, string host)
    {
        var args = new List<string> { "backup", "--json", "--iexclude-file", excludeFile,
            "--exclude-caches", "--tag", "alpha", "--host", host };
        if (drives.Any(d => d.Vss))
        {
            args.Add("--use-fs-snapshot");
            // A busy PC with several volumes can need longer than restic's 2-minute default.
            args.Add("-o"); args.Add("vss.timeout=10m");
            var noVss = drives.Where(d => !d.Vss).Select(d => d.Root).ToList();
            if (noVss.Count > 0) { args.Add("-o"); args.Add("vss.exclude-volumes=" + string.Join(';', noVss)); }
        }
        if (uploadKbps > 0) { args.Add("--limit-upload"); args.Add(uploadKbps.ToString()); }
        args.AddRange(drives.Select(d => d.Root));
        return args;
    }

    private async Task BackupAsync((string ServerUrl, string Token) auth, BackupConfig cfg, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var present = FixedDrives();
        var drives = SelectDrives(present, cfg.Drives);
        if (drives.Count == 0)
        {
            await ReportAsync(auth, Failed(started, cfg.Drives is { Length: > 0 }
                ? "The chosen drive(s) " + string.Join(" ", cfg.Drives) + " are not on this PC any more — choose drives again on the web"
                : "No drives chosen for this PC"), ct);
            return;
        }
        var driveList = string.Join(" ", drives.Select(d => d.Root));
        if (!await EnsureRepoAsync(auth, cfg, ct))
        {
            _lastFailureAt = DateTimeOffset.UtcNow;
            await ReportAsync(auth, Failed(started, "Could not create the backup repository on the server"), ct);
            return;
        }

        var excludeFile = Path.Combine(DlpDataPaths.DlpRoot, "backup", "excludes.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(excludeFile)!);
        await File.WriteAllLinesAsync(excludeFile, ExcludeFileLines(cfg.Excludes), ct);

        var args = BackupArgs(drives, excludeFile, cfg.UploadKbps, Environment.MachineName);

        _log.LogInformation("Backup: starting ({Drives})", driveList);
        await ReportAsync(auth, new { status = "running", startedAt = started }, ct);
        RunResult r;
        try
        {
            r = await RunAsync(Restic(auth, cfg, args), MaxRun, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Service stopping (update, restart, shutdown): say so, or the web shows "running" forever.
            using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await ReportAsync(auth, Failed(started, "Interrupted: the Alpha service stopped (update, restart or shutdown). It starts again on the next check."), quick.Token);
            throw;
        }

        // Exit 0 = done, 3 = snapshot made but some files could not be read, else = failed.
        var summary = r.StdoutLines.Select(TryParse).LastOrDefault(e => e?.GetProperty("message_type").GetString() == "summary");
        var fileErrors = r.FileErrors;
        var firstError = r.FirstFileError == null ? null : TryParse(r.FirstFileError);
        string status = r.ExitCode switch { 0 => "ok", 3 => "partial", _ => "failed" };
        if (summary == null && status != "failed") status = "failed";

        if (status == "failed")
        {
            _lastFailureAt = DateTimeOffset.UtcNow;
            var reason = Trim(r.Fatal);
            if (string.IsNullOrWhiteSpace(reason))
                reason = summary == null && r.ExitCode is 0 or 3 ? "restic finished without a summary" : "no message from restic";
            var msg = $"restic exit {r.ExitCode}: {reason}" +
                      (fileErrors > 0 ? $" — also {fileErrors} unreadable file(s){ErrText(firstError)}" : "");
            _log.LogWarning("Backup failed: {Err}", msg);
            await ReportAsync(auth, Failed(started, msg), ct);
            return;
        }

        var s = summary!.Value;
        long L(string n) => s.TryGetProperty(n, out var v) && v.TryGetInt64(out var x) ? x : 0;
        var report = new
        {
            status,
            snapshotId = s.TryGetProperty("snapshot_id", out var sid) ? sid.GetString() : "",
            startedAt = started,
            endedAt = DateTimeOffset.UtcNow,
            filesNew = L("files_new"),
            filesChanged = L("files_changed"),
            filesTotal = L("total_files_processed"),
            bytesAdded = L("data_added_packed") > 0 ? L("data_added_packed") : L("data_added"),
            bytesTotal = L("total_bytes_processed"),
            errors = fileErrors,
            drives = driveList,
            error = status != "partial" ? ""
                : fileErrors > 0 ? $"{fileErrors} file(s) could not be read" + ErrText(firstError)
                : "Some items could not be read: " + Trim(r.Fatal),
        };
        _lastFailureAt = DateTimeOffset.MinValue;
        _log.LogInformation("Backup {Status}: snapshot {Snap}, {Added} new bytes, {Errors} unreadable file(s)",
            status, report.snapshotId, report.bytesAdded, fileErrors);
        await ReportAsync(auth, report, ct);
    }

    private static string ErrText(JsonElement? e)
    {
        if (e is not { } el) return "";
        var item = el.TryGetProperty("item", out var i) ? i.GetString() : "";
        var msg = el.TryGetProperty("error", out var er) && er.TryGetProperty("message", out var m) ? m.GetString() : "";
        return $" (first: {item}: {msg})";
    }

    private static JsonElement? TryParse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.TryGetProperty("message_type", out _) ? doc.RootElement.Clone() : null;
        }
        catch { return null; }
    }

    private static string Trim(string s)
    {
        s = s.Trim();
        return s.Length <= 1500 ? s : s[^1500..];
    }

    // ─── Restore ────────────────────────────────────────────────────────────

    /// <summary>
    /// Restores one file or folder. target "" = C:\AlphaRestore\&lt;time&gt;\&lt;name&gt; (nothing on the PC
    /// is overwritten); "original" = back where it was; else a folder like D:\Restore.
    /// Snapshot paths look like /C/Users/bob/Documents.
    /// </summary>
    private async Task<string?> RestoreAsync((string ServerUrl, string Token) auth, BackupConfig cfg,
        BackupSignals.RestoreRequest r, CancellationToken ct)
    {
        try
        {
            var original = WindowsPathOf(r.Path);
            if (original == null) return "Invalid path " + r.Path;
            var isDrive = original.Length == 3; // "D:\"
            var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            if (isDrive && r.Target == "original" && original.Equals(sysRoot, StringComparison.OrdinalIgnoreCase))
                return "The Windows drive cannot be restored over itself while Windows is running — restore it to a folder " +
                       "(e.g. D:\\Restore) and copy back what is needed";
            if (isDrive && r.Target == "original" && !Directory.Exists(original))
                return $"Drive {original} is not on this PC — restore to a folder instead";
            var name = isDrive ? $"{original[0]}-drive" : Path.GetFileName(original.TrimEnd('\\'));
            // Another PC's backup (Windows reinstalled → new machine): read it through the one-time
            // read-only grant, with --no-lock so nothing is written into that repository.
            var imported = !string.IsNullOrEmpty(r.RepoPath) && !string.IsNullOrEmpty(r.RepoPassword);
            var repoPath = imported ? r.RepoPath! : cfg.RepoPath;
            var repoPw = imported ? r.RepoPassword! : cfg.RepoPassword;
            IEnumerable<string> A(params string[] a) => imported ? ["--no-lock", .. a] : a;
            string dest = r.Target switch
            {
                "" or null => Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\",
                    "AlphaRestore", DateTime.Now.ToString("yyyyMMdd-HHmmss"), name),
                "original" => original,
                _ => Path.Combine(r.Target, name),
            };
            _log.LogWarning("Backup: restoring {Path} from snapshot {Snap} to {Dest}", r.Path, r.SnapshotId, dest);

            if (r.Type == "file")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                var tmp = dest + ".alpharestore";
                var psi = Restic(auth, repoPath, repoPw, A("dump", r.SnapshotId, r.Path));
                using var p = Process.Start(psi) ?? throw new InvalidOperationException("restic did not start");
                var errTask = p.StandardError.ReadToEndAsync(ct);
                await using (var fs = File.Create(tmp))
                    await p.StandardOutput.BaseStream.CopyToAsync(fs, ct);
                await p.WaitForExitAsync(ct);
                var err = await errTask;
                if (p.ExitCode != 0)
                {
                    File.Delete(tmp);
                    return "restic dump failed: " + Trim(err);
                }
                File.Move(tmp, dest, overwrite: true);
                return null;
            }

            // Folder: "<snapshot>:<path>" restores the folder's contents straight into dest.
            Directory.CreateDirectory(dest);
            var res = await RunAsync(Restic(auth, repoPath, repoPw, A("restore", $"{r.SnapshotId}:{r.Path}", "--target", dest)),
                TimeSpan.FromHours(23), ct);
            // Exit 1 with "ignoring error" lines = a few attributes not restored; the files are there.
            if (res.ExitCode != 0 && !res.Stderr.Contains("Summary: Restored", StringComparison.Ordinal))
                return "restic restore failed: " + Trim(res.Stderr);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message;
        }
    }

    /// <summary>/C/Users/bob → C:\Users\bob, /D → D:\ (a whole drive). Null for anything else.</summary>
    internal static string? WindowsPathOf(string snapPath)
    {
        var parts = snapPath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 1 || parts[0].Length != 1 || !char.IsLetter(parts[0][0])) return null;
        if (parts.Any(p => p is "." or "..")) return null;
        return parts[0].ToUpperInvariant() + @":\" + string.Join('\\', parts[1..]);
    }

    // ─── Power ──────────────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    private static bool OnBattery()
    {
        try { return GetSystemPowerStatus(out var s) && s.ACLineStatus == 0; }
        catch { return false; }
    }
}

/// <summary>Hand-off between <see cref="MachineAccountWorker"/> (commands) and <see cref="BackupWorker"/>.</summary>
internal static class BackupSignals
{
    /// <summary>RepoPath / RepoPassword set = restore from ANOTHER PC's backup (one-time read-only grant).</summary>
    internal sealed record RestoreRequest(string CommandId, string SnapshotId, string Path, string Type, string Target,
        string? RepoPath = null, string? RepoPassword = null);

    private static readonly SemaphoreSlim Wake = new(0, 1);
    private static volatile bool _backupNow;
    private static readonly ConcurrentQueue<RestoreRequest> Restores = new();
    private static readonly ConcurrentQueue<(string Id, string Status, string Error)> Results = new();

    internal static void RequestBackupNow() { _backupNow = true; Poke(); }

    internal static bool TakeBackupNow()
    {
        if (!_backupNow) return false;
        _backupNow = false;
        return true;
    }

    /// <summary>Parses the restore command payload ({snapshotId, path, type, target}). False when malformed.</summary>
    internal static bool EnqueueRestore(string commandId, string? payload, out string error)
    {
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(payload ?? "");
            var root = doc.RootElement;
            string S(string n) => root.TryGetProperty(n, out var v) ? v.GetString() ?? "" : "";
            var req = new RestoreRequest(commandId, S("snapshotId"), S("path"), S("type"), S("target"),
                S("repoPath") is { Length: > 0 } rp ? rp : null, S("repoPassword") is { Length: > 0 } pw ? pw : null);
            var win = BackupWorker.WindowsPathOf(req.Path);
            if (req.SnapshotId.Length < 8 || win == null || req.Type is not ("file" or "dir") ||
                (win.Length == 3 && req.Type == "file") ||
                (req.RepoPath != null && !req.RepoPath.StartsWith("/api/v1/backup/import/", StringComparison.Ordinal)))
            {
                error = "invalid restore request";
                return false;
            }
            Restores.Enqueue(req);
            Poke();
            return true;
        }
        catch
        {
            error = "invalid restore request";
            return false;
        }
    }

    internal static RestoreRequest? TakeRestore() => Restores.TryDequeue(out var r) ? r : null;

    internal static void Report(string id, string status, string error) => Results.Enqueue((id, status, error));

    internal static IEnumerable<(string Id, string Status, string Error)> TakeResults()
    {
        while (Results.TryDequeue(out var r)) yield return r;
    }

    private static void Poke()
    {
        try { Wake.Release(); } catch (SemaphoreFullException) { /* already signalled */ }
    }

    internal static async Task WaitAsync(TimeSpan max, CancellationToken ct)
    {
        try { await Wake.WaitAsync(max, ct); } catch (OperationCanceledException) { /* stopping */ }
    }
}
