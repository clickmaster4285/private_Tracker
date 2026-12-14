using AlphaAITracker.Service;
using Xunit;
using DriveSnap = AlphaAITracker.Service.FixedDriveAlertWorker.DriveSnap;

namespace client.Tests;

/// <summary>
/// Fixed-disk change alerts: what counts as added / removed / changed, also for a disk swapped
/// while the PC was switched off (the saved drive list is compared at the next start).
/// </summary>
public class FixedDriveAlertTests
{
    private const long Gb = 1L << 30;

    private static DriveSnap Drive(string letter, long gb, string serial, string fs = "NTFS", string label = "Local Disk") =>
        new(letter + ":", letter + @":\", label, fs, gb * Gb, serial);

    private static Dictionary<string, DriveSnap> Set(params DriveSnap[] drives) =>
        drives.ToDictionary(d => d.Key, StringComparer.OrdinalIgnoreCase);

    private static string[] Letters(params string[] letters) => letters;

    [Fact]
    public void NothingChanged_NoAlert()
    {
        var drives = Set(Drive("C", 256, "AAAA1111"), Drive("D", 1000, "BBBB2222"));
        Assert.Empty(FixedDriveAlertWorker.Diff(drives, Set(drives.Values.ToArray()), Letters("C:", "D:"), sinceLastRun: false));
    }

    [Fact]
    public void DriveGone_IsCriticalRemoval()
    {
        var known = Set(Drive("C", 256, "AAAA1111"), Drive("D", 1000, "BBBB2222"));
        var now = Set(Drive("C", 256, "AAAA1111"));
        var e = Assert.Single(FixedDriveAlertWorker.Diff(known, now, Letters("C:"), sinceLastRun: false));
        Assert.Equal("disk_removed", e.Type);
        Assert.Equal("critical", e.Severity);
        Assert.Contains(@"D:\", e.Detail);
        Assert.Contains("BBBB2222", e.Detail);
        Assert.DoesNotContain("switched off", e.Detail);
    }

    [Fact]
    public void NewDrive_IsHighAdded()
    {
        var known = Set(Drive("C", 256, "AAAA1111"));
        var now = Set(Drive("C", 256, "AAAA1111"), Drive("E", 500, "CCCC3333"));
        var e = Assert.Single(FixedDriveAlertWorker.Diff(known, now, Letters("C:", "E:"), sinceLastRun: false));
        Assert.Equal("disk_added", e.Type);
        Assert.Equal("high", e.Severity);
        Assert.Contains(@"E:\", e.Detail);
    }

    [Theory]
    [InlineData(1000, "DDDD4444", "NTFS")] // another disk of the same size
    [InlineData(2000, "BBBB2222", "NTFS")] // another size
    [InlineData(1000, "BBBB2222", "exFAT")] // re-formatted
    public void SameLetterOtherVolume_IsChanged(long gb, string serial, string fs)
    {
        var known = Set(Drive("C", 256, "AAAA1111"), Drive("D", 1000, "BBBB2222"));
        var now = Set(Drive("C", 256, "AAAA1111"), Drive("D", gb, serial, fs));
        var e = Assert.Single(FixedDriveAlertWorker.Diff(known, now, Letters("C:", "D:"), sinceLastRun: false));
        Assert.Equal("disk_changed", e.Type);
        Assert.Equal("critical", e.Severity);
        Assert.Contains(@"D:\", e.Detail);
    }

    [Fact]
    public void SerialLetterCase_IsNotAChange()
    {
        var known = Set(Drive("D", 1000, "bbbb2222"));
        var now = Set(Drive("D", 1000, "BBBB2222"));
        Assert.Empty(FixedDriveAlertWorker.Diff(known, now, Letters("D:"), sinceLastRun: false));
    }

    [Fact]
    public void LockedOrNotReadyDrive_IsNotARemoval()
    {
        // D: is still there (Windows lists the letter) but cannot be read: BitLocker-locked / mounting.
        var known = Set(Drive("C", 256, "AAAA1111"), Drive("D", 1000, "BBBB2222"));
        var now = Set(Drive("C", 256, "AAAA1111"));
        Assert.Empty(FixedDriveAlertWorker.Diff(known, now, Letters("C:", "D:"), sinceLastRun: false));
        // …and it stays remembered, so a later real removal is still noticed.
        var next = FixedDriveAlertWorker.Merge(known, now, Letters("C:", "D:"));
        Assert.True(next.ContainsKey("D:"));
        var e = Assert.Single(FixedDriveAlertWorker.Diff(next, now, Letters("C:"), sinceLastRun: false));
        Assert.Equal("disk_removed", e.Type);
    }

    [Fact]
    public void Merge_DropsADriveThatIsReallyGone()
    {
        var known = Set(Drive("C", 256, "AAAA1111"), Drive("D", 1000, "BBBB2222"));
        var now = Set(Drive("C", 256, "AAAA1111"));
        var next = FixedDriveAlertWorker.Merge(known, now, Letters("C:"));
        Assert.Equal(new[] { "C:" }, next.Keys.ToArray());
    }

    [Fact]
    public void SwappedWhileThePcWasOff_IsReportedAtStart()
    {
        // Saved before shutdown: C: + D:. After power-on D: is another disk and E: is new.
        var saved = Set(Drive("C", 256, "AAAA1111"), Drive("D", 1000, "BBBB2222"));
        var now = Set(Drive("C", 256, "AAAA1111"), Drive("D", 500, "EEEE5555"), Drive("E", 120, "FFFF6666"));
        var events = FixedDriveAlertWorker.Diff(saved, now, Letters("C:", "D:", "E:"), sinceLastRun: true);
        Assert.Equal(new[] { "disk_added", "disk_changed" }, events.Select(e => e.Type).ToArray());
        Assert.All(events, e => Assert.Contains("while the PC was switched off", e.Detail));
    }

    [Fact]
    public void RemovedWhileThePcWasOff_IsReportedAtStart()
    {
        var saved = Set(Drive("C", 256, "AAAA1111"), Drive("D", 1000, "BBBB2222"));
        var now = Set(Drive("C", 256, "AAAA1111"));
        var e = Assert.Single(FixedDriveAlertWorker.Diff(saved, now, Letters("C:"), sinceLastRun: true));
        Assert.Equal("disk_removed", e.Type);
        Assert.Contains("while the PC was switched off", e.Detail);
    }

    [Fact]
    public void Baseline_SurvivesARestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "alpha-drive-test-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "fixed_drives.json");
        try
        {
            Assert.Null(FixedDriveAlertWorker.LoadBaseline(path)); // first run: nothing saved

            var drives = Set(Drive("C", 256, "AAAA1111", label: "Windows"), Drive("D", 1000, "BBBB2222", "ReFS", "Data"));
            FixedDriveAlertWorker.SaveBaseline(path, drives);
            var loaded = FixedDriveAlertWorker.LoadBaseline(path);

            Assert.NotNull(loaded);
            Assert.Equal(2, loaded!.Count);
            Assert.Equal(drives["D:"], loaded["d:"]); // same values, letter case ignored
            Assert.Empty(FixedDriveAlertWorker.Diff(loaded, drives, Letters("C:", "D:"), sinceLastRun: true));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void DamagedBaseline_IsTreatedAsFirstRun()
    {
        var path = Path.Combine(Path.GetTempPath(), "alpha-drive-bad-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{ not json");
            Assert.Null(FixedDriveAlertWorker.LoadBaseline(path));
        }
        finally
        {
            try { File.Delete(path); } catch { /* ignore */ }
        }
    }
}
