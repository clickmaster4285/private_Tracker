using System.Management;
using Microsoft.Extensions.Logging;

namespace AlphaAITracker.Service;

/// <summary>
/// Fixed internal disk / partition change → one security alert per event.
/// Detects a drive letter vanishing (disk removed, unplugged SATA/NVMe, volume deleted) or a new
/// fixed volume appearing. Removable USB sticks stay on <see cref="UsbPlugAlertWorker"/>.
/// Runtime Policies <c>diskChangeAlerts</c> (default ON).
/// </summary>
public sealed class FixedDriveAlertWorker : BackgroundService
{
    private readonly ILogger<FixedDriveAlertWorker> _log;

    public FixedDriveAlertWorker(ILogger<FixedDriveAlertWorker> log) => _log = log;

    /// <summary>Runtime Policies "Alert when a disk is removed or added" (null = older server → on).</summary>
    internal static bool Enabled
    {
        get
        {
            var f = ClientFlagsStore.Current;
            if (f is { DlpEnabled: false }) return false;
            return f?.DiskChangeAlerts ?? true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        // Baseline at start: drives already present are not "added now".
        var known = Snapshot();
        _log.LogInformation("Fixed-disk alerts: watching ({Count} volume(s) at start)", known.Count);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!Enabled || TrackingStop.Active)
                {
                    known = Snapshot(); // stay in sync while paused so a later enable does not flood
                }
                else
                {
                    var now = Snapshot();
                    foreach (var d in now.Values.Where(d => !known.ContainsKey(d.Key)))
                    {
                        var detail = $"Fixed disk / volume added: {d.Root} " +
                                     $"({d.Label}, {FormatBytes(d.TotalBytes)}, {d.FileSystem}" +
                                     (d.Serial.Length > 0 ? $", serial {d.Serial}" : "") + ").";
                        _log.LogWarning("Disk added: {Detail}", detail);
                        MachineAccountWorker.RaiseSecurityAlert("disk_added", "high", detail, action: "alerted");
                        OfflineTamperGuard.OnUnusualActivity("fixed disk added: " + d.Root);
                    }
                    foreach (var d in known.Values.Where(d => !now.ContainsKey(d.Key)))
                    {
                        var detail = $"Fixed disk / volume removed or changed: {d.Root} " +
                                     $"({d.Label}, {FormatBytes(d.TotalBytes)}, {d.FileSystem}" +
                                     (d.Serial.Length > 0 ? $", serial {d.Serial}" : "") +
                                     "). Someone may have removed or replaced the drive.";
                        _log.LogWarning("Disk removed: {Detail}", detail);
                        MachineAccountWorker.RaiseSecurityAlert("disk_removed", "critical", detail, action: "alerted");
                        OfflineTamperGuard.OnUnusualActivity("fixed disk removed: " + d.Root);
                    }
                    // Same letter, different size/serial = the volume behind the letter changed.
                    foreach (var d in now.Values)
                    {
                        if (!known.TryGetValue(d.Key, out var old)) continue;
                        if (old.TotalBytes == d.TotalBytes &&
                            string.Equals(old.Serial, d.Serial, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(old.FileSystem, d.FileSystem, StringComparison.OrdinalIgnoreCase))
                            continue;
                        var detail =
                            $"Fixed disk / volume changed on {d.Root}: was {FormatBytes(old.TotalBytes)} {old.FileSystem}" +
                            (old.Serial.Length > 0 ? $" serial {old.Serial}" : "") +
                            $" → now {FormatBytes(d.TotalBytes)} {d.FileSystem}" +
                            (d.Serial.Length > 0 ? $" serial {d.Serial}" : "") + ".";
                        _log.LogWarning("Disk changed: {Detail}", detail);
                        MachineAccountWorker.RaiseSecurityAlert("disk_changed", "critical", detail, action: "alerted");
                        OfflineTamperGuard.OnUnusualActivity("fixed disk changed: " + d.Root);
                    }
                    known = now;
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Fixed-disk alert pass failed");
            }
            try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private static Dictionary<string, DriveSnap> Snapshot()
    {
        var map = new Dictionary<string, DriveSnap>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed) continue;
                // BitLocker-locked / not-ready volumes: keep watching by letter only so a lock
                // does not look like a removal; we do not alert on IsReady flips alone.
                if (!d.IsReady) continue;
                if (d.TotalSize <= 0) continue;
                var root = d.RootDirectory.FullName; // "C:\"
                var key = root.TrimEnd('\\').ToUpperInvariant();
                var serial = VolumeSerial(root);
                map[key] = new DriveSnap(
                    key, root,
                    string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel.Trim(),
                    d.DriveFormat ?? "",
                    d.TotalSize,
                    serial);
            }
            catch { /* drive vanished mid-read */ }
        }
        return map;
    }

    private static string VolumeSerial(string root)
    {
        try
        {
            // WMI Win32_LogicalDisk.VolumeSerialNumber — stable across remounts of the same volume.
            using var q = new ManagementObjectSearcher(
                "SELECT VolumeSerialNumber FROM Win32_LogicalDisk WHERE DeviceID='" +
                root.TrimEnd('\\').Replace("'", "") + "'");
            foreach (ManagementObject o in q.Get())
            {
                using (o)
                {
                    var s = o["VolumeSerialNumber"]?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(s)) return s!;
                }
            }
        }
        catch { /* WMI unavailable */ }
        return "";
    }

    private static string FormatBytes(long n)
    {
        if (n >= 1L << 40) return $"{n / (double)(1L << 40):0.#} TB";
        if (n >= 1L << 30) return $"{n / (double)(1L << 30):0.#} GB";
        if (n >= 1L << 20) return $"{n / (double)(1L << 20):0.#} MB";
        return $"{n} B";
    }

    private sealed record DriveSnap(
        string Key, string Root, string Label, string FileSystem, long TotalBytes, string Serial);
}
