using client.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace client.Services;

/// <summary>
/// Web "Remove restrictions" for this Windows account (<see cref="TrackingStop"/>): the actions that must
/// happen at once when the state changes. Everything else pauses and resumes in its own loop, and the face
/// lock, policy screen and lock window close themselves.
/// <list type="bullet">
/// <item>Removed: end the live view session now; push the session closes to the server.</item>
/// <item>Back on: fresh shift, a new hardware / network / software snapshot, then the policy screen and
/// the face check — like a fresh sign-in.</item>
/// </list>
/// A change has to hold for two checks in a row.
/// </summary>
public sealed class TrackingStopWatcher : BackgroundService
{
    private readonly LogCollectorService _logCollector;
    private readonly LiveStreamClient _live;
    private readonly SyncService _sync;
    private readonly ScheduleCacheService _schedule;
    private readonly ILogger<TrackingStopWatcher> _log;

    public TrackingStopWatcher(
        LogCollectorService logCollector,
        LiveStreamClient live,
        SyncService sync,
        ScheduleCacheService schedule,
        ILogger<TrackingStopWatcher> log)
    {
        _logCollector = logCollector;
        _live = live;
        _sync = sync;
        _schedule = schedule;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || ClientProcessMode.ParkTrackingWork) return;
        await Task.Yield(); // never hold up the host start (the first read may wait for the service)

        // Start-up paths already respect the state: nothing to do for the current one.
        var last = TrackingStop.Stopped;
        if (last)
            _log.LogWarning("Restrictions are removed for this Windows account ({Who}) — nothing is recorded", Who());

        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) { break; }
            var now = TrackingStop.Stopped;
            if (now == last) continue;
            try { await Task.Delay(TimeSpan.FromSeconds(1), ct); }
            catch (OperationCanceledException) { break; }
            if (TrackingStop.Stopped != now) continue; // did not hold
            last = now;

            try
            {
                if (now)
                {
                    _log.LogWarning(
                        "Restrictions REMOVED by an administrator ({Who}) — webcam, screenshots, live view, " +
                        "face lock and collection off", Who());
                    _live.DropSession("restrictions_removed");
                    _sync.RequestImmediateSync(); // the closed sessions reach the server now
                }
                else
                {
                    _log.LogWarning("Restrictions are back on — policy screen, then the face check");
                    _schedule.RequestImmediatePull();
                    _sync.RequestImmediateSync();
                    _ = _logCollector.RecollectAfterLoginAsync(ct);
                    _ = _logCollector.ShowPolicyGateThenFaceAsync(ct);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Applying the restrictions change failed");
            }
        }
    }

    private static string Who()
    {
        var by = TrackingStop.StoppedBy;
        var until = TrackingStop.StoppedUntil is { } u ? $"until {u.ToLocalTime():yyyy-MM-dd HH:mm}" : "until re-added";
        return string.IsNullOrWhiteSpace(by) ? until : $"by {by}, {until}";
    }
}
