using System.Management;
using Microsoft.Extensions.Logging;

namespace AlphaAITracker.Service;

/// <summary>
/// Fixed internal disk / partition change → one security alert per event.
/// Detects a drive letter vanishing (disk removed, unplugged SATA/NVMe, volume deleted) or a new
/// fixed volume appearing — also when it was done while the PC was switched off: the drive list is
/// kept in <c>dlp\fixed_drives.json</c> and compared at the next start. Removable USB sticks stay on <see cref="UsbPlugAlertWorker"/>.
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

    /// <summary>
    /// The drives seen last time, kept on disk so a disk taken out or swapped while the PC was
    /// switched off (the usual way to do it) is noticed at the next start.
    /// </summary>
    internal static string BaselinePath => Path.Combine(DlpDataPaths.DlpRoot, "fixed_drives.json");

    // Windows mounts / unlocks data volumes a little after the service starts.
    private static readonly TimeSpan StartSettle = TimeSpan.FromSeconds(45);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        var saved = LoadBaseline(BaselinePath);
        Dictionary<string, DriveSnap> known;
        if (saved == null)
        {
            // First run on this PC: drives already present are not "added now".
            known = Snapshot();
            SaveBaseline(BaselinePath, known);
            _log.LogInformation("Fixed-disk alerts: watching ({Count} volume(s) at start, first run)", known.Count);
        }
        else
        {
            try { await Task.Delay(StartSettle, ct); } catch (OperationCanceledException) { return; }
            var now = Snapshot();
            var present = PresentLetters();
            if (Enabled && !TrackingStop.Active)
            {
                var events = Diff(saved, now, present, sinceLastRun: true);
                foreach (var e in events) Raise(e);
                _log.LogInformation("Fixed-disk alerts: watching ({Count} volume(s) at start, {Changes} change(s) since the last run)",
                    now.Count, events.Count);
            }
            known = Merge(saved, now, present);
            SaveBaseline(BaselinePath, known);
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = Snapshot();
                var present = PresentLetters();
                if (Enabled && !TrackingStop.Active)
                    foreach (var e in Diff(known, now, present, sinceLastRun: false)) Raise(e);
                // Paused: stay in sync so a later enable does not flood.
                var next = Merge(known, now, present);
                if (!SameSet(known, next)) SaveBaseline(BaselinePath, next);
                known = next;
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Fixed-disk alert pass failed");
            }
            try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private void Raise(DriveEvent e)
    {
        _log.LogWarning("{Type}: {Detail}", e.Type, e.Detail);
        MachineAccountWorker.RaiseSecurityAlert(e.Type, e.Severity, e.Detail, action: "alerted");
        OfflineTamperGuard.OnUnusualActivity(e.SirenReason);
    }

    /// <summary>
    /// What changed between two drive lists. <paramref name="presentLetters"/> = every fixed drive
    /// letter Windows shows right now, ready or not: a letter that is still there but not readable
    /// (BitLocker-locked, still mounting) is NOT a removal. <paramref name="sinceLastRun"/> = the
    /// comparison at service start against the list saved before the PC was switched off.
    /// </summary>
    internal static List<DriveEvent> Diff(
        IReadOnlyDictionary<string, DriveSnap> known,
        IReadOnlyDictionary<string, DriveSnap> now,
        IReadOnlyCollection<string> presentLetters,
        bool sinceLastRun)
    {
        var events = new List<DriveEvent>();
        var when = sinceLastRun ? " This happened while the PC was switched off or the Alpha service was stopped." : "";
        string Describe(DriveSnap d) =>
            $"{d.Root} ({d.Label}, {FormatBytes(d.TotalBytes)}, {d.FileSystem}" +
            (d.Serial.Length > 0 ? $", serial {d.Serial}" : "") + ")";

        foreach (var d in now.Values.Where(d => !known.ContainsKey(d.Key)).OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase))
            events.Add(new DriveEvent("disk_added", "high",
                $"Fixed disk / volume added: {Describe(d)}.{when}", "fixed disk added: " + d.Root));

        foreach (var d in known.Values.Where(d => !now.ContainsKey(d.Key)).OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (presentLetters.Contains(d.Key, StringComparer.OrdinalIgnoreCase)) continue; // locked / not ready
            events.Add(new DriveEvent("disk_removed", "critical",
                $"Fixed disk / volume removed or changed: {Describe(d)}. Someone may have removed or replaced the drive.{when}",
                "fixed disk removed: " + d.Root));
        }

        // Same letter, different size / serial / file system = the volume behind the letter changed.
        foreach (var d in now.Values.OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!known.TryGetValue(d.Key, out var old) || SameVolume(old, d)) continue;
            events.Add(new DriveEvent("disk_changed", "critical",
                $"Fixed disk / volume changed on {d.Root}: was {FormatBytes(old.TotalBytes)} {old.FileSystem}" +
                (old.Serial.Length > 0 ? $" serial {old.Serial}" : "") +
                $" → now {FormatBytes(d.TotalBytes)} {d.FileSystem}" +
                (d.Serial.Length > 0 ? $" serial {d.Serial}" : "") + $".{when}",
                "fixed disk changed: " + d.Root));
        }
        return events;
    }

    /// <summary>The list to remember: what is readable now, plus known drives that are present but not readable yet.</summary>
    internal static Dictionary<string, DriveSnap> Merge(
        IReadOnlyDictionary<string, DriveSnap> known,
        IReadOnlyDictionary<string, DriveSnap> now,
        IReadOnlyCollection<string> presentLetters)
    {
        var next = new Dictionary<string, DriveSnap>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in now.Values) next[d.Key] = d;
        foreach (var d in known.Values)
            if (!next.ContainsKey(d.Key) && presentLetters.Contains(d.Key, StringComparer.OrdinalIgnoreCase))
                next[d.Key] = d;
        return next;
    }

    private static bool SameVolume(DriveSnap a, DriveSnap b) =>
        a.TotalBytes == b.TotalBytes &&
        string.Equals(a.Serial, b.Serial, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.FileSystem, b.FileSystem, StringComparison.OrdinalIgnoreCase);

    private static bool SameSet(IReadOnlyDictionary<string, DriveSnap> a, IReadOnlyDictionary<string, DriveSnap> b) =>
        a.Count == b.Count && a.Values.All(d => b.TryGetValue(d.Key, out var o) && SameVolume(d, o));

    /// <summary>Saved drive list; null when there is none yet (first run) or it cannot be read.</summary>
    internal static Dictionary<string, DriveSnap>? LoadBaseline(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var list = System.Text.Json.JsonSerializer.Deserialize<List<DriveSnap>>(File.ReadAllText(path));
            if (list == null) return null;
            var map = new Dictionary<string, DriveSnap>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in list)
            {
                if (d == null || string.IsNullOrWhiteSpace(d.Key)) continue;
                map[d.Key] = d with
                {
                    Root = d.Root ?? d.Key + "\\", Label = d.Label ?? "", FileSystem = d.FileSystem ?? "", Serial = d.Serial ?? "",
                };
            }
            return map;
        }
        catch
        {
            return null; // damaged file: start again from what is there now
        }
    }

    internal static void SaveBaseline(string path, IReadOnlyDictionary<string, DriveSnap> drives)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(
                drives.Values.OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase).ToList()));
            File.Move(tmp, path, overwrite: true);
        }
        catch { /* best effort: the next change writes it again */ }
    }

    /// <summary>Every fixed drive letter Windows shows right now ("C:"), ready or not.</summary>
    private static HashSet<string> PresentLetters()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType == DriveType.Fixed)
                    set.Add(d.RootDirectory.FullName.TrimEnd('\\').ToUpperInvariant());
            }
            catch { /* drive vanished mid-read */ }
        }
        return set;
    }

    private static Dictionary<string, DriveSnap> Snapshot()
    {
        var map = new Dictionary<string, DriveSnap>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed) continue;
                // BitLocker-locked / not-ready volumes are not readable; PresentLetters keeps
                // them from looking like a removal.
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

    internal static string FormatBytes(long n)
    {
        if (n >= 1L << 40) return $"{n / (double)(1L << 40):0.#} TB";
        if (n >= 1L << 30) return $"{n / (double)(1L << 30):0.#} GB";
        if (n >= 1L << 20) return $"{n / (double)(1L << 20):0.#} MB";
        return $"{n} B";
    }

    internal sealed record DriveSnap(
        string Key, string Root, string Label, string FileSystem, long TotalBytes, string Serial);

    /// <summary>One alert to raise: dlp_alerts type + severity + text, and the offline siren reason.</summary>
    internal sealed record DriveEvent(string Type, string Severity, string Detail, string SirenReason);
}
