namespace AlphaAITracker.Service;

/// <summary>
/// Backup only while AppLocker verify is not enforcing. AppLocker (Exe + Appx) is
/// the production refuse-at-start path; this watcher only kills clear user EXEs
/// outside bootstrap + allow.apps and may raise one product dialog. Windows /
/// SystemApps / WindowsApps paths are never toasted. Idle once
/// <c>verify=enforcing</c>.
/// </summary>
public sealed class AppLaunchWatcher : BackgroundService
{
    private readonly ILogger<AppLaunchWatcher> _logger;

    public AppLaunchWatcher(ILogger<AppLaunchWatcher> logger)
    {
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            _logger.LogInformation("AppLaunchWatcher parked (not Windows)");
            return;
        }

        _logger.LogInformation("AppLaunchWatcher running (idle until AppLocker verify fails)");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var (armed, apps) = EnforceStatus.Shared.WatchSnapshot();
                if (armed && !ConsolePause.Active)
                {
                    var sweep = AppProcessGuard.Sweep(apps, (name, path) =>
                    {
                        EnforceStatus.Shared.NoteAppBlock(name, path);
                        _logger.LogWarning("App block (AppLocker not enforcing): {Name} {Path}", name, path);
                        MachineAccountWorker.RaiseSecurityAlert("app_blocked", "medium",
                            $"Tried to open {name} — closed (not on the App Allow List). Path: {path}");
                    });
                    if (sweep.Killed > 0)
                        _logger.LogWarning("AppLaunchWatcher killed {Count}", sweep.Killed);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "AppLaunchWatcher pass failed");
            }

            try
            {
                await Task.Delay(400, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
