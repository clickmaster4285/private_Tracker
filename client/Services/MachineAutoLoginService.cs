using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using client.Configuration;
using client.Core;
using client.Core.Abstractions;
using client.Core.Models;
using client.Services.FaceVerify;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace client.Services;

/// <summary>
/// Signs the employee in with no window (the desktop login pages were removed 2026-12-04:
/// employees are assigned to a PC's Windows account on the web).
///
/// While nobody is signed in, every few seconds: ask the DLP service (pipe op
/// <c>MachineAutoLogin</c>) for a one-time login secret for THIS Windows account, then run the
/// normal employee login. A Windows account that is not one Alpha created for an employee
/// (admin, personal) gets 404 and is simply not tracked — checked again every 5 minutes in case
/// the admin assigns it later. After a wipe (device removed on the web) it signs in again.
/// </summary>
public sealed class MachineAutoLoginService : BackgroundService
{
    private readonly AppConfig _config;
    private readonly ILogStore _store;
    private readonly HttpClient _http;
    private readonly LogCollectorService _logCollector;
    private readonly SyncService _sync;
    private readonly AutoStartService _autoStart;
    private readonly ILogger<MachineAutoLoginService> _log;

    public MachineAutoLoginService(
        AppConfig config, ILogStore store, HttpClient http, LogCollectorService logCollector,
        SyncService sync, AutoStartService autoStart, ILogger<MachineAutoLoginService> log)
    {
        _config = config;
        _store = store;
        _http = http;
        _logCollector = logCollector;
        _sync = sync;
        _autoStart = autoStart;
        _log = log;
    }

    private enum Result { LoggedIn, NotEmployeeAccount, TryAgain }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                var info = await _store.GetEmployeeInfoAsync(ct);
                if (info != null)
                {
                    attempt = 0;
                    wait = TimeSpan.FromSeconds(15); // signed in — watch for a wipe
                }
                else
                {
                    var r = await TryOnceAsync(ct);
                    wait = r switch
                    {
                        Result.LoggedIn => TimeSpan.FromSeconds(15),
                        Result.NotEmployeeAccount => TimeSpan.FromMinutes(5),
                        _ => TimeSpan.FromSeconds(Math.Min(30, 5 + attempt++ * 2)),
                    };
                    if (r != Result.TryAgain) attempt = 0;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Automatic sign-in pass failed");
                wait = TimeSpan.FromSeconds(30);
            }
            try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private async Task<Result> TryOnceAsync(CancellationToken ct)
    {
        var (ok, body) = await DlpPipeClient.SendAsync(
            new { op = "MachineAutoLogin" }, connectTimeoutMs: 3_000, responseTimeoutMs: 15_000, ct: ct);
        if (!ok || string.IsNullOrWhiteSpace(body)) return Result.TryAgain; // service not up yet

        string employeeId, secret;
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okEl) || okEl.ValueKind != JsonValueKind.True)
            {
                var status = root.TryGetProperty("status", out var st) && st.TryGetInt32(out var code) ? code : 0;
                var msg = root.TryGetProperty("error", out var err) ? err.GetString() ?? "" : "";
                // 404 = not a Windows account Alpha created for an employee; older service = no op.
                if (status == 404 || msg == "unknown_op")
                {
                    _log.LogInformation("Automatic sign-in: this Windows account is not assigned to an employee ({Msg})", msg);
                    return Result.NotEmployeeAccount;
                }
                _log.LogInformation("Automatic sign-in not ready: {Msg} (status {Status})", msg, status);
                return Result.TryAgain;
            }
            employeeId = root.GetProperty("employeeId").GetString() ?? string.Empty;
            secret = root.GetProperty("secretKey").GetString() ?? string.Empty;
        }
        if (employeeId.Length == 0 || secret.Length == 0) return Result.TryAgain;

        var error = await LoginAsync(employeeId, secret, ct);
        if (error != null)
        {
            _log.LogWarning("Automatic sign-in for {Employee} failed: {Error}", employeeId, error);
            return Result.TryAgain;
        }
        _log.LogInformation("Signed in automatically as {Employee}", employeeId);
        return Result.LoggedIn;
    }

    /// <summary>Employee login with a one-time secret. Returns an error message, or null on success.</summary>
    private async Task<string?> LoginAsync(string employeeId, string secret, CancellationToken ct)
    {
        // A login must never inherit another account's local history: clear rows that belong to
        // a different employee BEFORE the request (the wipe rotates the machine id, so the server
        // registers this login under the identity the new rows will carry).
        var prior = await _store.GetEmployeeInfoAsync(ct);
        if (prior != null && !string.IsNullOrWhiteSpace(prior.EmployeeId) &&
            !string.Equals(prior.EmployeeId, employeeId, StringComparison.OrdinalIgnoreCase))
        {
            await _store.WipeLocalAccountDataAsync(ct);
            _config.ResetMachineId();
            EncryptedConfigService.ResetCache();
        }

        var serverUrl = _config.ServerUrl ?? "http://localhost:8080";
        var (windowsSid, windowsUser) = WindowsAccount.Current();
        var payload = JsonSerializer.Serialize(new
        {
            employeeId,
            secretKey = secret,
            machineId = _config.ClientId,
            platform = RuntimeInformation.OSDescription,
            clientVersion = AppInfo.Version,
            deviceName = Environment.MachineName,
            windowsSid,
            windowsUser,
        });

        HttpResponseMessage response;
        string responseBody;
        try
        {
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            response = await _http.PostAsync($"{serverUrl}/api/v1/auth/employee-login", content, ct);
            responseBody = await response.Content.ReadAsStringAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return "connection error: " + ex.Message;
        }

        if (!response.IsSuccessStatusCode)
        {
            try
            {
                using var e = JsonDocument.Parse(responseBody);
                if (e.RootElement.TryGetProperty("message", out var m)) return m.GetString();
            }
            catch { /* not JSON */ }
            return $"login failed ({(int)response.StatusCode})";
        }

        var resp = JsonSerializer.Deserialize<LoginResponse>(responseBody,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        var emp = resp?.Employee;
        if (emp == null) return "invalid response from server";

        var info = new EmployeeInfo
        {
            Id = emp.Id,
            EmployeeId = emp.EmployeeId,
            Name = emp.Name,
            Email = emp.Email,
            Role = emp.Role,
            Department = emp.Department,
            Shift = emp.Shift,
            Avatar = emp.Avatar,
            AvatarColor = emp.AvatarColor,
            Token = resp!.Token,
            DeviceToken = resp.DeviceToken,
        };
        await _store.SaveEmployeeInfoAsync(info, ct);

        _logCollector.SetEmployeeInfo(emp.EmployeeId, emp.Name, resp.Token ?? string.Empty);
        _logCollector.StartTracking();
        _autoStart.EnableAutoStartForced();

        // Sync after a random jitter (1000 PCs must not hit the API in the same second); re-collect
        // hardware / network / software for the identity this login established.
        _ = Task.Run(async () =>
        {
            try
            {
                await _sync.RequestImmediateSyncWithLoginJitterAsync(CancellationToken.None);
                await _logCollector.RecollectAfterLoginAsync(CancellationToken.None);
                await _sync.RequestImmediateSyncWithLoginJitterAsync(CancellationToken.None);
            }
            catch (Exception ex) { _log.LogWarning(ex, "Post-login sync / re-collect failed"); }
        });

        // Policy screen (until blocking is verified), then the face lock — both are their own
        // windows, unchanged. Not awaited by the caller's loop timing beyond this pass.
        _ = Task.Run(async () =>
        {
            try
            {
                await PolicyGate.WaitAsync(CancellationToken.None, emp.EmployeeId);
                FaceVerifyLauncher.TryLaunchOnSessionStart(_config, info, trigger: "login");
            }
            catch (Exception ex) { _log.LogWarning(ex, "Policy gate / face lock after sign-in failed"); }
        });
        return null;
    }

    private sealed class LoginResponse
    {
        public LoginEmployee? Employee { get; set; }
        public string? Token { get; set; }
        public string? DeviceToken { get; set; }
    }

    private sealed class LoginEmployee
    {
        public string Id { get; set; } = string.Empty;
        public string EmployeeId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public string Department { get; set; } = string.Empty;
        public string Shift { get; set; } = string.Empty;
        public string? Avatar { get; set; }
        public string? AvatarColor { get; set; }
    }
}
