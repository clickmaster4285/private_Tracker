using System.Text.Json;
using client.Configuration;
using client.Core;
using client.Core.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace client.Services.FaceVerify;

/// <summary>
/// "The tracker is fully up" signal for the face lock: the employee is signed in to the tracker,
/// the webcam monitoring has the camera running (when it is on) and ScreenGuard (phone + person
/// detection) is loaded and analysing frames (when it is on). The sign-in face lock does not open the desktop before this,
/// so the PC is never usable while the protection is still starting.
///
/// Written every 2 s to %LocalAppData%\AlphaAITracker\tracker_ready.json by the --background
/// tracker; the face lock (another process) only trusts a fresh file.
/// </summary>
public sealed class TrackerReadySignal : BackgroundService
{
    private readonly AppConfig _config;
    private readonly ILogStore _store;
    private readonly WebcamCaptureService _webcam;
    private readonly client.Services.ScreenGuard.ScreenGuardService _screenGuard;
    private readonly ILogger<TrackerReadySignal> _logger;

    public TrackerReadySignal(AppConfig config, ILogStore store, WebcamCaptureService webcam,
        client.Services.ScreenGuard.ScreenGuardService screenGuard, ILogger<TrackerReadySignal> logger)
    {
        _config = config;
        _store = store;
        _webcam = webcam;
        _screenGuard = screenGuard;
        _logger = logger;
    }

    internal static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlphaAITracker", "tracker_ready.json");

    /// <summary>File older than this = the tracker is not running (not ready).</summary>
    private static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(10);

    private sealed record ReadyFile(bool Ready, string Waiting, DateTimeOffset At);

    /// <summary>For the face lock: (ready, what it still waits for).</summary>
    public static (bool Ready, string Waiting) Read()
    {
        try
        {
            if (!File.Exists(FilePath)) return (false, "Alpha AI Tracker is starting");
            var f = JsonSerializer.Deserialize<ReadyFile>(File.ReadAllText(FilePath));
            if (f is null || DateTimeOffset.UtcNow - f.At > FreshFor) return (false, "Alpha AI Tracker is starting");
            return (f.Ready, f.Waiting);
        }
        catch
        {
            return (false, "Alpha AI Tracker is starting");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || ClientProcessMode.ParkTrackingWork) return;
        var lastWaiting = "";
        while (!ct.IsCancellationRequested)
        {
            var waiting = await WhatIsMissingAsync(ct);
            if (waiting != lastWaiting)
            {
                lastWaiting = waiting;
                _logger.LogInformation("Tracker ready: {State}", waiting.Length == 0 ? "yes" : "waiting for " + waiting);
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath + ".tmp",
                    JsonSerializer.Serialize(new ReadyFile(waiting.Length == 0, waiting, DateTimeOffset.UtcNow)));
                File.Move(FilePath + ".tmp", FilePath, overwrite: true);
            }
            catch { /* next round */ }
            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { break; }
        }
        try { File.Delete(FilePath); } catch { /* ignore */ }
    }

    private async Task<string> WhatIsMissingAsync(CancellationToken ct)
    {
        try
        {
            var emp = await _store.GetEmployeeInfoAsync(ct);
            if (emp is null || string.IsNullOrWhiteSpace(emp.EmployeeId)) return "the tracker sign-in";
            // The vision host (service) has the camera running from boot: the camera is there even
            // while this tracker's reader is still starting.
            if (RuntimeFeatureFlags.Webcam(_config) && !_webcam.IsActive
                && !client.Core.WebcamSharedMemoryReader.IsVisionHostActive()) return "the camera";
            if (RuntimeFeatureFlags.ScreenGuard(_config) && RuntimeFeatureFlags.Webcam(_config)
                // The vision host (service, models loaded since boot) already runs phone / person
                // detection for this employee: the tracker loads no model of its own then, so its
                // per-user model files are not needed (they never download in that mode).
                && !client.Services.ScreenGuard.VisionHostEvents.ReadyFor(emp.EmployeeId))
            {
                if (!client.Services.ScreenGuard.ScreenGuardModelDownloader.AllPresent())
                    return "the phone / watch / earbuds / person detection models";
                if (!_screenGuard.IsLoaded)
                    return "phone and person detection to start";
            }
            return "";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "the tracker";
        }
    }
}
