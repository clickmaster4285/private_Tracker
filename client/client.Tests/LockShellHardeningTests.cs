using AlphaAITracker.Service;
using Xunit;

namespace client.Tests;

public class LockShellHardeningTests
{
    [Theory]
    [InlineData(true, false, false, false, true)]   // employee, DLP on → settings on
    [InlineData(true, false, true, false, false)]   // administrator → never touched
    [InlineData(true, false, false, true, false)]   // restrictions removed on the web → back
    [InlineData(true, true, false, false, false)]   // tracker being removed → back
    [InlineData(false, false, false, false, false)] // DLP switched off → back
    public void Want_only_for_restricted_standard_accounts(bool dlp, bool removing, bool admin, bool paused, bool expected) =>
        Assert.Equal(expected, LockShellHardening.Want(dlp, removing, admin, paused));

    [Fact]
    public void Settings_are_per_user_and_unique()
    {
        Assert.Equal(LockShellHardening.Items.Length, LockShellHardening.Items.Select(i => i.Id.ToLowerInvariant()).Distinct().Count());
        // Per-user hive only (HKU\<sid>\Software\…): administrators and the machine stay untouched.
        Assert.All(LockShellHardening.Items, i => Assert.StartsWith(@"Software\", i.Key));
        Assert.Contains(LockShellHardening.Items, i => i.Name == "NoWinKeys" && i.Value == 1);
        Assert.Contains(LockShellHardening.Items, i => i.Name == "AllowEdgeSwipe" && i.Value == 0);
        Assert.Contains(LockShellHardening.Items, i => i.Name == "NoToastApplicationNotification" && i.Value == 1);
        Assert.Contains(LockShellHardening.Items, i => i.Name == "ThreeFingerTapEnabled" && i.Value == 0);
        Assert.Contains(LockShellHardening.Items, i => i.Name == "ScoobeSystemSettingEnabled" && i.Value == 0);
    }
}
