using AlphaAITracker.Service;
using Xunit;

namespace client.Tests;

/// <summary>
/// Shared shift PC: a coworker's camera detection must never open the internet for the
/// employee who is signed in now, and with the gate on lockdown is always applied.
/// </summary>
public class CameraGateStateTests
{
    private static CameraGateState.Snapshot Seen(string emp) =>
        new() { Open = true, Reason = "seen", EmployeeId = emp };

    [Fact]
    public void OpenForTheSameEmployee() =>
        Assert.True(CameraGateState.IsOpenFor(Seen("EMP-10012"), "EMP-10012"));

    [Fact]
    public void CoworkerSeen_DoesNotOpenForActiveEmployee() =>
        Assert.False(CameraGateState.IsOpenFor(Seen("EMP-10012"), "EMP-10014"));

    [Fact]
    public void NobodyActive_IsClosed() =>
        Assert.False(CameraGateState.IsOpenFor(Seen("EMP-10012"), ""));

    [Fact]
    public void NotSeen_IsClosed() =>
        Assert.False(CameraGateState.IsOpenFor(
            new CameraGateState.Snapshot { Open = false, Reason = "no_shift", EmployeeId = "EMP-10014" }, "EMP-10014"));

    [Fact]
    public void EmployeeMatchIgnoresCase() =>
        Assert.True(CameraGateState.IsOpenFor(Seen("emp-10012"), "EMP-10012"));

    [Theory]
    [InlineData(false, false, false)] // published lockdown off
    [InlineData(true, true, true)]    // admin pause
    [InlineData(false, false, true)]  // local lockdown switch off
    public void GateOn_AlwaysWantsLockdown(bool networkLockdown, bool paused, bool bundleLockdown) =>
        Assert.True(CameraGateState.WantLockdown(true, networkLockdown, paused, bundleLockdown));

    [Fact]
    public void GateOff_FollowsLockdownSettings()
    {
        Assert.True(CameraGateState.WantLockdown(false, true, false, true));
        Assert.False(CameraGateState.WantLockdown(false, true, true, true));
        Assert.False(CameraGateState.WantLockdown(false, true, false, false));
    }
}
