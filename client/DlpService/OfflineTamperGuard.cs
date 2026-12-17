using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// Tracks whether this PC can reach the management server, and turns unusual activity into a
/// local speaker siren while offline (Runtime Policies <c>offlineTamperSiren</c>).
/// Also watches for shutdown / restart (power button) and raises a security alert.
/// </summary>
public sealed class OfflineTamperGuard : BackgroundService
{
    private readonly DlpConfig _cfg;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<OfflineTamperGuard> _log;
    private static volatile bool _offline;
    private static ILogger? _staticLog;
    private static DateTimeOffset _snoozeUntil = DateTimeOffset.MinValue;
    private int _failStreak;

    public OfflineTamperGuard(DlpConfig cfg, IHttpClientFactory http, ILogger<OfflineTamperGuard> log)
    {
        _cfg = cfg;
        _http = http;
        _log = log;
        _staticLog = log;
    }

    /// <summary>True when the last reachability probes failed (PC cannot talk to the server).</summary>
    internal static bool IsOffline => _offline;

    /// <summary>
    /// Runtime Policies "Offline tamper siren" (null = older server → on). Requires DLP master on.
    /// </summary>
    internal static bool SirenEnabled
    {
        get
        {
            var f = ClientFlagsStore.Current;
            if (f is { DlpEnabled: false }) return false;
            return f?.OfflineTamperSiren ?? true;
        }
    }

    /// <summary>True while an admin "Stop siren" command is still holding the siren quiet.</summary>
    internal static bool SirenSnoozed => DateTimeOffset.UtcNow < _snoozeUntil;

    /// <summary>
    /// Admin "Stop siren" (web): stop any siren sounding now and keep it quiet for a short window so
    /// it cannot immediately re-sound from the same condition.
    /// </summary>
    internal static void StopAndSnooze(int minutes = 10)
    {
        _snoozeUntil = DateTimeOffset.UtcNow.AddMinutes(Math.Clamp(minutes, 1, 240));
        TamperSiren.Stop();
        _staticLog?.LogWarning("Tamper siren stopped by admin; snoozed {Minutes} min", minutes);
    }

    /// <summary>Call from disk / USB / power detectors when something unusual happens.</summary>
    internal static void OnUnusualActivity(string reason)
    {
        if (!SirenEnabled) return;
        if (SirenSnoozed) return;       // admin pressed Stop siren
        if (ConsolePause.Active) return; // admin at the screen / restrictions removed
        if (!IsOffline) return;
        _staticLog?.LogWarning("Offline tamper siren: {Reason}", reason);
        TamperSiren.Sound(_staticLog, seconds: 60);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        HookPowerEvents();
        PowerButtonGuard.Start(_log);
        AdminInboundGuard.Start(_log);
        _log.LogInformation("Offline tamper guard: watching server reachability + power button");
        // Give registration a moment on first boot.
        try { await Task.Delay(TimeSpan.FromSeconds(8), ct); } catch { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var ok = await ProbeAsync(ct);
                if (ok)
                {
                    if (_offline)
                    {
                        _log.LogInformation("Server reachable again — stopping offline siren");
                        TamperSiren.Stop();
                    }
                    _failStreak = 0;
                    _offline = false;
                }
                else
                {
                    _failStreak++;
                    // Need a few failures so a 1–2 s API restart does not sound the siren.
                    if (_failStreak >= 3 && !_offline)
                    {
                        _offline = true;
                        _log.LogWarning("PC offline from server (tamper siren armed)");
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Offline probe failed");
                _failStreak++;
                if (_failStreak >= 3) _offline = true;
            }
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch { break; }
        }
    }

    private async Task<bool> ProbeAsync(CancellationToken ct)
    {
        if (MachineAccountWorker.CurrentMachineAuth(_cfg) is not { } auth)
        {
            // Not registered yet — do not treat as "offline tamper" (no baseline).
            return true;
        }
        var client = _http.CreateClient("dlp");
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{auth.ServerUrl}/api/v1/server-time");
        req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var resp = await client.SendAsync(req, cts.Token);
            // 401 still means the server answered (network OK).
            return (int)resp.StatusCode < 500;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false; // our 5 s cap
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    private void HookPowerEvents()
    {
        try
        {
            // SystemEvents needs a Win32 message pump; run one on a dedicated STA thread
            // (no WinForms reference — PeekMessage / DispatchMessage only).
            var t = new Thread(() =>
            {
                try
                {
                    SystemEvents.SessionEnding += (_, e) =>
                    {
                        var why = e.Reason == SessionEndReasons.SystemShutdown
                            ? "Power button / shutdown or restart"
                            : "Windows session ending";
                        _log.LogWarning("Power / session ending: {Why}", why);
                        if (!TrackingStop.Active)
                        {
                            MachineAccountWorker.RaiseSecurityAlert(
                                "power_button", "critical",
                                $"{why} detected on this PC.",
                                action: "alerted");
                        }
                        OnUnusualActivity(why);
                    };
                    SystemEvents.PowerModeChanged += (_, e) =>
                    {
                        if (e.Mode != PowerModes.Suspend) return;
                        _log.LogWarning("PC entering sleep / hibernate");
                        if (!TrackingStop.Active)
                        {
                            MachineAccountWorker.RaiseSecurityAlert(
                                "power_suspend", "high",
                                "PC is entering sleep or hibernate.",
                                action: "alerted");
                        }
                        OnUnusualActivity("sleep / hibernate");
                    };
                    NativeMessagePump.Run();
                }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "Power-event pump ended");
                }
            })
            {
                IsBackground = true,
                Name = "Alpha-OfflineTamper-Power",
            };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not hook power-button events");
        }
    }

    /// <summary>Minimal Win32 message loop so <see cref="SystemEvents"/> delivers callbacks.</summary>
    private static class NativeMessagePump
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr Hwnd;
            public uint Message;
            public IntPtr WParam;
            public IntPtr LParam;
            public uint Time;
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint min, uint max);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        internal static void Run()
        {
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        // Service stop during a real shutdown: still raise once if we are offline.
        try
        {
            if (_offline && SirenEnabled && !TrackingStop.Active)
            {
                MachineAccountWorker.RaiseSecurityAlert(
                    "power_button", "critical",
                    "Alpha service stopping while the PC was offline from the server (possible shutdown).",
                    action: "alerted");
                OnUnusualActivity("service stop while offline");
            }
        }
        catch { /* best effort */ }
        return base.StopAsync(cancellationToken);
    }
}
