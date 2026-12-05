using System.Net.Http.Headers;
using System.Text.Json;

namespace AlphaAITracker.Service;

/// <summary>
/// Pulls versioned DLP policy bundles (GET /api/v1/dlp/policy) on a poll interval.
/// ALWAYS runs — there is no switch to stop it (not the web's DLP master, not ALPHA_DLP_ENABLED):
/// the policy also carries screenshots / webcam / face / DLP on-off, so a PC that stopped pulling
/// could never be switched back on. Waits (does not exit) until ServerUrl/DeviceToken exist.
/// When credentials appear mid-run (tracker login) and <c>ALPHA_DLP_LOGIN_REBOOT</c> is on:
/// pre-kill → pull → force-apply blockers → one-shot reboot (no loop after restart).
/// </summary>
public sealed class PolicyPullWorker : BackgroundService
{
    private readonly DlpConfig _cfg;
    private readonly PolicyStore _store;
    private readonly EnforceWorker _enforce;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<PolicyPullWorker> _logger;
    private bool _loggedWaiting;
    /// <summary>Set when credentials appear mid-run; cleared after reboot is queued.</summary>
    private bool _pendingLoginReboot;
    private bool _loginRebootHeldLogged;

    public PolicyPullWorker(
        DlpConfig cfg,
        PolicyStore store,
        EnforceWorker enforce,
        IHttpClientFactory httpFactory,
        ILogger<PolicyPullWorker> logger)
    {
        _cfg = cfg;
        _store = store;
        _enforce = enforce;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // No off switch on purpose (see class summary): DLP off only stops enforcement.
        if (!_cfg.Enabled)
            _logger.LogInformation("PolicyPullWorker running with DLP off — policies keep arriving, blocking stays off");

        await _store.InitializeAsync(stoppingToken);
        // Lab may set ALPHA_DLP_POLICY_POLL_SEC=1; ship default is 300. Floor is 1s.
        // The interval is re-read every pass (RefreshLocalSwitches updates it from
        // service.env), and a server push (pipe op RequestPolicyPull) ends the wait early.
        var waitInterval = TimeSpan.FromSeconds(15);
        // While a login reboot is pending, re-try hardening quickly instead of the long poll.
        var pendingInterval = TimeSpan.FromSeconds(10);

        while (!stoppingToken.IsCancellationRequested)
        {
            _cfg.RefreshCredentials();
            // The PC's own token is enough — no employee login needed (shared / Face Gate PCs).
            if (MachineTarget() is null &&
                (string.IsNullOrWhiteSpace(_cfg.ServerUrl) || string.IsNullOrWhiteSpace(_cfg.DeviceToken)))
            {
                if (!_loggedWaiting)
                {
                    _logger.LogWarning(
                        "PolicyPullWorker waiting for credentials " +
                        "(login Alpha AI Tracker, or set ALPHA_SERVER_URL / ALPHA_DEVICE_TOKEN in service.env)");
                    _loggedWaiting = true;
                }
                try { await Task.Delay(waitInterval, stoppingToken); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            if (_loggedWaiting)
            {
                _logger.LogInformation(
                    "PolicyPullWorker credentials ready — flush DNS/CDN pins then pull allowlists");
                _loggedWaiting = false;
                // Post-login fail-closed prep: drop cached DNS and CDN pin rules so a stale
                // allow path cannot linger while the first lockdown policy is applied.
                try
                {
                    await Task.Run(() =>
                    {
                        DomainBlockEnforcer.ClearPinnedIps();
                        DomainBlockEnforcer.FlushDns();
                    }, stoppingToken);
                }
                catch (Exception flushEx)
                {
                    _logger.LogWarning(flushEx, "Post-login DNS/pin flush failed (continuing pull)");
                }

                // Only when creds appeared mid-run (not already present at service boot).
                if (_cfg.LoginReboot && OperatingSystem.IsWindows())
                {
                    _pendingLoginReboot = true;
                    EnforceStatus.Shared.SetRebootArmed(true);
                    _logger.LogWarning(
                        "Post-login hardening armed (ALPHA_DLP_LOGIN_REBOOT=true) — " +
                        "kill → sync allowset → apply blockers → reboot");
                }
            }

            try
            {
                // Administrator at the screen, or restrictions removed on the web for the employee
                // there (ConsolePause): no pre-kill and no post-login restart — held (still armed)
                // until a standard user is at the screen.
                string? heldFor = null;
                if (_pendingLoginReboot)
                {
                    AdminConsole.Refresh();
                    TrackingStop.Refresh();
                    heldFor = ConsolePause.Reason;
                    if (heldFor != null && !_loginRebootHeldLogged)
                        _logger.LogWarning("Post-login hardening + reboot held ({Reason} at the screen)", heldFor);
                    _loginRebootHeldLogged = heldFor != null;
                }

                if (_pendingLoginReboot && heldFor == null)
                    await PreKillOutsideBootstrapAsync(stoppingToken);

                await PullOnceAsync(stoppingToken);

                if (_pendingLoginReboot && heldFor == null)
                    await TryFinishLoginRebootAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "DLP policy pull failed");
            }

            var delay = _pendingLoginReboot
                ? pendingInterval
                : TimeSpan.FromSeconds(Math.Max(1, _cfg.PolicyPollSec));
            try
            {
                if (await DlpSignals.WaitPullAsync(delay, stoppingToken))
                    _logger.LogInformation("Policy pull requested (server push) — pulling now");
            }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Kill running EXEs outside Bootstrap A before the allowset arrives (fail-closed).
    /// Explorer is killable under lockdown; critical OS names are not (see <see cref="AppProcessGuard"/>).
    /// </summary>
    private async Task PreKillOutsideBootstrapAsync(CancellationToken ct)
    {
        try
        {
            var sweep = await Task.Run(
                () => AppProcessGuard.Sweep(Array.Empty<AllowAppEntry>()),
                ct);
            await _store.AuditAsync("login_pre_kill", sweep.Detail, ct);
            if (sweep.Killed > 0)
            {
                _logger.LogWarning(
                    "Post-login pre-kill: {Count} process(es) — {Detail}",
                    sweep.Killed, sweep.Detail);
            }
            else
            {
                _logger.LogInformation("Post-login pre-kill: {Detail}", sweep.Detail);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Post-login pre-kill failed (continuing)");
        }
    }

    private async Task TryFinishLoginRebootAsync(CancellationToken ct)
    {
        // Runtime Policies owns this switch. On a brand-new install the reboot can be armed from
        // the local default before the first web policy arrives; once the pull above applied
        // clientFlags with "restart after sign-in" off, do not restart.
        if (!_cfg.LoginReboot)
        {
            _pendingLoginReboot = false;
            EnforceStatus.Shared.SetRebootArmed(false);
            await _store.AuditAsync("login_reboot_skipped", "runtime_policy_off", ct);
            _logger.LogInformation("Post-login reboot skipped — Runtime Policies has it off");
            return;
        }

        if (UpdatePaths.IsUpdateInProgress() || UpdatePaths.IsUpdatePriorityActive())
        {
            _logger.LogWarning("Post-login reboot deferred — silent update in progress");
            return;
        }

        try
        {
            await _enforce.ForceApplyOnceAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Post-login force-apply failed — will retry before reboot");
            await _store.AuditAsync("login_force_apply_failed", ex.GetType().Name, ct);
            return;
        }

        if (!EnforceStatus.Shared.IsEnforcing)
        {
            _logger.LogWarning(
                "Post-login force-apply is not enforcing — reboot held until every blocker verifies");
            await _store.AuditAsync("login_force_apply_failed", "not_enforcing", ct);
            return;
        }

        await _store.AuditAsync("login_force_apply", "ok", ct);
        _logger.LogInformation("Post-login force-apply of DLP blockers completed");

        var reboot = LoginReboot.TrySchedule(delaySeconds: _cfg.LoginRebootDelaySec);
        await _store.AuditAsync(
            reboot.Ok ? "login_reboot_queued" : "login_reboot_failed",
            reboot.Detail,
            ct);
        if (reboot.Ok)
        {
            EnforceStatus.Shared.MarkRebootQueued(reboot.Detail);
            _pendingLoginReboot = false;
            EnforceStatus.Shared.SetRebootArmed(false);
            _logger.LogWarning(
                "Post-login reboot queued ({Detail}). PC will restart; " +
                "after boot blockers stay from policy (no second reboot).",
                reboot.Detail);
        }
        else
        {
            EnforceStatus.Shared.MarkRebootFailed(reboot.Detail);
            _logger.LogWarning("Post-login reboot failed ({Detail}) — will retry", reboot.Detail);
        }
    }

    /// <summary>Older server without the machine-token policy endpoints → employee token only.</summary>
    private bool _machineEndpointMissing;

    /// <summary>
    /// The PC's own token (POST /machines/register at install). Preferred for pull + ack: it
    /// exists whoever — or nobody — is signed in, unlike the employee device token that the
    /// tracker hands over via device.auth (often missing on shared / Face Gate PCs).
    /// </summary>
    private (string ServerUrl, string Token)? MachineTarget() =>
        _machineEndpointMissing ? null : MachineAccountWorker.CurrentMachineAuth(_cfg);

    private HttpRequestMessage? NewPolicyRequest(HttpMethod method, string path, bool viaMachine)
    {
        if (viaMachine && MachineTarget() is { } m)
        {
            var mReq = new HttpRequestMessage(method, $"{m.ServerUrl}/api/v1/machines/self/{path}");
            mReq.Headers.Authorization = new AuthenticationHeaderValue("Machine", m.Token);
            return mReq;
        }
        if (string.IsNullOrWhiteSpace(_cfg.ServerUrl) || string.IsNullOrWhiteSpace(_cfg.DeviceToken))
            return null;
        var req = new HttpRequestMessage(method, $"{_cfg.ServerUrl}/api/v1/{path}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Device", _cfg.DeviceToken);
        return req;
    }

    private async Task AckPolicyAsync(
        long version, string hash, string stage, string detail, CancellationToken ct)
    {
        if (version <= 0)
            return;
        try
        {
            var client = _httpFactory.CreateClient("dlp");
            using var req = NewPolicyRequest(HttpMethod.Post, "dlp/policy/ack", viaMachine: MachineTarget() is not null);
            if (req is null) return;
            req.Content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    policyVersion = version,
                    hash = hash ?? "",
                    stage,
                    detail,
                }),
                System.Text.Encoding.UTF8,
                "application/json");
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug(
                    "Policy ack {Stage} v{Version} HTTP {Status}",
                    stage, version, (int)resp.StatusCode);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Policy ack {Stage} v{Version} failed", stage, version);
        }
    }

    private async Task PullOnceAsync(CancellationToken ct)
    {
        var (version, appliedHash, _) = await _store.GetAppliedAsync(ct);
        var client = _httpFactory.CreateClient("dlp");
        // sinceHash: per-employee / per-PC rule sets change the bundle for THIS device without
        // a new policy version (another employee signs in, or a set is reassigned).
        var path = $"dlp/policy?sinceVersion={version}&sinceHash={Uri.EscapeDataString(appliedHash ?? "")}";
        var viaMachine = MachineTarget() is not null;
        var req = NewPolicyRequest(HttpMethod.Get, path, viaMachine);
        if (req is null) return;
        req.Headers.TryAddWithoutValidation("X-Client-Platform", "windows");

        var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (viaMachine && !resp.IsSuccessStatusCode)
        {
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                _machineEndpointMissing = true; // older server: use the employee token from now on
                _logger.LogWarning("Server has no machine-token policy endpoint — pulling with the employee login instead");
            }
            else
            {
                _logger.LogWarning("DLP policy pull with the PC token HTTP {Status}: {Body} — trying the employee login",
                    (int)resp.StatusCode, body);
            }
            resp.Dispose();
            req.Dispose();
            viaMachine = false;
            req = NewPolicyRequest(HttpMethod.Get, path, viaMachine: false);
            if (req is null) return;
            req.Headers.TryAddWithoutValidation("X-Client-Platform", "windows");
            resp = await client.SendAsync(req, ct);
            body = await resp.Content.ReadAsStringAsync(ct);
        }
        using var _req = req;
        using var _resp = resp;
        if (!resp.IsSuccessStatusCode)
        {
            if ((int)resp.StatusCode == 401)
            {
                _cfg.RefreshCredentials();
                _logger.LogWarning(
                    "DLP policy pull HTTP 401 — refreshed credentials from device.auth/tracker DB " +
                    "(tokenLen={Len}). Re-login the tracker if this keeps failing.",
                    _cfg.DeviceToken?.Length ?? 0);
            }
            else
            {
                _logger.LogWarning("DLP policy pull HTTP {Status}: {Body}", (int)resp.StatusCode, body);
            }
            return;
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        // lockdownPausedUntil rides every successful response (also `unchanged`). Absent / null /
        // unparseable = no pause. Stored separately from the bundle so EnforceWorker re-reads it each tick.
        DateTimeOffset? pausedUntil = null;
        if (root.TryGetProperty("lockdownPausedUntil", out var lp) &&
            lp.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(
                lp.GetString(),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal,
                out var parsedPause))
        {
            pausedUntil = parsedPause;
        }
        await _store.SetLockdownPausedUntilAsync(pausedUntil, ct);

        if (root.TryGetProperty("unchanged", out var u) && u.ValueKind == JsonValueKind.True)
        {
            _logger.LogDebug("Policy unchanged (version {Version})", version);
            return;
        }

        var newVersion = root.TryGetProperty("policyVersion", out var pv) ? pv.GetInt64() : 0;
        var hash = root.TryGetProperty("hash", out var bh) ? bh.GetString() ?? "" : "";
        var sameVersionNewRules = newVersion == version && newVersion > 0 &&
            !string.IsNullOrEmpty(hash) && !string.Equals(hash, appliedHash, StringComparison.OrdinalIgnoreCase);
        if (newVersion < version || (newVersion == version && !sameVersionNewRules))
        {
            _logger.LogDebug("Policy unchanged (version {Version})", version);
            return;
        }
        if (sameVersionNewRules)
            _logger.LogInformation("Rule set for this PC changed (policy v{Version}, new hash) — re-applying", version);

        string bundle;
        if (root.TryGetProperty("bundle", out var b))
        {
            bundle = b.ValueKind == JsonValueKind.String
                ? (b.GetString() ?? "{}")
                : b.GetRawText();
        }
        else
        {
            bundle = "{}";
        }
        try
        {
            await _store.SavePolicyAsync(newVersion, hash, bundle, ct);
        }
        catch (InvalidDataException ex)
        {
            // Keep last-known-good. Malformed / hash-mismatched bundles never clear deny.
            _logger.LogError(
                ex,
                "Rejected DLP policy v{Version} — keeping last-known-good ({Message})",
                newVersion, ex.Message);
            await _store.AuditAsync(
                "policy_reject",
                $"version={newVersion};{ex.Message}",
                ct);
            return;
        }
        await AckPolicyAsync(newVersion, hash, "downloaded", "saved", ct);
        await AckPolicyAsync(newVersion, hash, "installed", "persisted", ct);
        // Apply right away instead of waiting out EnforceWorker's 15 s tick.
        DlpSignals.RequestEnforce();

        // Heal / sync service.env (incl. ALPHA_DLP_PORT_BLOCK) and refresh live switches
        // so EnforceWorker picks up PortBlock without a service restart.
        try
        {
            var synced = EnvBootstrap.SyncServiceEnvAfterPolicyApply();
            try
            {
                var parsed = PolicyBundleParser.Parse(bundle);
                ClientFlagsStore.Save(parsed.ClientFlags);
                _cfg.RefreshLocalSwitches(); // env then ApplyClientFlags
                if (parsed.ClientFlags is not null)
                {
                    _logger.LogInformation(
                        "Applied clientFlags from policy v{Version}: usb={Usb} net={Net} apps={Apps} av={Av} camGate={Cam}",
                        newVersion, _cfg.UsbBlock, _cfg.NetworkLockdown, _cfg.AppBlock, _cfg.AvEnforce, _cfg.CameraGate);
                }
            }
            catch (Exception flagsEx)
            {
                _logger.LogWarning(flagsEx, "clientFlags apply after policy v{Version} failed", newVersion);
                _cfg.RefreshLocalSwitches();
            }
            if (synced.Count > 0)
            {
                _logger.LogInformation(
                    "Synced service.env after policy v{Version}: {Keys}; portBlock={Port}",
                    newVersion, string.Join(", ", synced), _cfg.PortBlock);
            }
            else
            {
                _logger.LogInformation(
                    "service.env reload after policy v{Version}; portBlock={Port}",
                    newVersion, _cfg.PortBlock);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "service.env sync after policy v{Version} failed", newVersion);
        }
    }
}
