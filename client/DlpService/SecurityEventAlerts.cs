using System.Diagnostics.Eventing.Reader;

namespace AlphaAITracker.Service;

/// <summary>
/// USB storage plug in / plug out → one alert for EVERY event (never merged).
/// Plug in, out, in, out = 4 alerts. Works while USB storage is blocked too: a blocked stick never
/// gets a drive letter, but its USB device still appears (with a "service disabled" problem), so it
/// is watched at the device level, not the volume level. Polls every second (cfgmgr32, cheap).
/// </summary>
public sealed class UsbPlugAlertWorker : BackgroundService
{
    private readonly ILogger<UsbPlugAlertWorker> _log;

    public UsbPlugAlertWorker(ILogger<UsbPlugAlertWorker> log) => _log = log;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        // Sticks already in when the service starts are not "plugged in now": no alert for them.
        var known = SafeList().ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
        _log.LogInformation("USB plug alerts: watching ({Count} USB storage device(s) at start)", known.Count);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = SafeList().ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
                var blocked = UsbStorageBlocked();
                foreach (var d in now.Values.Where(d => !known.ContainsKey(d.Id)))
                {
                    var detail = $"USB storage device plugged in: {d.Name} ({Short(d.Id)}). " +
                                 (blocked || !d.Working ? "USB storage is blocked — the device was refused." : "USB storage is allowed — the device can be used.");
                    _log.LogWarning("USB plugged in: {Name} {Id} blocked={Blocked}", d.Name, d.Id, blocked);
                    // Restrictions removed on the web for the employee at the screen: no monitoring.
                    if (!TrackingStop.Active)
                    {
                        // USB blocked by policy: the employee's tracker locks the screen until an
                        // administrator unlocks it. Same id for both, so the web shows ONE alert, with
                        // the camera picture and the screenshot the tracker uploads.
                        var id = Guid.NewGuid().ToString();
                        var locks = (blocked || !d.Working) && UsbLockEvent.Write(id, d.Name, Short(d.Id), _log);
                        MachineAccountWorker.RaiseSecurityAlert("usb_plugged_in", blocked ? "high" : "medium",
                            locks ? detail + " The PC screen was locked until an administrator unlocks it." : detail,
                            action: blocked || !d.Working ? "blocked" : "alerted", id: id);
                        OfflineTamperGuard.OnUnusualActivity("USB storage plugged in");
                    }
                }
                foreach (var d in known.Values.Where(d => !now.ContainsKey(d.Id)))
                {
                    _log.LogWarning("USB unplugged: {Name} {Id}", d.Name, d.Id);
                    if (!TrackingStop.Active)
                    {
                        MachineAccountWorker.RaiseSecurityAlert("usb_unplugged", blocked ? "medium" : "low",
                            $"USB storage device unplugged: {d.Name} ({Short(d.Id)}).", action: "alerted");
                        OfflineTamperGuard.OnUnusualActivity("USB storage unplugged");
                    }
                }
                known = now;
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "USB plug alert pass failed");
            }
            try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private static List<UsbLiveDevices.StorageDevice> SafeList()
    {
        try { return UsbLiveDevices.ListStorage(); }
        catch { return []; }
    }

    /// <summary>USBSTOR service disabled (Start=4) = USB storage blocked on this PC.</summary>
    private static bool UsbStorageBlocked()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\USBSTOR");
            return k?.GetValue("Start") is int start && start == 4;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>"USB\VID_0781&amp;PID_5567\4C53..." → "VID_0781 PID_5567, serial 4C53...".</summary>
    private static string Short(string id)
    {
        var parts = id.Split('\\');
        if (parts.Length < 3) return id;
        return $"{parts[1].Replace('&', ' ')}, serial {parts[2]}";
    }
}

/// <summary>
/// An app the EMPLOYEE tried to open and AppLocker refused ("blocked by your organization") →
/// one alert per attempt. Reads the AppLocker event logs (EXE 8004, packaged/Store apps 8022,
/// scripts/MSI 8007) every 2 s from where it left off. AppLocker also logs every helper Windows,
/// services and our own tracker start in the background; those are dropped by looking at the
/// process that asked for the start (<see cref="AppBlockLauncher"/>). The same file refused
/// again within 10 s (Windows often logs one double-click twice) counts once; a Store app once
/// per 10 min.
/// </summary>
public sealed class AppBlockAlertWorker : BackgroundService
{
    private static readonly (string Log, int Id)[] Sources =
    [
        ("Microsoft-Windows-AppLocker/EXE and DLL", 8004),
        ("Microsoft-Windows-AppLocker/Packaged app-Execution", 8022),
        ("Microsoft-Windows-AppLocker/MSI and Script", 8007),
    ];

    private readonly ILogger<AppBlockAlertWorker> _log;
    private readonly Dictionary<string, long> _last = new();
    private readonly Dictionary<string, DateTime> _recent = new(StringComparer.OrdinalIgnoreCase);

    public AppBlockAlertWorker(ILogger<AppBlockAlertWorker> log) => _log = log;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var (log, _) in Sources) _last[log] = NewestRecordId(log); // start from now
        while (!ct.IsCancellationRequested)
        {
            foreach (var (log, id) in Sources)
            {
                try { ReadNew(log, id); }
                catch (Exception ex) { _log.LogDebug(ex, "AppLocker log {Log} read failed", log); }
            }
            try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private void ReadNew(string log, int eventId)
    {
        var from = _last.TryGetValue(log, out var v) ? v : 0;
        var q = new EventLogQuery(log, PathType.LogName, $"*[System[EventID={eventId} and EventRecordID>{from}]]");
        using var reader = new EventLogReader(q);
        for (var e = reader.ReadEvent(); e != null; e = reader.ReadEvent())
        {
            using (e)
            {
                if (e.RecordId is { } rid && rid > from) _last[log] = from = rid;
                var packaged = eventId == 8022;
                var script = eventId == 8007;
                var file = Prop(e, "FullFilePath") ?? Prop(e, "FilePath")
                           ?? Prop(e, "PackageName") ?? Prop(e, "Package") ?? "";
                if (file.Length == 0 && packaged)
                    file = AppBlockLauncher.PackageNameFromFqbn(Prop(e, "Fqbn"));
                if (file.Length == 0)
                    file = AppBlockLauncher.TargetFromDescription(SafeDescription(e));
                if (IsPowerShellNoise(file)) continue;
                // Nothing names the blocked program: an alert saying "an app" helps nobody.
                if (file.Length == 0)
                {
                    _log.LogDebug("AppLocker {Id} block without a file / package name — skipped", eventId);
                    continue;
                }

                var user = Prop(e, "TargetUser") ?? "";
                // Only a person opening something is an alert. Windows helpers, services and our
                // own tracker probes (PowerShell) are refused by AppLocker too, but nobody "tried".
                var pid = int.TryParse(Prop(e, "TargetProcessId"), out var tp) && tp > 4 ? tp : e.ProcessId ?? 0;
                var launcher = script ? AppBlockLauncher.InspectScriptHost(pid) : AppBlockLauncher.Inspect(pid);
                var origin = AppBlockLauncher.Decide(launcher, packaged, file, user);
                if (origin != BlockOrigin.User)
                {
                    _log.LogDebug("AppLocker block not alerted ({Origin}, launcher {Launcher}): {File}",
                        origin, launcher.Alive ? launcher.Path : "gone", file);
                    continue;
                }

                var key = file + "|" + user;
                var now = DateTime.UtcNow;
                // Store apps are re-activated by Windows' broker; one alert per app per 10 min.
                var window = packaged ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(10);
                if (_recent.TryGetValue(key, out var t) && now - t < window) continue;
                _recent[key] = now;
                if (_recent.Count > 500)
                    foreach (var k in _recent.Where(kv => now - kv.Value > TimeSpan.FromMinutes(10)).Select(kv => kv.Key).ToList())
                        _recent.Remove(k);
                var app = packaged ? file : Path.GetFileName(file.TrimEnd('\\'));
                _log.LogWarning("App blocked by AppLocker (opened by the user, launcher {Launcher}): {File}",
                    launcher.Alive ? launcher.Name : "gone", file);
                // Restrictions removed on the web for the employee at the screen: no monitoring.
                if (TrackingStop.Active) continue;
                MachineAccountWorker.RaiseSecurityAlert("app_blocked", "medium",
                    packaged
                        ? $"Tried to open the app {app} — blocked (not on the App Allow List)."
                        : $"Tried to open {app} — blocked (not on the App Allow List). Path: {file}");
            }
        }
    }

    /// <summary>
    /// PowerShell itself logs script-rule "blocks" for its own module files and its policy probe
    /// (__PSScriptPolicyTest_*) whenever it starts in constrained mode — nobody tried to open an
    /// app, so these are not alerts.
    /// </summary>
    private static bool IsPowerShellNoise(string file)
    {
        if (file.Length == 0) return false;
        var name = Path.GetFileName(file);
        return name.StartsWith("__PSScriptPolicyTest_", StringComparison.OrdinalIgnoreCase)
               || file.EndsWith(".psd1", StringComparison.OrdinalIgnoreCase)
               || file.EndsWith(".psm1", StringComparison.OrdinalIgnoreCase)
               || file.EndsWith(".ps1xml", StringComparison.OrdinalIgnoreCase)
               || file.EndsWith(".cdxml", StringComparison.OrdinalIgnoreCase);
    }

    private static string? SafeDescription(EventRecord e)
    {
        try { return e.FormatDescription(); }
        catch { return null; }
    }

    /// <summary>A named field of the event's EventData (via the XML — names differ per event).</summary>
    private static string? Prop(EventRecord e, string name)
    {
        try
        {
            var xml = e.ToXml();
            var tag = $"<Data Name='{name}'>";
            var i = xml.IndexOf(tag, StringComparison.Ordinal);
            if (i < 0)
            {
                tag = $"<{name}>";
                i = xml.IndexOf(tag, StringComparison.Ordinal);
            }
            if (i < 0) return null;
            i += tag.Length;
            var j = xml.IndexOf('<', i);
            var s = System.Net.WebUtility.HtmlDecode(xml[i..(j < 0 ? xml.Length : j)]).Trim();
            return s.Length == 0 ? null : s;
        }
        catch
        {
            return null;
        }
    }

    private static long NewestRecordId(string log)
    {
        try
        {
            using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName) { ReverseDirection = true });
            using var e = reader.ReadEvent();
            return e?.RecordId ?? 0;
        }
        catch
        {
            return 0;
        }
    }
}
