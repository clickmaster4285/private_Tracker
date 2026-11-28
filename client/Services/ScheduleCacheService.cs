using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using client.Configuration;
using client.Core;
using client.Core.Abstractions;

namespace client.Services;

/// <summary>
/// Time and Attendance (Phase 1, finalplan section 2.2 / BUG-6 fix + section 5 S7):
/// pulls the logged-in employee's shift assignment + company holidays from the
/// server and mirrors them into the local SQLite tables (employee_schedule,
/// company_holidays - schema added in A.5). The AttendanceAggregator (A.8) reads
/// the local mirror to compute the daily "arrival" status without re-fetching.
///
/// Pull policy: on login and every ALPHA_TA_SCHEDULE_SYNC_SEC (default 5 min) — the shift
/// drives the face lock and end-of-shift sign-out, so an edit must arrive within minutes.
///
/// Graceful no-op (finalplan section 6 SVR-1): GET /api/v1/schedules/me does NOT
/// exist yet (Phase 2). Until it does the server returns 404 and this service
/// logs at Debug and retries on the next 6h tick - Phase 1 client work never
/// blocks on Phase 2 server work.
///
/// Auth: a GET cannot carry a body, so the device token rides in the
/// Authorization header. Bearer is used only as a compatibility fallback when
/// a legacy employee record has no device token.
/// </summary>
public sealed class ScheduleCacheService : BackgroundService
{
    private static readonly TimeSpan FirstPullDelay = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PostResumeStabilization = TimeSpan.FromSeconds(10);

    private readonly ILogStore _store;
    private readonly AppConfig _config;
    private readonly HttpClient _httpClient;
    private readonly ILogger<ScheduleCacheService> _logger;
    private readonly SemaphoreSlim _pullSignal = new(0, 1);
    private readonly object _signalGate = new();
    private DateTime _notBeforeUtc = DateTime.MinValue;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    /// <summary>The running instance (one per tracker process) — lets the presence socket wake it.</summary>
    public static ScheduleCacheService? Current { get; private set; }

    public ScheduleCacheService(
        ILogStore store,
        AppConfig config,
        HttpClient httpClient,
        ILogger<ScheduleCacheService> logger)
    {
        Current = this;
        _store = store;
        _config = config;
        _httpClient = httpClient;
        _logger = logger;
    }

    /// <summary>
    /// Wake the schedule loop after login or resume. Resume requests wait for the
    /// network stack to settle before pulling; repeated requests coalesce.
    /// </summary>
    public void RequestImmediatePull(bool afterResume = false)
    {
        var notBefore = afterResume
            ? DateTime.UtcNow.Add(PostResumeStabilization)
            : DateTime.UtcNow;
        lock (_signalGate)
        {
            if (notBefore > _notBeforeUtc) _notBeforeUtc = notBefore;
        }
        try
        {
            if (_pullSignal.CurrentCount == 0) _pullSignal.Release();
        }
        catch (SemaphoreFullException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.TaEnabled)
        {
            _logger.LogInformation("ScheduleCacheService: ALPHA_TA_ENABLED=false - parked");
            return;
        }

        // Pull after a short startup grace unless login wakes us sooner.
        try { await _pullSignal.WaitAsync(FirstPullDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                DateTime notBefore;
                lock (_signalGate)
                {
                    notBefore = _notBeforeUtc;
                    _notBeforeUtc = DateTime.MinValue;
                }
                var stabilizationDelay = notBefore - DateTime.UtcNow;
                if (stabilizationDelay > TimeSpan.Zero)
                    await Task.Delay(stabilizationDelay, stoppingToken);

                await PullAsync(stoppingToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "ScheduleCacheService: pull failed (server unreachable?)");
            }

            try
            {
                // Short interval: face lock + end-of-shift sign-out read this cache.
                await _pullSignal.WaitAsync(TimeSpan.FromSeconds(_config.ScheduleSyncSec), stoppingToken);
            }
            catch (OperationCanceledException) { }
        }
    }

    private async Task PullAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config.ServerUrl)) return;

        var employee = await _store.GetEmployeeInfoAsync(ct);
        if (employee == null || string.IsNullOrWhiteSpace(employee.Token))
        {
            _logger.LogDebug("ScheduleCacheService: no logged-in employee - skip");
            return;
        }

        var request = new System.Net.Http.HttpRequestMessage(
            System.Net.Http.HttpMethod.Get,
            $"{_config.ServerUrl.TrimEnd('/')}/api/v1/schedules/me");
        if (!string.IsNullOrWhiteSpace(employee.DeviceToken))
        {
            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Device", employee.DeviceToken);
        }
        else
        {
            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", employee.Token);
        }
        ClientIdentityHeaders.Apply(request);

        using var response = await _httpClient.SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Server: "No active schedule assigned". Remember it so the face lock and the
            // policy screen keep the PC locked with "Go to HR" even offline; an older cached
            // shift must not keep unlocking the PC.
            _logger.LogWarning("ScheduleCacheService: no shift assigned to {Emp} (404) - PC stays locked", employee.EmployeeId);
            await _store.SetStatusAsync(ShiftSource.NoShiftStatusKey, employee.EmployeeId, ct);
            await _store.SetStatusAsync("ta_last_schedule_pull_at", DateTime.UtcNow.ToString("O"), ct);
            return;
        }
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("ScheduleCacheService: schedules pull failed with {Status}", response.StatusCode);
            return;
        }

        var stream = await response.Content.ReadAsStreamAsync(ct);
        var payload = await JsonSerializer.DeserializeAsync<SchedulePayload>(stream, JsonOpts, ct);
        if (payload == null || string.IsNullOrEmpty(payload.Timezone))
        {
            _logger.LogWarning("ScheduleCacheService: malformed schedules payload - skip");
            return;
        }

        await _store.UpsertEmployeeScheduleAsync(
            employee.EmployeeId,
            payload.Timezone,
            JsonSerializer.Serialize(payload.WeeklyPattern ?? new Dictionary<string, string>(), JsonOpts),
            payload.GraceMinutes,
            payload.ValidFrom,
            payload.ValidTo,
            payload.Id,
            ct);

        foreach (var holiday in payload.Holidays ?? new List<HolidayPayload>())
        {
            if (string.IsNullOrWhiteSpace(holiday.Date)) continue;
            await _store.UpsertCompanyHolidayAsync(holiday.Date, holiday.Label ?? string.Empty, payload.Id, ct);
        }

        _logger.LogInformation(
            "ScheduleCacheService: mirrored schedule (tz={Tz}, grace={Grace}m, holidays={Holidays})",
            payload.Timezone, payload.GraceMinutes, payload.Holidays?.Count ?? 0);

        // A shift exists again → clear the "no shift" marker.
        await _store.SetStatusAsync(ShiftSource.NoShiftStatusKey, string.Empty, ct);

        // High-water-mark key (finalplan section 5 S3).
        await _store.SetStatusAsync("ta_last_schedule_pull_at", DateTime.UtcNow.ToString("O"), ct);
    }

    // ── Payload shapes (Phase 2 contract, finalplan section 6 SVR-1) ──

    private sealed class SchedulePayload
    {
        public string? Id { get; set; }
        public string? Timezone { get; set; }
        public int GraceMinutes { get; set; }
        public Dictionary<string, string>? WeeklyPattern { get; set; }
        public string? ValidFrom { get; set; }
        public string? ValidTo { get; set; }
        public List<HolidayPayload>? Holidays { get; set; }
    }

    private sealed class HolidayPayload
    {
        public string? Date { get; set; }
        public string? Label { get; set; }
    }
}
