namespace AlphaAITracker.Service;

/// <summary>
/// Coalescing wake-up signals between workers.
/// <list type="bullet">
/// <item><see cref="PullNow"/> — "the server published a new policy": PolicyPullWorker
/// pulls immediately instead of waiting out ALPHA_DLP_POLICY_POLL_SEC. Raised by the
/// pipe op <c>RequestPolicyPull</c> (the tracker forwards the server's
/// <c>policy_changed</c> WebSocket push).</item>
/// <item><see cref="EnforceNow"/> — "a new bundle was saved": EnforceWorker applies it
/// immediately instead of waiting out <c>ALPHA_DLP_ENFORCE_TICK_SEC</c>.</item>
/// </list>
/// Each signal holds at most one pending wake, so bursts collapse into one pass.
/// </summary>
internal static class DlpSignals
{
    private static readonly SemaphoreSlim Pull = new(0, 1);
    private static readonly SemaphoreSlim Enforce = new(0, 1);
    private static readonly SemaphoreSlim TrackerLaunch = new(0, 1);
    private static readonly SemaphoreSlim LogonHours = new(0, 1);
    private static readonly SemaphoreSlim CameraGate = new(0, 1);
    private static readonly SemaphoreSlim ConsoleCheck = new(0, 1);

    /// <summary>Re-check the console user / "Remove restrictions" list now (the web changed the list).</summary>
    public static void RequestConsoleCheck() => Release(ConsoleCheck);
    public static Task<bool> WaitConsoleCheckAsync(TimeSpan max, CancellationToken ct) => ConsoleCheck.WaitAsync(max, ct);

    /// <summary>Re-ask the server whether a camera has seen this PC's employee (detection push).</summary>
    public static void RequestCameraGate() => Release(CameraGate);
    public static Task<bool> WaitCameraGateAsync(TimeSpan max, CancellationToken ct) => CameraGate.WaitAsync(max, ct);

    /// <summary>Re-download every account's shift and rewrite logon hours now (shift edited on the web).</summary>
    public static void RequestLogonHours() => Release(LogonHours);
    public static Task<bool> WaitLogonHoursAsync(TimeSpan max, CancellationToken ct) => LogonHours.WaitAsync(max, ct);

    /// <summary>Wake the tracker watchdog now (e.g. after a user switch freed the tracker lock).</summary>
    public static void RequestTrackerLaunch() => Release(TrackerLaunch);
    public static Task<bool> WaitTrackerLaunchAsync(TimeSpan max, CancellationToken ct) => TrackerLaunch.WaitAsync(max, ct);

    public static void RequestPull() => Release(Pull);
    public static void RequestEnforce() => Release(Enforce);

    /// <summary>Wait up to <paramref name="max"/> or until a pull is requested.</summary>
    public static Task<bool> WaitPullAsync(TimeSpan max, CancellationToken ct) => Pull.WaitAsync(max, ct);

    /// <summary>Wait up to <paramref name="max"/> or until an enforce pass is requested.</summary>
    public static Task<bool> WaitEnforceAsync(TimeSpan max, CancellationToken ct) => Enforce.WaitAsync(max, ct);

    private static readonly SemaphoreSlim Wallpaper = new(0, 1);

    /// <summary>The web wallpaper changed or finished downloading: apply (or restore) it on every account now.</summary>
    public static void RequestWallpaper() => Release(Wallpaper);
    public static Task<bool> WaitWallpaperAsync(TimeSpan max, CancellationToken ct) => Wallpaper.WaitAsync(max, ct);

    private static void Release(SemaphoreSlim s)
    {
        if (s.CurrentCount > 0) return; // a wake is already pending
        try { s.Release(); }
        catch (SemaphoreFullException) { /* raced with another caller — one wake is enough */ }
    }
}
