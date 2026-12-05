using System.Globalization;
using System.Text.Json;
using client.Services;

namespace client.Core;

/// <summary>
/// Web "Remove restrictions" for THIS Windows account on this PC (an administrator removed them for the
/// employee on the PC page — until re-added, or for a set time). While <see cref="Stopped"/>: nothing is
/// recorded, no face lock, no policy screen, no lock windows; the DLP service lifts the blocking itself.
/// <para>The answer comes from the DLP service over its named pipe (op <c>GetTrackingStop</c>): the service
/// identifies the caller from its process token, so a process only learns about its own account, and the
/// answer is accepted only from the service process itself (users may create instances of that pipe). It is
/// never read from a file — users can create files in the service's ProgramData folder.</para>
/// <para>Fail closed: no fresh answer for a few seconds, an error, an older service without the op, or an end
/// time that has passed → restrictions ON (<see cref="Stopped"/> = false). One poll every 2 s on a background
/// task, started by the first read. Reads never block, except during the first 1.5 s after that first read
/// (waiting for the first answer), so start-up paths (face lock, policy screen, lock window) do not flash.</para>
/// </summary>
public static class TrackingStop
{
    /// <summary>One answer from the service about this process's own Windows account.</summary>
    public sealed record Answer(bool Stopped, string EmployeeId, string StoppedBy,
        DateTimeOffset? StoppedAt, DateTimeOffset? StoppedUntil);

    /// <summary>A good answer counts this long without a fresh one (the pipe can be busy for a moment).</summary>
    internal static readonly TimeSpan MaxAnswerAge = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FirstAnswerWait = TimeSpan.FromMilliseconds(1500);

    private static readonly object Gate = new();
    private static readonly ManualResetEventSlim FirstPoll = new(false);
    private static Answer? _last;
    private static long _lastAtMs;
    private static int _pollerStarted;
    private static long _firstWaitUntilMs;
    private static volatile bool _firstPollDone;

    /// <summary>Restrictions are removed for this Windows account right now.</summary>
    public static bool Stopped => Current is not null;

    /// <summary>Administrator who removed them ("" when not stopped).</summary>
    public static string StoppedBy => Current?.StoppedBy ?? "";

    /// <summary>When they come back by themselves (null = until an administrator re-adds them).</summary>
    public static DateTimeOffset? StoppedUntil => Current?.StoppedUntil;

    private static Answer? Current
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return null;
            EnsurePoller();
            if (!_firstPollDone)
            {
                var left = Interlocked.Read(ref _firstWaitUntilMs) - Environment.TickCount64;
                if (left > 0) FirstPoll.Wait(TimeSpan.FromMilliseconds(left));
            }
            Answer? last;
            long at;
            lock (Gate)
            {
                last = _last;
                at = _lastAtMs;
            }
            return Effective(last, at, Environment.TickCount64, DateTimeOffset.UtcNow);
        }
    }

    /// <summary>
    /// Pure (unit-tested): the last answer as it counts right now. Not stopped, older than
    /// <see cref="MaxAnswerAge"/>, or its end time has passed (checked here, so it also ends offline) → null.
    /// </summary>
    internal static Answer? Effective(Answer? answer, long answerAtMs, long nowMs, DateTimeOffset now)
    {
        if (answer is not { Stopped: true }) return null;
        if (nowMs - answerAtMs > (long)MaxAnswerAge.TotalMilliseconds) return null;
        if (answer.StoppedUntil is { } until && until <= now) return null;
        return answer;
    }

    /// <summary>
    /// Pure (unit-tested): the service's reply. ok:true + stopped:true → stopped; ok:true otherwise → an explicit
    /// "not stopped"; anything else (ok:false, unknown_op from an older service, bad JSON) → null = no answer.
    /// An end time that cannot be read → not stopped (fail closed).
    /// </summary>
    internal static Answer? Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return null;
            var notStopped = new Answer(false, "", "", null, null);
            if (!root.TryGetProperty("stopped", out var stopped) || stopped.ValueKind != JsonValueKind.True)
                return notStopped;
            if (!TryTime(root, "stoppedUntil", out var until)) return notStopped;
            TryTime(root, "stoppedAt", out var at);
            return new Answer(true, Str(root, "employeeId"), Str(root, "stoppedBy"), at, until);
        }
        catch
        {
            return null;
        }
    }

    private static void EnsurePoller()
    {
        if (Interlocked.Exchange(ref _pollerStarted, 1) == 1) return;
        Interlocked.Exchange(ref _firstWaitUntilMs, Environment.TickCount64 + (long)FirstAnswerWait.TotalMilliseconds);
        _ = Task.Run(PollLoopAsync);
    }

    private static async Task PollLoopAsync()
    {
        while (true)
        {
            try
            {
                var r = await DlpPipeClient.SendDetailedAsync(
                    new { op = "GetTrackingStop" },
                    connectTimeoutMs: 1500,
                    responseTimeoutMs: 3000,
                    verifyServiceServer: true).ConfigureAwait(false);
                var answer = r.Connected && !r.TimedOut ? Parse(r.Body) : null;
                if (answer != null)
                {
                    lock (Gate)
                    {
                        _last = answer;
                        _lastAtMs = Environment.TickCount64;
                    }
                }
            }
            catch
            {
                /* no answer: the last one ages out (fail closed) */
            }
            finally
            {
                if (!_firstPollDone)
                {
                    _firstPollDone = true;
                    FirstPoll.Set();
                }
            }
            try { await Task.Delay(PollInterval).ConfigureAwait(false); }
            catch { /* never */ }
        }
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>Null / missing → true with null; an RFC 3339 string → true; anything else → false.</summary>
    private static bool TryTime(JsonElement e, string name, out DateTimeOffset? value)
    {
        value = null;
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return true;
        if (v.ValueKind != JsonValueKind.String) return false;
        var text = v.GetString();
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t))
            return false;
        value = t;
        return true;
    }
}
