using AlphaAITracker.Service;
using Xunit;
using static AlphaAITracker.Service.ProfileRepair;

namespace client.Tests;

/// <summary>
/// Lab PC TEST (2026-12-05): C:\Users\AlphaGate was deleted by hand, Windows kept
/// ProfileList\&lt;SID&gt;.bak → C:\Users\AlphaGate and signed the gate in with a new temporary
/// profile every time (85 C:\Users\TEMP.Test.* folders). The repair plan must break that.
/// </summary>
public class ProfileRepairTests
{
    private static Entry Real(string path, bool exists = true, int state = 0) => new(path, state, exists);

    [Theory]
    [InlineData(@"C:\Users\TEMP", true)]
    [InlineData(@"C:\Users\TEMP.Test.085", true)]
    [InlineData(@"C:\Users\temp.TEST", true)]
    [InlineData(@"C:\Users\Temperature", false)]
    [InlineData(@"C:\Users\AlphaGate", false)]
    [InlineData("", false)]
    public void TempPath(string path, bool expected) => Assert.Equal(expected, IsTempPath(path));

    [Fact]
    public void LabCase_TempMain_DeadBackup_RemovesBoth()
    {
        var plan = Plan(Real(@"C:\Users\TEMP.Test.085", state: 18948), Real(@"C:\Users\AlphaGate", exists: false, state: 32768));
        Assert.Equal(new[] { RepairStep.RemoveBackup, RepairStep.RemoveMain }, plan);
    }

    [Fact]
    public void FolderDeleted_NoBackup_RemovesMain()
    {
        Assert.Equal(new[] { RepairStep.RemoveMain }, Plan(Real(@"C:\Users\fahad", exists: false), null));
    }

    [Fact]
    public void BackupFolderStillThere_IsRestored()
    {
        Assert.Equal(new[] { RepairStep.RestoreBackup },
            Plan(Real(@"C:\Users\TEMP", state: StateTemporary), Real(@"C:\Users\AlphaGate")));
        Assert.Equal(new[] { RepairStep.RestoreBackup }, Plan(null, Real(@"C:\Users\AlphaGate")));
    }

    [Fact]
    public void HealthyProfile_IsLeftAlone()
    {
        Assert.Empty(Plan(Real(@"C:\Users\amirj"), null));
        // A stale backup next to a healthy profile: only the dead backup goes.
        Assert.Equal(new[] { RepairStep.RemoveBackup }, Plan(Real(@"C:\Users\amirj"), Real(@"C:\Users\old", exists: false)));
    }

    [Fact]
    public void NoEntries_NothingToDo() => Assert.Empty(Plan(null, null));
}
