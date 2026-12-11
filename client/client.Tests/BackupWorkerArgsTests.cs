using AlphaAITracker.Service;
using Xunit;

namespace client.Tests;

public class BackupWorkerArgsTests
{
    private static BackupWorker.BackupDrive D(string root, bool vss) => new(root, vss);

    private static List<string> Args(params BackupWorker.BackupDrive[] d) =>
        BackupWorker.BackupArgs(d, @"C:\x\excludes.txt", 0, "PC1");

    [Fact]
    public void AllNtfs_UsesVssForEveryDrive_AndListsEveryDrive()
    {
        var a = Args(D(@"C:\", true), D(@"D:\", true));
        Assert.Contains("--use-fs-snapshot", a);
        Assert.Contains("vss.timeout=10m", a);
        Assert.DoesNotContain(a, x => x.StartsWith("vss.exclude-volumes"));
        Assert.Equal(new[] { @"C:\", @"D:\" }, a.TakeLast(2));
    }

    [Fact]
    public void FatDrive_IsBackedUp_ButKeptOutOfVss()
    {
        var a = Args(D(@"C:\", true), D(@"E:\", false), D(@"F:\", false));
        Assert.Contains("--use-fs-snapshot", a);
        Assert.Contains(@"vss.exclude-volumes=E:\;F:\", a);
        Assert.Equal(new[] { @"C:\", @"E:\", @"F:\" }, a.TakeLast(3));
    }

    [Fact]
    public void OnlyFatDrives_NoVssAtAll()
    {
        var a = Args(D(@"E:\", false));
        Assert.DoesNotContain("--use-fs-snapshot", a);
        Assert.Equal(@"E:\", a[^1]);
    }

    [Fact]
    public void UploadLimit_IsPassed()
    {
        var a = BackupWorker.BackupArgs([D(@"C:\", true)], "ex.txt", 512, "PC1");
        var i = a.IndexOf("--limit-upload");
        Assert.True(i > 0);
        Assert.Equal("512", a[i + 1]);
    }

    [Fact]
    public void SelectDrives_KeepsOnlyChosenDrivesThatArePresent()
    {
        BackupWorker.BackupDrive[] present = [D(@"C:\", true), D(@"D:\", true), D(@"E:\", false)];
        Assert.Empty(BackupWorker.SelectDrives(present, null));          // not chosen yet → nothing
        Assert.Empty(BackupWorker.SelectDrives(present, []));
        Assert.Equal(new[] { @"C:\", @"E:\" },
            BackupWorker.SelectDrives(present, [@"c:\", "E:", @"Z:\"]).Select(d => d.Root)); // Z: gone → skipped
    }

    [Fact]
    public void ExcludeLines_EscapeDollar_SoResticDoesNotExpandIt() =>
        Assert.Equal(new[] { "$$Recycle.Bin", "$$WINDOWS.~BT", @"C:\Windows\Temp" },
            BackupWorker.ExcludeFileLines(["$Recycle.Bin", " $WINDOWS.~BT ", "", @"C:\Windows\Temp"]));

    [Theory]
    [InlineData("/C/Windows/System32", @"C:\Windows\System32")]
    [InlineData("/d/Data/file.txt", @"D:\Data\file.txt")]
    [InlineData("/C", @"C:\")]
    [InlineData("/d/", @"D:\")]
    [InlineData("/CD", null)]
    [InlineData("/C/../Windows", null)]
    [InlineData("/etc/passwd", null)]
    public void WindowsPathOf_MapsSnapshotPaths(string snap, string? expected) =>
        Assert.Equal(expected, BackupWorker.WindowsPathOf(snap));
}
