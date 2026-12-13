using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AlphaAITracker.Service;

/// <summary>
/// Installs the vendor drivers on a PC that was installed through OS Deployment and is already
/// running Windows (server: GET /api/v1/machines/self/driver-plan, POST …/driver-report).
/// <list type="bullet">
/// <item>Only PCs the server lists (installed through OS Deployment) get a plan; any other PC
///   gets <c>eligible: false</c> and nothing happens.</item>
/// <item>Connects to the server's read-only Windows share and, per package, runs
///   <c>pnputil /add-driver &lt;share&gt;\alpha-drivers\&lt;pkg&gt;\*.inf /subdirs /install</c>:
///   Windows' own silent tool, no vendor installer that can wait for a click. Each package has a
///   20-minute limit; a stuck pnputil is killed and reported as failed.</item>
/// <item>Progress goes to the server after every package (shown live on the OS Deployment page).
///   Finished packages are remembered under ProgramData; failed ones are retried every 30 min,
///   at most 3 times per package and plan version.</item>
/// </list>
/// </summary>
public sealed class DriverInstallWorker : BackgroundService
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan PackageLimit = TimeSpan.FromMinutes(20);
    private const int MaxTries = 3;

    private readonly DlpConfig _cfg;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<DriverInstallWorker> _log;

    public DriverInstallWorker(DlpConfig cfg, IHttpClientFactory httpFactory, ILogger<DriverInstallWorker> log)
    {
        _cfg = cfg;
        _httpFactory = httpFactory;
        _log = log;
    }

    private sealed record Package(string Name, string File, string Label);
    private sealed record Plan(bool Eligible, string? Version, string? Share, string? User, string? Password,
        string? Folder, Package[]? Packages);

    /// <summary>What this PC already did for a plan version: package file → tries, ok.</summary>
    private sealed class State
    {
        public string Version { get; set; } = "";
        public Dictionary<string, bool> Ok { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> Tries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static string StatePath => Path.Combine(DlpDataPaths.DlpRoot, "drivers-installed.json");

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { await Task.Delay(TimeSpan.FromMinutes(3), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { _log.LogWarning(ex, "Drivers: check failed"); }
            try { await Task.Delay(CheckEvery, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        if (RemoteUninstall.Active || UpdatePaths.IsUpdateInProgress()) return;
        var auth = MachineAccountWorker.CurrentMachineAuth(_cfg);
        if (auth == null) return;
        var plan = await GetPlanAsync(auth.Value, ct);
        if (plan is not { Eligible: true } || plan.Packages is not { Length: > 0 } ||
            string.IsNullOrWhiteSpace(plan.Share) || string.IsNullOrWhiteSpace(plan.Version)) return;

        var state = LoadState();
        if (state.Version != plan.Version) state = new State { Version = plan.Version };
        var todo = plan.Packages.Where(p => !state.Ok.GetValueOrDefault(p.File) && state.Tries.GetValueOrDefault(p.File) < MaxTries).ToList();
        if (todo.Count == 0) return;

        var share = plan.Share.TrimEnd('\\');
        var connectErr = ConnectShare(share, plan.User ?? "", plan.Password ?? "");
        if (connectErr != 0)
        {
            _log.LogWarning("Drivers: cannot open {Share} (error {Err})", share, connectErr);
            return;
        }
        try
        {
            var n = plan.Packages.Length;
            var done = plan.Packages.Count(p => state.Ok.GetValueOrDefault(p.File));
            _log.LogInformation("Drivers: installing {Count} package(s) from {Share}", todo.Count, share);
            foreach (var p in todo)
            {
                ct.ThrowIfCancellationRequested();
                await ReportAsync(auth.Value, new { n, i = done, cur = p.File }, ct);
                var dir = Path.Combine(share, plan.Folder ?? "alpha-drivers", p.Name);
                var code = await RunPnpUtilAsync(dir, ct);
                state.Tries[p.File] = state.Tries.GetValueOrDefault(p.File) + 1;
                var ok = code is 0 or 3010 or 1641 or 259;
                state.Ok[p.File] = ok;
                done++;
                _log.LogInformation("Drivers: {Label} → exit {Code}", p.Label, code);
                await ReportAsync(auth.Value, new { n, i = done, last = p.File, code }, ct);
                SaveState(state);
            }
        }
        finally
        {
            DisconnectShare(share);
        }
    }

    /// <summary>pnputil exit code; -1 = could not start, 1460 = killed after the time limit.</summary>
    private async Task<int> RunPnpUtilAsync(string dir, CancellationToken ct)
    {
        var pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
        var psi = new ProcessStartInfo(pnputil)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("/add-driver");
        psi.ArgumentList.Add(Path.Combine(dir, "*.inf"));
        psi.ArgumentList.Add("/subdirs");
        psi.ArgumentList.Add("/install");
        using var proc = new Process { StartInfo = psi };
        try { proc.Start(); }
        catch (Exception ex) { _log.LogWarning(ex, "Drivers: pnputil did not start"); return -1; }
        var outTask = proc.StandardOutput.ReadToEndAsync(ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(PackageLimit);
        try
        {
            await proc.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            if (ct.IsCancellationRequested) throw;
            _log.LogWarning("Drivers: pnputil for {Dir} took over {Min} min, stopped", dir, PackageLimit.TotalMinutes);
            return 1460; // ERROR_TIMEOUT
        }
        try
        {
            var text = (await outTask) + (await errTask);
            var tail = text.Length > 600 ? text[^600..] : text;
            _log.LogDebug("Drivers: pnputil {Dir}: {Out}", dir, tail);
        }
        catch { /* output is only for the log */ }
        return proc.ExitCode;
    }

    // ─── Server ─────────────────────────────────────────────────────────────

    private async Task<Plan?> GetPlanAsync((string ServerUrl, string Token) auth, CancellationToken ct)
    {
        try
        {
            var client = _httpFactory.CreateClient("dlp");
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{auth.ServerUrl}/api/v1/machines/self/driver-plan");
            req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null; // older server
            return await resp.Content.ReadFromJsonAsync<Plan>(JsonOpts, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug(ex, "Drivers: plan fetch failed");
            return null;
        }
    }

    private async Task ReportAsync((string ServerUrl, string Token) auth, object report, CancellationToken ct)
    {
        try
        {
            var client = _httpFactory.CreateClient("dlp");
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/driver-report")
            {
                Content = JsonContent.Create(report),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
            using var resp = await client.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug(ex, "Drivers: report failed");
        }
    }

    // ─── State ──────────────────────────────────────────────────────────────

    private static State LoadState()
    {
        try
        {
            if (File.Exists(StatePath))
                return JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath), JsonOpts) ?? new State();
        }
        catch { /* unreadable: start over */ }
        return new State();
    }

    private void SaveState(State s)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            File.WriteAllText(StatePath, JsonSerializer.Serialize(s));
        }
        catch (Exception ex) { _log.LogDebug(ex, "Drivers: state not saved"); }
    }

    // ─── Share connection (credentials never on a command line) ────────────

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCE
    {
        public int dwScope;
        public int dwType;
        public int dwDisplayType;
        public int dwUsage;
        public string? lpLocalName;
        public string lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NETRESOURCE res, string? password, string? user, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(string name, int flags, bool force);

    private const int RESOURCETYPE_DISK = 1;
    private const int ERROR_SESSION_CREDENTIAL_CONFLICT = 1219;

    private static int ConnectShare(string share, string user, string password)
    {
        var res = new NETRESOURCE { dwType = RESOURCETYPE_DISK, lpRemoteName = share };
        var err = WNetAddConnection2(ref res, password, user, 0);
        if (err == ERROR_SESSION_CREDENTIAL_CONFLICT)
        {
            WNetCancelConnection2(share, 0, true);
            err = WNetAddConnection2(ref res, password, user, 0);
        }
        return err;
    }

    private static void DisconnectShare(string share)
    {
        try { WNetCancelConnection2(share, 0, true); } catch { /* best effort */ }
    }
}
