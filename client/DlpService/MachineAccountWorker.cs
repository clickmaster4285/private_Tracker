using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// PC-first registration + Windows account provisioning (server migration 090).
///
/// 1. First start: registers this PC with the server (POST /api/v1/machines/register, header
///    X-Install-Key = ALPHA_MACHINE_INSTALL_KEY) and keeps its own machine token in
///    %ProgramData%\…\dlp\machine.auth (SYSTEM + Administrators only). The PC no longer needs
///    an employee login before the server knows it.
/// 2. Every ALPHA_MACHINE_SYNC_SEC (default 60 s): sends hostname / IP addresses / MAC / OS and
///    the result of the last round, receives the accounts this PC must have, and makes the
///    local Windows accounts match:
///      present → create a standard, passwordless local account named after the employee
///                (or re-enable one Alpha created before), report its SID;
///      absent  → disable the account (profile and files are kept).
///    Only accounts whose comment carries <see cref="ManagedMarker"/> are ever touched; an
///    existing account with the same name that Alpha did not create is reported as failed.
/// 3. <see cref="RequestLoginCodeAsync"/> (pipe op "MachineAutoLogin"): exchanges the pipe
///    caller's real SID for a one-time employee-login secret.
/// </summary>
public sealed class MachineAccountWorker : BackgroundService
{
    internal const string ManagedMarker = "AlphaAI-managed";

    private volatile bool _uninstallRequested;

    private readonly DlpConfig _cfg;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<MachineAccountWorker> _logger;
    private readonly List<AccountReport> _pendingReports = new();
    private bool _loggedOff;

    public MachineAccountWorker(DlpConfig cfg, IHttpClientFactory httpFactory, ILogger<MachineAccountWorker> logger)
    {
        _cfg = cfg;
        _alertCfg = cfg; // security alerts from the pipe use the same PC token
        _httpFactory = httpFactory;
        _logger = logger;
    }

    // ─── State file ─────────────────────────────────────────────────────────

    private sealed record MachineAuth(string ServerUrl, string MachineId, string Token);

    private static string AuthPath(DlpConfig cfg) => Path.Combine(cfg.DataDir, "machine.auth");

    private static MachineAuth? LoadAuth(DlpConfig cfg)
    {
        try
        {
            var p = AuthPath(cfg);
            if (!File.Exists(p)) return null;
            return JsonSerializer.Deserialize<MachineAuth>(File.ReadAllText(p));
        }
        catch { return null; }
    }

    private static void SaveAuth(DlpConfig cfg, MachineAuth auth)
    {
        Directory.CreateDirectory(cfg.DataDir);
        var p = AuthPath(cfg);
        File.WriteAllText(p, JsonSerializer.Serialize(auth));
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var fi = new FileInfo(p);
            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, AccessControlType.Allow));
            fi.SetAccessControl(sec);
        }
        catch { /* best effort: DataDir is already locked down */ }
    }

    /// <summary>
    /// This PC's own server URL + machine token for other workers (DLP policy pull). Null until
    /// the PC is registered with the current server. Independent of who is signed in.
    /// </summary>
    internal static (string ServerUrl, string Token)? CurrentMachineAuth(DlpConfig cfg)
    {
        var a = LoadAuth(cfg);
        if (a == null || string.IsNullOrWhiteSpace(a.Token) || string.IsNullOrWhiteSpace(a.ServerUrl)) return null;
        var url = ServerUrl(cfg);
        if (string.IsNullOrWhiteSpace(url) || !string.Equals(a.ServerUrl, url, StringComparison.OrdinalIgnoreCase))
            return null; // registered with another server — MachineAccountWorker re-registers first
        return (a.ServerUrl.TrimEnd('/'), a.Token);
    }

    private static string ServerUrl(DlpConfig cfg)
    {
        var env = ServerUrlNormalizer.Normalize(Environment.GetEnvironmentVariable("ALPHA_SERVER_URL"));
        return string.IsNullOrWhiteSpace(env) ? cfg.ServerUrl : env;
    }

    private static string MachineId()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (k?.GetValue("MachineGuid") is string g && g.Length > 0) return "win-" + g.ToLowerInvariant();
        }
        catch { /* fall through */ }
        return "win-host-" + Environment.MachineName.ToLowerInvariant();
    }

    // ─── Worker loop ────────────────────────────────────────────────────────

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
        {
            _logger.LogInformation("MachineAccountWorker parked (Windows only)");
            return;
        }
        var installKey = (Environment.GetEnvironmentVariable("ALPHA_MACHINE_INSTALL_KEY") ?? "").Trim();
        // Fallback poll when not registered / no URL (not used for brief API blips).
        var everySec = int.TryParse(Environment.GetEnvironmentVariable("ALPHA_MACHINE_SYNC_SEC"), out var s) && s >= 5 ? s : 30;
        // After a network/API error, retry in seconds (not everySec) so the web stays Online.
        var failBackoffSec = 0;

        try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch { return; }

        // "This PC is alive" every 15 s, on its own loop: the server alerts after 60 s of silence,
        // and the sync below can be busy (hardware, faces, commands) for longer than that.
        _ = Task.Run(() => HeartbeatLoopAsync(ct), ct);

        while (!ct.IsCancellationRequested)
        {
            var waited = false;
            var needSlowPoll = false; // no URL / not registered — keep the long interval
            try
            {
                var auth = LoadAuth(_cfg);
                var url = ServerUrl(_cfg);
                if (string.IsNullOrWhiteSpace(url))
                {
                    LogOnce("MachineAccountWorker waiting: ALPHA_SERVER_URL is not set");
                    needSlowPoll = true;
                }
                else if (auth == null || !string.Equals(auth.ServerUrl, url, StringComparison.OrdinalIgnoreCase))
                {
                    if (installKey.Length == 0)
                    {
                        LogOnce("PC registration off: ALPHA_MACHINE_INSTALL_KEY is not set");
                        needSlowPoll = true;
                    }
                    else if (await RegisterAsync(url, installKey, ct))
                    {
                        failBackoffSec = 0;
                        continue; // sync right away
                    }
                    else
                        needSlowPoll = true;
                }
                else if (await SyncAsync(auth, ct))
                {
                    failBackoffSec = 0;
                    if (_uninstallRequested)
                    {
                        // Deliver the "applied" result first — the service is gone right after.
                        try { await SyncAsync(auth, ct); } catch { /* best effort */ }
                        var err = RemoteUninstall.Run(_cfg, _logger);
                        if (err != null) _logger.LogError("Remove tracker: {Error}", err);
                        break;
                    }
                    // Long-poll: returns at once when the web changes something for this PC,
                    // else after ~25 s — the loop then syncs again (heartbeat).
                    waited = await WaitForChangeAsync(auth, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Machine sync failed");
            }
            if (!waited)
            {
                int delaySec;
                if (needSlowPoll)
                    delaySec = everySec;
                else
                {
                    // 2 → 4 → 8 → 15 s after API/network blips (was a fixed 30 s → looked "offline").
                    failBackoffSec = failBackoffSec <= 0 ? 2 : Math.Min(15, failBackoffSec * 2);
                    delaySec = failBackoffSec;
                }
                try { await Task.Delay(TimeSpan.FromSeconds(delaySec), ct); } catch { break; }
            }
        }
    }

    /// <summary>
    /// PC shutting down / restarting (users are already signed out by now): forget the last
    /// signed-in user once more so the next boot shows the user list instead of signing the
    /// last (passwordless) employee in automatically.
    /// </summary>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            // First, while the network is still up: tell the server WHY this PC goes quiet.
            try { SendGoodbye(); } catch { /* best effort */ }
            try { FaceGate.OnShutdown(); } catch { /* best effort */ }
            try { MachineInventory.ForgetLastSignedInUser(); } catch { /* best effort */ }
        }
        return base.StopAsync(cancellationToken);
    }

    private static readonly TimeSpan HeartbeatEvery = TimeSpan.FromSeconds(15);

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        var oldServer = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var auth = LoadAuth(_cfg);
                if (auth != null && !oldServer)
                {
                    var client = _httpFactory.CreateClient("dlp");
                    using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/heartbeat");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(8));
                    using var resp = await client.SendAsync(req, cts.Token);
                    // An older server has no such route: the ~25 s sync stays the heartbeat.
                    if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) oldServer = true;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch { /* server not reachable: the next beat tries again */ }
            try { await Task.Delay(HeartbeatEvery, ct); } catch { return; }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
    private const int SM_SHUTTINGDOWN = 0x2000;

    /// <summary>
    /// Pure: why the service stops. "shutdown" = Windows is shutting down / restarting;
    /// "update" / "uninstall" = our own installer or removal stopped it; "service_stop" = the
    /// service was stopped while Windows keeps running (the security event).
    /// </summary>
    internal static string GoodbyeReason(bool windowsShuttingDown, bool uninstalling, bool updating) =>
        windowsShuttingDown ? "shutdown" : uninstalling ? "uninstall" : updating ? "update" : "service_stop";

    private void SendGoodbye()
    {
        var auth = LoadAuth(_cfg);
        if (auth == null) return;
        var uninstalling = RemoteUninstall.Active || TeardownGate.IsTrusted(_cfg.DataDir) || SetupRunning("unins");
        var updating = UpdatePaths.IsUpdateInProgress() || SetupRunning("-Setup");
        var reason = GoodbyeReason(GetSystemMetrics(SM_SHUTTINGDOWN) != 0, uninstalling, updating);
        var client = _httpFactory.CreateClient("dlp");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/goodbye")
        {
            Content = JsonContent.Create(new { reason }),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
        // Windows gives a stopping service only a few seconds: never wait longer than 3.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { using var resp = client.Send(req, cts.Token); } catch { /* network already gone */ }
        _logger.LogWarning("Service stopping: told the server \"{Reason}\"", reason);
    }

    /// <summary>Our installer ("…-Setup-x.y.z") or uninstaller ("unins000") is running.</summary>
    private static bool SetupRunning(string part)
    {
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcesses())
            {
                using (p)
                {
                    var n = p.ProcessName;
                    if (part == "unins" ? n.StartsWith("unins", StringComparison.OrdinalIgnoreCase)
                                        : n.Contains(part, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        catch { /* cannot list processes: assume not */ }
        return false;
    }

    private void LogOnce(string msg)
    {
        if (_loggedOff) return;
        _loggedOff = true;
        _logger.LogInformation("{Msg}", msg);
    }

    private async Task<bool> RegisterAsync(string url, string installKey, CancellationToken ct)
    {
        var client = _httpFactory.CreateClient("dlp");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{url}/api/v1/machines/register")
        {
            Content = JsonContent.Create(CollectInfo()),
        };
        req.Headers.Add("X-Install-Key", installKey);
        using var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("PC registration failed ({Code}): {Body}", (int)resp.StatusCode, body);
            return false;
        }
        using var doc = JsonDocument.Parse(body);
        var token = doc.RootElement.GetProperty("machineToken").GetString() ?? "";
        SaveAuth(_cfg, new MachineAuth(url, MachineId(), token));
        _logger.LogInformation("PC registered with {Url} as {MachineId}", url, MachineId());
        _loggedOff = false;
        _lastHardwareJson = _lastAccountsJson = null; // send full details on first sync
        return true;
    }

    private async Task<bool> WaitForChangeAsync(MachineAuth auth, CancellationToken ct)
    {
        try
        {
            var client = _httpFactory.CreateClient("dlp");
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/wait");
            req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(40));
            using var resp = await client.SendAsync(req, cts.Token);
            // 2xx / our timeout → sync again immediately. 5xx / connection drop during an API
            // restart must NOT park for 30 s (that made the web show Offline after every blip).
            if (resp.IsSuccessStatusCode) return true;
            if ((int)resp.StatusCode >= 500) return true;
            return false; // older server (404) → fall back to polling delay
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return true; // our own 40 s cap — just sync again
        }
        catch (HttpRequestException)
        {
            return true; // API down mid-wait — re-sync as soon as it answers
        }
    }

    // ─── Security alerts from the tracker (camera off, phone at the screen, …) ──────────

    private sealed record PendingAlert(string Type, string Severity, string EmployeeId, string Detail, DateTimeOffset OccurredAt, string Action = "blocked", string? Id = null);

    private static readonly System.Collections.Concurrent.ConcurrentQueue<PendingAlert> PendingAlerts = new();
    private static readonly HttpClient AlertHttp = MachineRequestSigningHandler.NewClient(TimeSpan.FromSeconds(15)); // signed: per-PC certificate
    private static readonly SemaphoreSlim AlertFlushGate = new(1, 1);
    private static DlpConfig? _alertCfg;

    /// <summary>
    /// Pipe op "SecurityAlert" {type, severity, employeeId, detail}: queue it and send it now with
    /// the PC's own token (POST /machines/self/alerts). Kept and retried on every sync while the
    /// server is unreachable.
    /// </summary>
    /// <summary>
    /// Raise a security alert from inside the service (USB plug in / out, app blocked, …). Queued
    /// and sent with the PC token to POST /machines/self/alerts — one alert per call, never merged.
    /// </summary>
    /// <summary>
    /// An administrator is uninstalling the tracker on the PC itself (Control Panel). Sent at
    /// once, synchronously (the service is deleted seconds later, so no queue): the web shows
    /// "Removed on the PC by …" and a live alert. Best effort — false when the server is down.
    /// </summary>
    internal static async Task<bool> ReportLocalUninstallAsync(DlpConfig cfg, string by)
    {
        try
        {
            cfg.RefreshCredentials();
            if (CurrentMachineAuth(cfg) is not { } auth) return false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/uninstalled");
            req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
            req.Content = JsonContent.Create(new { by, how = "control_panel" });
            using var resp = await AlertHttp.SendAsync(req, cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    internal static void RaiseSecurityAlert(string type, string severity, string detail, string action = "blocked", string employeeId = "", string? id = null)
    {
        if (PendingAlerts.Count < 500)
            PendingAlerts.Enqueue(new PendingAlert(type, severity, employeeId, detail.Length > 1000 ? detail[..1000] : detail, DateTimeOffset.UtcNow, action, id));
        _ = FlushAlertsAsync(CancellationToken.None);
    }

    internal static string QueueSecurityAlert(JsonElement root)
    {
        string Str(string name, int max) =>
            root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? (v.GetString() ?? "").Trim() is var s && s.Length > max ? s[..max] : (v.GetString() ?? "").Trim()
                : "";
        var type = Str("type", 64);
        if (type.Length == 0) return JsonSerializer.Serialize(new { ok = false, error = "type required" });
        if (PendingAlerts.Count < 500)
            PendingAlerts.Enqueue(new PendingAlert(type, Str("severity", 16), Str("employeeId", 50), Str("detail", 1000), DateTimeOffset.UtcNow,
                Str("action", 32) is { Length: > 0 } act ? act : "blocked"));
        _ = FlushAlertsAsync(CancellationToken.None);
        return JsonSerializer.Serialize(new { ok = true, queued = true });
    }

    private static async Task FlushAlertsAsync(CancellationToken ct)
    {
        var cfg = _alertCfg;
        if (cfg == null || PendingAlerts.IsEmpty) return;
        if (!await AlertFlushGate.WaitAsync(0, ct)) return; // another flush is running
        try
        {
            while (PendingAlerts.TryPeek(out var a))
            {
                if (CurrentMachineAuth(cfg) is not { } auth) return; // not registered yet: keep
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/alerts");
                req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
                req.Content = JsonContent.Create(new
                {
                    type = a.Type, severity = a.Severity, employeeId = a.EmployeeId, detail = a.Detail, occurredAt = a.OccurredAt, action = a.Action, id = a.Id,
                });
                using var resp = await AlertHttp.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode && (int)resp.StatusCode >= 500) return; // server trouble: retry later
                PendingAlerts.TryDequeue(out _); // sent (or rejected for good: 4xx)
            }
        }
        catch { /* offline: retry on the next sync */ }
        finally { AlertFlushGate.Release(); }
    }

    /// <summary>One round: report → receive accounts/commands/admin → apply → report results.</summary>
    private async Task<bool> SyncAsync(MachineAuth auth, CancellationToken ct)
    {
        _alertCfg = _cfg;
        await FlushAlertsAsync(ct);
        var info = CollectInfo();

        // Hardware rarely changes (hourly); local accounts are sent whenever they differ.
        string? hardwareJson = null;
        if (_lastHardwareJson == null || DateTimeOffset.UtcNow - _hardwareAt > TimeSpan.FromHours(1))
        {
            hardwareJson = JsonSerializer.Serialize(MachineInventory.Hardware());
            _hardwareAt = DateTimeOffset.UtcNow;
            if (hardwareJson == _lastHardwareJson) hardwareJson = null;
        }
        var accountsJson = JsonSerializer.Serialize(MachineInventory.LocalAccounts(ManagedMarker));
        var sendAccounts = accountsJson != _lastAccountsJson;
        // "Status on the PC" for the web: who is at the screen, where trackers run, last auto sign-in.
        var statusJson = JsonSerializer.Serialize(MachineInventory.TrackerStatus(ServiceIdentity.ExecutableName, ManagedMarker));
        var sendStatus = statusJson != _lastStatusJson;

        var resp = await PostSyncAsync(auth, new
        {
            info.MachineId, info.Hostname, info.IpAddresses, info.MacAddress,
            info.OsName, info.OsVersion, info.ClientVersion,
            reports = TakeReports(),
            commandResults = TakeResults(),
            hardware = hardwareJson is null ? null : JsonDocument.Parse(hardwareJson).RootElement as object,
            localAccounts = sendAccounts ? JsonDocument.Parse(accountsJson).RootElement as object : null,
            pcStatus = sendStatus ? JsonDocument.Parse(statusJson).RootElement as object : null,
            adminStatus = _adminStatusToSend,
        }, ct);
        if (resp is null) return false;
        if (hardwareJson != null) _lastHardwareJson = hardwareJson;
        if (sendAccounts) _lastAccountsJson = accountsJson;
        if (sendStatus) _lastStatusJson = statusJson;
        _adminStatusToSend = null;

        var changed = false;

        // 1. Employee accounts.
        foreach (var a in resp.Accounts ?? [])
        {
            if (string.IsNullOrWhiteSpace(a.WindowsUser)) continue;
            AddReport(a.Present ? EnsureAccount(a) : DisableAccount(a));
            changed = true;
        }

        // Show the new / removed account on the sign-in screen without anyone signing in.
        if (_signInListChanged)
        {
            _signInListChanged = false;
            _logger.LogInformation("Sign-in screen: {Result}",
                MachineInventory.ForgetLastSignedInUser() ?? "account list updates the next time the sign-in screen opens");
        }

        // Face Gate: the camera decides which employee profile opens (web switch per PC).
        var gateEmployees = (resp.Accounts ?? []).Where(a => a.Present)
            .Select(a => (a.EmployeeId, a.WindowsUser.Trim())).ToList();
        FaceGate.Apply(resp.FaceGate, gateEmployees, _logger);
        SavePcSettings(resp.PcSettings);
        // "Remove restrictions" per employee on this PC (web): the server's full list replaces ours.
        // No accounts key at all = no information → keep what we have.
        if (resp.Accounts != null && ApplyTrackingStop(resp.Accounts))
            changed = true; // the second post below sends the new pcStatus at once (the web's ack)
        // New DLP / runtime policy published on the web: the server wakes this PC's long-poll, so
        // pull it now — also when nobody is signed in (no tracker socket to push "policy_changed"),
        // instead of waiting for the slow policy poll.
        if (resp.PolicyVersion > 0 && resp.PolicyVersion != _lastPolicyVersion)
        {
            if (_lastPolicyVersion != 0)
            {
                _logger.LogInformation("DLP policy v{Version} published — pulling now", resp.PolicyVersion);
                DlpSignals.RequestPull();
            }
            _lastPolicyVersion = resp.PolicyVersion;
        }

        // Desktop wallpaper set on the web: download + verify a new picture, or remove it
        // (a missing "wallpaper" key = no information, nothing changes).
        WallpaperSync.OnServerState(resp.Wallpaper, auth.ServerUrl, auth.Token, _httpFactory, _logger, _cfg.WallpaperEnforce);
        // Employee added / removed on this PC → fetch the faces now, not in up to 2 minutes.
        var gateKey = string.Join("|", gateEmployees.Select(e => e.EmployeeId).OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        if (gateKey != _gateEmployeesKey)
        {
            _gateEmployeesKey = gateKey;
            _gateFacesAt = DateTimeOffset.MinValue;
        }
        if (FaceGate.Enabled)
            await RefreshGateDataAsync(auth, ct);

        // 2. One-shot commands (administrator password from the web).
        foreach (var cmd in resp.Commands ?? [])
        {
            string status = "applied", error = "";
            if (cmd.Kind == "set_password")
            {
                var err = MachineInventory.SetPassword(cmd.User, cmd.Password ?? "");
                if (err != null) { status = "failed"; error = err; }
                _logger.LogInformation("Password for '{User}' set from the web: {Status}", cmd.User, status);
            }
            else if (cmd.Kind == "uninstall")
            {
                // "Remove tracker" on the web: report "applied" on the next sync, then remove.
                _uninstallRequested = true;
                _logger.LogWarning("Remove tracker requested from the web");
            }
            else if (cmd.Kind == "backup_now")
            {
                // "Backup now" on the web /backups page: BackupWorker reports the run itself.
                BackupSignals.RequestBackupNow();
                _logger.LogInformation("Backup now requested from the web");
            }
            else if (cmd.Kind == "backup_restore")
            {
                // Restore params ride in the command secret. BackupWorker reports applied / failed
                // when the restore has finished (BackupSignals.TakeResults below).
                if (BackupSignals.EnqueueRestore(cmd.Id, cmd.Password, out var rerr))
                {
                    _logger.LogWarning("Restore from backup requested from the web");
                    changed = true;
                    continue;
                }
                status = "failed"; error = rerr;
            }
            else if (cmd.Kind == "apply_identity")
            {
                // OS Deployment: name / static IP changed on the web after install.
                var parseErr = OsIdentityApplier.TryParse(cmd.Password, out var identity);
                if (parseErr != null)
                {
                    status = "failed"; error = parseErr;
                }
                else
                {
                    var applyErr = OsIdentityApplier.Apply(identity, _logger);
                    if (applyErr != null) { status = "failed"; error = applyErr; }
                    else
                        _logger.LogInformation("OS identity applied from the web (name={Name} ip={Ip})",
                            identity.Hostname, identity.StaticIp);
                }
            }
            else if (cmd.Kind == "collect_diagnostics")
            {
                // "Collect diagnostics" on the web: read-only checks, uploaded in the background.
                DiagnosticsCollector.Start(cmd.Id, auth.ServerUrl, auth.Token, _httpFactory, _logger);
                _logger.LogInformation("Diagnostics requested from the web");
            }
            else if (cmd.Kind == "stop_siren")
            {
                // "Stop siren" on the web: silence the tamper siren now and snooze it briefly.
                OfflineTamperGuard.StopAndSnooze(10);
                _logger.LogWarning("Tamper siren stopped from the web");
            }
            else
            {
                status = "failed"; error = "unknown command";
            }
            lock (_pendingResults) _pendingResults.Add(new CommandResult(cmd.Id, status, error));
            changed = true;
        }

        // 3. Managed administrator: keep it enabled, an admin, and its profile undeletable.
        var adminStatus = resp.Admin is { Protect: true, Account.Length: > 0 }
            ? MachineInventory.ProtectAdmin(resp.Admin.Account)
            : MachineInventory.UnprotectAll();
        var repaired = MachineInventory.RepairBuiltinAdmin(resp.Admin?.Account);
        if (repaired != null)
        {
            _logger.LogWarning("Managed admin: {Note}", repaired);
            _lastAccountsJson = null; // resend the account list (Administrator now disabled)
            changed = true;
        }
        if (adminStatus != _lastAdminStatus)
        {
            _lastAdminStatus = adminStatus;
            _adminStatusToSend = adminStatus;
            changed = true;
        }

        if (changed)
        {
            // Report results now and refresh the account list (it just changed).
            var accounts2 = JsonSerializer.Serialize(MachineInventory.LocalAccounts(ManagedMarker));
            // Status too: the web shows "restrictions removed" once this PC says it applies them.
            AdminConsole.Refresh();
            TrackingStop.Refresh();
            var status2 = JsonSerializer.Serialize(MachineInventory.TrackerStatus(ServiceIdentity.ExecutableName, ManagedMarker));
            var again = await PostSyncAsync(auth, new
            {
                reports = TakeReports(),
                commandResults = TakeResults(),
                localAccounts = accounts2 != _lastAccountsJson ? JsonDocument.Parse(accounts2).RootElement as object : null,
                pcStatus = status2 != _lastStatusJson ? JsonDocument.Parse(status2).RootElement as object : null,
                adminStatus = _adminStatusToSend,
            }, ct);
            if (again != null)
            {
                _lastAccountsJson = accounts2;
                _lastStatusJson = status2;
                _adminStatusToSend = null;
            }
        }
        return true;
    }

    /// <summary>
    /// Web "Remove restrictions": accounts[].trackingStopped (already evaluated by the server: in effect right
    /// now, only for present assignments) becomes the PC's list. True when the list changed. Fail closed: an
    /// end time that cannot be read → that employee keeps the restrictions.
    /// </summary>
    private bool ApplyTrackingStop(List<ServerAccount> accounts)
    {
        var list = new List<TrackingStop.StoppedAccount>();
        foreach (var a in accounts)
        {
            if (!a.Present || !a.TrackingStopped || string.IsNullOrWhiteSpace(a.WindowsUser)) continue;
            if (!TrackingStop.TryParseTime(a.TrackingStoppedUntil, out var until))
            {
                _logger.LogWarning("Remove restrictions for {User}: end time '{Until}' unreadable — restrictions stay on",
                    a.WindowsUser, a.TrackingStoppedUntil);
                continue;
            }
            TrackingStop.TryParseTime(a.TrackingStoppedAt, out var at);
            list.Add(new TrackingStop.StoppedAccount((a.EmployeeId ?? "").Trim(), a.WindowsUser.Trim(),
                (a.WindowsSid ?? "").Trim(), at, (a.TrackingStoppedBy ?? "").Trim(), until));
        }
        if (!TrackingStop.Update(list)) return false;
        _logger.LogWarning("Remove restrictions (web) list: {List}", list.Count == 0
            ? "nobody"
            : string.Join(", ", list.Select(s => $"{s.WindowsUser}={s.EmployeeId}"
                + (s.StoppedUntil is { } u ? $" until {u.UtcDateTime:yyyy-MM-dd HH:mm}Z" : " until re-added"))));
        DlpSignals.RequestConsoleCheck(); // watcher: fast path + enforce pass now
        DlpSignals.RequestLogonHours();   // lift / re-apply that account's sign-in hours now
        return true;
    }

    /// <summary>POST /self/sync. Null on failure (reports are put back for the next round).</summary>
    private async Task<SyncResponse?> PostSyncAsync(MachineAuth auth, object payload, CancellationToken ct)
    {
        var client = _httpFactory.CreateClient("dlp");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/sync")
        {
            Content = JsonContent.Create(payload),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15)); // dead API must not burn the full 60s HttpClient timeout
        using var resp = await client.SendAsync(req, cts.Token);
        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        if ((int)resp.StatusCode == 401)
        {
            // Token unknown (PC deleted on the web, or DB reset) → register again.
            _logger.LogWarning("Machine token rejected — re-registering this PC");
            try { File.Delete(AuthPath(_cfg)); } catch { /* ignore */ }
            RestoreInFlight();
            return null;
        }
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("Machine sync failed ({Code}): {Body}", (int)resp.StatusCode, body);
            RestoreInFlight();
            return null;
        }
        _inFlightReports.Clear();
        _inFlightResults.Clear();
        return JsonSerializer.Deserialize<SyncResponse>(body, JsonOpts);
    }

    private readonly List<CommandResult> _pendingResults = new();
    private readonly List<AccountReport> _inFlightReports = new();
    private readonly List<CommandResult> _inFlightResults = new();
    private string? _lastHardwareJson;
    private string? _lastAccountsJson;
    private DateTimeOffset _hardwareAt;
    private string? _lastAdminStatus;
    private string? _adminStatusToSend;
    private bool _signInListChanged;
    private DateTimeOffset _gateFacesAt;
    /// <summary>Last published DLP policy version seen in a sync (0 = not known yet).</summary>
    private long _lastPolicyVersion;
    private string _gateEmployeesKey = "";
    private Task? _gateModelsTask;
    // Face-gate models confirmed against the server hash in this run: file → (size, write time).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long, DateTime)> _gateModelChecked =
        new(StringComparer.OrdinalIgnoreCase);

    private static string Sha256OfFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>
    /// Face Gate data: faces of this PC's employees (every 2 min) and the face models
    /// (downloaded once with the machine token — the gate has no employee login).
    /// </summary>
    private async Task RefreshGateDataAsync(MachineAuth auth, CancellationToken ct)
    {
        // Assignment changes refresh at once (above); this catches re-enrolled faces.
        if (DateTimeOffset.UtcNow - _gateFacesAt > TimeSpan.FromMinutes(1))
        {
            try
            {
                var client = _httpFactory.CreateClient("dlp");
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{auth.ServerUrl}/api/v1/machines/self/gate-faces");
                req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10)); // never stall the online heartbeat on faces
                using var resp = await client.SendAsync(req, cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    FaceGate.SaveFaces(await resp.Content.ReadAsStringAsync(cts.Token));
                    _gateFacesAt = DateTimeOffset.UtcNow;
                }
                else
                {
                    _logger.LogWarning("Face Gate: could not load faces ({Code})", (int)resp.StatusCode);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("Face Gate: loading faces timed out");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Face Gate: loading faces failed");
            }
        }

        if (_gateModelsTask is { IsCompleted: false }) return;
        _gateModelsTask = Task.Run(async () =>
        {
            foreach (var (pkg, file) in new[] { ("det_10g", "det_10g.onnx"), ("w600k_r50", "w600k_r50.onnx") })
            {
                var path = Path.Combine(FaceGate.ModelsDir, file);
                var url = $"{auth.ServerUrl}/api/v1/machines/self/face-models/packages/{pkg}";
                try
                {
                    var client = _httpFactory.CreateClient("update-download");
                    // A copy that is present is checked once per service run (and again whenever the
                    // file changes) against the server's SHA-256. Before, any file over 100 KB was
                    // trusted for good, so a broken download ("Protobuf parsing failed") stayed broken
                    // and the gate showed "The camera stopped" for ever on that PC.
                    if (File.Exists(path))
                    {
                        var fi = new FileInfo(path);
                        var stamp = (fi.Length, fi.LastWriteTimeUtc);
                        if (_gateModelChecked.TryGetValue(file, out var seen) && seen == stamp) continue;
                        string? want = null;
                        using (var head = new HttpRequestMessage(HttpMethod.Head, url))
                        {
                            head.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
                            using var hr = await client.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, ct);
                            if (hr.IsSuccessStatusCode && hr.Headers.TryGetValues("X-Content-SHA256", out var hv))
                                want = hv.FirstOrDefault()?.Trim().ToLowerInvariant();
                        }
                        if (string.IsNullOrEmpty(want))
                        {
                            // Older API (no HEAD / no hash): keep the old size rule.
                            if (fi.Length > 100_000) { _gateModelChecked[file] = stamp; continue; }
                        }
                        else
                        {
                            var have = await Task.Run(() => Sha256OfFile(path), ct);
                            if (have == want) { _gateModelChecked[file] = stamp; continue; }
                            _logger.LogWarning("Face Gate: face model {File} is damaged (hash mismatch) — downloading it again", file);
                        }
                    }

                    Directory.CreateDirectory(FaceGate.ModelsDir);
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!resp.IsSuccessStatusCode)
                    {
                        _logger.LogWarning("Face Gate: model {Pkg} download failed ({Code})", pkg, (int)resp.StatusCode);
                        continue;
                    }
                    var expected = resp.Headers.TryGetValues("X-Content-SHA256", out var ev)
                        ? ev.FirstOrDefault()?.Trim().ToLowerInvariant() : null;
                    var expectedLen = resp.Content.Headers.ContentLength;
                    var tmp = path + ".part";
                    await using (var fs = File.Create(tmp))
                        await resp.Content.CopyToAsync(fs, ct);
                    // Never install a short or corrupted download: it would break the gate.
                    var got = new FileInfo(tmp).Length;
                    if (expectedLen is long len && got != len)
                    {
                        File.Delete(tmp);
                        _logger.LogWarning("Face Gate: model {File} download incomplete ({Got}/{Len} bytes) — will retry", file, got, len);
                        continue;
                    }
                    if (!string.IsNullOrEmpty(expected))
                    {
                        var have = await Task.Run(() => Sha256OfFile(tmp), ct);
                        if (have != expected)
                        {
                            File.Delete(tmp);
                            _logger.LogWarning("Face Gate: model {File} download damaged (hash mismatch) — will retry", file);
                            continue;
                        }
                    }
                    File.Move(tmp, path, overwrite: true);
                    var nfi = new FileInfo(path);
                    _gateModelChecked[file] = (nfi.Length, nfi.LastWriteTimeUtc);
                    _logger.LogInformation("Face Gate: downloaded face model {File} (verified)", file);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Face Gate: model {Pkg} download failed", pkg);
                }
            }
        }, ct);
    }
    private string? _lastStatusJson;

    private void AddReport(AccountReport r)
    {
        lock (_pendingReports) _pendingReports.Add(r);
    }

    private AccountReport[] TakeReports()
    {
        lock (_pendingReports)
        {
            var arr = _pendingReports.ToArray();
            _pendingReports.Clear();
            _inFlightReports.AddRange(arr);
            return arr;
        }
    }

    private CommandResult[] TakeResults()
    {
        lock (_pendingResults)
        {
            foreach (var r in BackupSignals.TakeResults()) // finished restores
                _pendingResults.Add(new CommandResult(r.Id, r.Status, r.Error));
            var arr = _pendingResults.ToArray();
            _pendingResults.Clear();
            _inFlightResults.AddRange(arr);
            return arr;
        }
    }

    private void RestoreInFlight()
    {
        lock (_pendingReports) _pendingReports.InsertRange(0, _inFlightReports);
        lock (_pendingResults) _pendingResults.InsertRange(0, _inFlightResults);
        _inFlightReports.Clear();
        _inFlightResults.Clear();
    }

    // ─── Login code for the pipe ────────────────────────────────────────────

    /// <summary>Exchange a verified Windows SID for a one-time employee-login secret.</summary>
    internal static async Task<string> RequestLoginCodeAsync(
        DlpConfig cfg, IHttpClientFactory httpFactory, string windowsSid, CancellationToken ct)
    {
        var who = SidToName(windowsSid);
        var auth = LoadAuth(cfg);
        if (auth == null)
        {
            NoteAutoLogin(who, "PC not registered with the server yet");
            return JsonSerializer.Serialize(new { ok = false, error = "pc_not_registered" });
        }
        var client = httpFactory.CreateClient("dlp");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/login-code")
        {
            Content = JsonContent.Create(new { windowsSid }),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        using var resp = await client.SendAsync(req, cts.Token);
        var body = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            string msg = $"server_{(int)resp.StatusCode}";
            try { msg = JsonDocument.Parse(body).RootElement.GetProperty("message").GetString() ?? msg; } catch { }
            NoteAutoLogin(who, msg);
            return JsonSerializer.Serialize(new { ok = false, error = msg, status = (int)resp.StatusCode });
        }
        using var doc = JsonDocument.Parse(body);
        NoteAutoLogin(who, "sign-in code issued for " + doc.RootElement.GetProperty("employeeId").GetString());
        return JsonSerializer.Serialize(new
        {
            ok = true,
            employeeId = doc.RootElement.GetProperty("employeeId").GetString(),
            secretKey = doc.RootElement.GetProperty("secretKey").GetString(),
        });
    }

    /// <summary>Last automatic sign-in request (shown on the web under "Status on the PC").</summary>
    internal static string LastAutoLogin { get; private set; } = "";

    private static void NoteAutoLogin(string who, string result) =>
        LastAutoLogin = $"{DateTimeOffset.Now:HH:mm:ss} {who}: {result}";

    private static string SidToName(string sid)
    {
        try
        {
            var n = new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
            return n[(n.LastIndexOf('\\') + 1)..];
        }
        catch { return sid; }
    }

    /// <summary>SID + Windows session of the process on the other end of the pipe.</summary>
    internal static (string? Sid, int Session) PipeClient(System.IO.Pipes.NamedPipeServerStream pipe)
    {
        if (!OperatingSystem.IsWindows()) return (null, -1);
        var sid = PipeClientSid(pipe);
        var session = -1;
        try
        {
            if (GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid))
            {
                using var p = System.Diagnostics.Process.GetProcessById((int)pid);
                session = p.SessionId;
            }
        }
        catch { /* gone */ }
        return (sid, session);
    }

    /// <summary>SID of the process on the other end of the pipe (from its own token — cannot be faked).</summary>
    internal static string? PipeClientSid(System.IO.Pipes.NamedPipeServerStream pipe)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid)) return null;
        var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(hProc, TOKEN_QUERY, out var hTok)) return null;
            try
            {
                using var id = new WindowsIdentity(hTok);
                return id.User?.Value;
            }
            finally { CloseHandle(hTok); }
        }
        finally { CloseHandle(hProc); }
    }

    // ─── PC info ────────────────────────────────────────────────────────────

    private static MachineInfo CollectInfo()
    {
        var ips = new List<string>();
        var mac = "";
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var desc = nic.Description.ToLowerInvariant();
                if (desc.Contains("virtual") || desc.Contains("hyper-v") || desc.Contains("vmware") ||
                    desc.Contains("virtualbox") || desc.Contains("wsl") || desc.Contains("docker")) continue;
                var props = nic.GetIPProperties();
                var v4 = props.UnicastAddresses
                    .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(u => u.Address.ToString())
                    .Where(a => !a.StartsWith("169.254."))
                    .ToList();
                if (v4.Count == 0) continue;
                ips.AddRange(v4);
                if (mac.Length == 0)
                {
                    var b = nic.GetPhysicalAddress().GetAddressBytes();
                    if (b.Length > 0) mac = string.Join(":", b.Select(x => x.ToString("X2")));
                }
            }
        }
        catch { /* best effort */ }

        return new MachineInfo(
            MachineId(),
            Environment.MachineName,
            ips.Distinct().ToArray(),
            mac,
            RuntimeInformation.OSDescription,
            Environment.OSVersion.Version.ToString(),
            typeof(MachineAccountWorker).Assembly.GetName().Version?.ToString() ?? "");
    }

    // ─── Local Windows accounts (netapi32) ──────────────────────────────────

    private AccountReport EnsureAccount(ServerAccount a)
    {
        var name = a.WindowsUser.Trim();
        var comment = $"{ManagedMarker}:{a.EmployeeId}";
        try
        {
            var existing = GetUser(name);
            if (existing == null)
            {
                var ui = new USER_INFO_1
                {
                    usri1_name = name,
                    usri1_password = null,
                    usri1_priv = USER_PRIV_USER,
                    usri1_comment = comment,
                    usri1_flags = UF_SCRIPT | UF_PASSWD_NOTREQD | UF_DONT_EXPIRE_PASSWD,
                };
                var rc = NetUserAdd(null, 1, ref ui, out _);
                if (rc != 0)
                    return Fail(a, $"Could not create Windows account '{name}' (error {rc})");
                _logger.LogInformation("Created Windows account '{User}' for {Employee}", name, a.EmployeeId);
                _signInListChanged = true;
            }
            else
            {
                if (existing.Value.comment?.StartsWith(ManagedMarker, StringComparison.Ordinal) != true)
                    return Fail(a, $"A Windows account named '{name}' already exists and was not created by Alpha");
                if ((existing.Value.flags & UF_ACCOUNTDISABLE) != 0 && !FaceGate.Enabled)
                {
                    SetFlags(name, existing.Value.flags & ~UF_ACCOUNTDISABLE);
                    _logger.LogInformation("Re-enabled Windows account '{User}'", name);
                    _signInListChanged = true;
                }
            }

            SetFullName(name, string.IsNullOrWhiteSpace(a.Name) ? name : a.Name.Trim());
            AddToUsersGroup(name);
            var sid = new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier)).Value;
            return new AccountReport(a.EmployeeId, name, sid, "created", "");
        }
        catch (Exception ex)
        {
            return Fail(a, ex.Message);
        }
    }

    private AccountReport DisableAccount(ServerAccount a)
    {
        var name = a.WindowsUser.Trim();
        try
        {
            var existing = GetUser(name);
            if (existing != null && existing.Value.comment?.StartsWith(ManagedMarker, StringComparison.Ordinal) == true &&
                (existing.Value.flags & UF_ACCOUNTDISABLE) == 0)
            {
                var signedOut = SessionGuardEnforcer.LogoffUser(name);
                if (signedOut > 0)
                    _logger.LogInformation("Signed out {N} session(s) of '{User}' before disabling it", signedOut, name);
                SetFlags(name, existing.Value.flags | UF_ACCOUNTDISABLE);
                _logger.LogInformation("Disabled Windows account '{User}' ({Employee} removed from this PC)", name, a.EmployeeId);
                _signInListChanged = true;
            }
            return new AccountReport(a.EmployeeId, name, "", "removed", "");
        }
        catch (Exception ex)
        {
            return Fail(a, ex.Message);
        }
    }

    private AccountReport Fail(ServerAccount a, string error)
    {
        _logger.LogWarning("Windows account for {Employee}: {Error}", a.EmployeeId, error);
        return new AccountReport(a.EmployeeId, a.WindowsUser, "", "failed", error);
    }

    private static (string? comment, uint flags)? GetUser(string name)
    {
        var rc = NetUserGetInfo(null, name, 1, out var buf);
        if (rc == NERR_UserNotFound) return null;
        if (rc != 0) throw new InvalidOperationException($"NetUserGetInfo '{name}' failed (error {rc})");
        try
        {
            var ui = Marshal.PtrToStructure<USER_INFO_1>(buf);
            return (ui.usri1_comment, ui.usri1_flags);
        }
        finally { NetApiBufferFree(buf); }
    }

    private static void SetFlags(string name, uint flags)
    {
        var info = new USER_INFO_1008 { usri1008_flags = flags };
        var rc = NetUserSetInfo(null, name, 1008, ref info, out _);
        if (rc != 0) throw new InvalidOperationException($"Could not change account flags (error {rc})");
    }

    private static void SetFullName(string name, string fullName)
    {
        var info = new USER_INFO_1011 { usri1011_full_name = fullName };
        _ = NetUserSetInfo(null, name, 1011, ref info, out _);
    }

    private static void AddToUsersGroup(string name)
    {
        var group = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null)
            .Translate(typeof(NTAccount)).Value;
        var slash = group.LastIndexOf('\\');
        if (slash >= 0) group = group[(slash + 1)..];
        var member = new LOCALGROUP_MEMBERS_INFO_3 { lgrmi3_domainandname = $"{Environment.MachineName}\\{name}" };
        var rc = NetLocalGroupAddMembers(null, group, 3, ref member, 1);
        if (rc != 0 && rc != ERROR_MEMBER_IN_ALIAS)
            throw new InvalidOperationException($"Could not add '{name}' to {group} (error {rc})");
    }

    // ─── DTOs ───────────────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private sealed record MachineInfo(string MachineId, string Hostname, string[] IpAddresses,
        string MacAddress, string OsName, string OsVersion, string ClientVersion);
    private sealed record ServerAccount(string EmployeeId, string Name, string WindowsUser, bool Present,
        string? WindowsSid = null, bool TrackingStopped = false, string? TrackingStoppedAt = null,
        string? TrackingStoppedBy = null, string? TrackingStoppedUntil = null);
    private sealed record ServerCommand(string Id, string Kind, string User, string? Password);
    private sealed record AdminSetting(string Account, bool Protect);
    private sealed record SyncResponse(List<ServerAccount>? Accounts, List<ServerCommand>? Commands, AdminSetting? Admin, bool FaceGate = false, PcSettings? PcSettings = null, long PolicyVersion = 0, WallpaperServerState? Wallpaper = null);
    private sealed record PcSettings(int AwayLockSec, bool WebcamAlwaysOn, string Seat = "", string Room = "", string Floor = "");

    /// <summary>
    /// Per-PC settings from the web (PC detail page) for the tracker in every session:
    /// %ProgramData%\AlphaAITracker\dlp\pc_settings.json (next to client_flags.json).
    /// </summary>
    private void SavePcSettings(PcSettings? s)
    {
        if (s == null) return;
        try
        {
            var path = Path.Combine(DlpDataPaths.DlpRoot, "pc_settings.json");
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                awayLockSec = s.AwayLockSec,
                webcamAlwaysOn = s.WebcamAlwaysOn,
                seat = s.Seat,
                room = s.Room,
                floor = s.Floor,
            });
            if (File.Exists(path) && File.ReadAllText(path) == json) return;
            Directory.CreateDirectory(DlpDataPaths.DlpRoot);
            File.WriteAllText(path + ".tmp", json);
            File.Move(path + ".tmp", path, overwrite: true);
            _logger.LogInformation("PC settings from the web: away lock {Sec}s, webcam 24/7 {Always}", s.AwayLockSec, s.WebcamAlwaysOn);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not save the PC settings");
        }
    }
    private sealed record CommandResult(string id, string status, string error);
    private sealed record AccountReport(string employeeId, string windowsUser, string windowsSid, string status, string error);

    // ─── P/Invoke ───────────────────────────────────────────────────────────

    private const uint USER_PRIV_USER = 1;
    private const uint UF_SCRIPT = 0x0001;
    private const uint UF_ACCOUNTDISABLE = 0x0002;
    private const uint UF_PASSWD_NOTREQD = 0x0020;
    private const uint UF_DONT_EXPIRE_PASSWD = 0x10000;
    private const int NERR_UserNotFound = 2221;
    private const int ERROR_MEMBER_IN_ALIAS = 1378;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1
    {
        public string usri1_name;
        public string? usri1_password;
        public uint usri1_password_age;
        public uint usri1_priv;
        public string? usri1_home_dir;
        public string? usri1_comment;
        public uint usri1_flags;
        public string? usri1_script_path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USER_INFO_1008 { public uint usri1008_flags; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1011 { public string usri1011_full_name; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOCALGROUP_MEMBERS_INFO_3 { public string lgrmi3_domainandname; }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserAdd(string? server, int level, ref USER_INFO_1 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetInfo(string? server, string user, int level, out IntPtr buf);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? server, string user, int level, ref USER_INFO_1008 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? server, string user, int level, ref USER_INFO_1011 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupAddMembers(string? server, string group, int level, ref LOCALGROUP_MEMBERS_INFO_3 buf, int count);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buf);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);
}
