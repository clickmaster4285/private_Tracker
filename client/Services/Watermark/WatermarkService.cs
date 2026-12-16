using System.Diagnostics;
using System.Runtime.Versioning;
using client.Core;
using client.Core.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace client.Services.Watermark;

/// <summary>
/// Keeps the on-screen watermark (<see cref="WatermarkOverlay"/>) running while an officer is
/// signed in on this PC. It spawns <c>client.exe --watermark …</c>, re-spawns it if it dies, and
/// stops it when the officer signs out. Windows only. Off with <c>ALPHA_WATERMARK=false</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WatermarkService : BackgroundService
{
    private readonly ILogStore _store;
    private readonly ILogger<WatermarkService> _logger;
    private readonly bool _enabled;
    private Process? _proc;
    private string _shownFor = "";

    public WatermarkService(ILogStore store, ILogger<WatermarkService> logger)
    {
        _store = store;
        _logger = logger;
        var v = Environment.GetEnvironmentVariable("ALPHA_WATERMARK");
        _enabled = string.IsNullOrWhiteSpace(v) || !v.Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !_enabled) return;
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (Exception ex) { _logger.LogDebug(ex, "watermark tick"); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch { break; }
        }
        StopOverlay();
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var info = await _store.GetEmployeeInfoAsync(ct);
        var officer = info?.Name?.Trim() ?? "";
        var signedIn = !string.IsNullOrWhiteSpace(officer);

        // Off when: no officer signed in, or the web Runtime Policies switch is off.
        if (!signedIn || !RuntimeFeatureFlags.Watermark())
        {
            StopOverlay();
            return;
        }

        var running = _proc is { HasExited: false };
        // Re-launch if not running, or if the signed-in officer changed.
        if (!running || _shownFor != officer)
        {
            StopOverlay();
            StartOverlay(officer);
            _shownFor = officer;
        }
    }

    private void StartOverlay(string officer)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return;
        var pc = Environment.MachineName;
        // Seat / room / floor set on the web (PC page), delivered via pc_settings.json; PC name if none.
        var seat = RuntimeFeatureFlags.SeatLabel();
        try
        {
            _proc = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"--watermark --officer=\"{Sanitize(officer)}\" --seat=\"{Sanitize(seat)}\" --pc=\"{Sanitize(pc)}\" --parent={Environment.ProcessId}",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            _logger.LogInformation("watermark overlay started for {Officer}", officer);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "watermark launch");
            _proc = null;
        }
    }

    private void StopOverlay()
    {
        var p = _proc;
        _proc = null;
        _shownFor = "";
        if (p is null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* ignore */ }
        try { p.Dispose(); } catch { /* ignore */ }
    }

    private static string Sanitize(string s) => s.Replace("\"", "", StringComparison.Ordinal).Trim();
}
