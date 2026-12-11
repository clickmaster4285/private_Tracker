using AlphaAITracker.Service;
using Xunit;

namespace client.Tests;

/// <summary>
/// Rules added when AppLocker started to be really enforced (MDM channel, Windows 11 Pro).
/// </summary>
public class AppLockerMdmRulesTests
{
    [Fact]
    public void LocalSystem_MayRunAnything_EmployeeShellsStayClosed()
    {
        var svc = AppAllowEnforcer.ServiceAccountPaths().ToList();
        Assert.Contains(svc, r => r.Path == "*" && r.Sid == "S-1-5-18");
        // No wide rule for Everyone or users.
        Assert.DoesNotContain(svc, r => r.Sid == "S-1-1-0" || r.Sid == "S-1-5-32-545");

        var everyone = AppAllowEnforcer.BootstrapPaths().ToList();
        Assert.DoesNotContain(everyone, p => p.Contains("powershell", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(everyone, p => p.EndsWith(@"\cmd.exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(everyone, p => p.EndsWith(@"\rundll32.exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(everyone, p => p == "*" || p.Equals(@"%WINDIR%\*", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DriverHelpers_AndWindowsSecurityTray_AreAllowed()
    {
        var everyone = AppAllowEnforcer.BootstrapPaths().ToList();
        Assert.Contains(everyone, p => p.Equals(@"%SYSTEM32%\DriverStore\FileRepository\*", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(everyone, p => p.Equals(@"%SYSTEM32%\SecurityHealth\*", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(everyone, p => p.Equals(@"%SYSTEM32%\PickerHost.exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PnpEnumerator_ReadsPresentDevices_WithoutPowerShell()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var devices = client.Core.WindowsPnpEnumerator.EnumeratePresent();
        Assert.NotEmpty(devices);
        Assert.All(devices, d => Assert.False(string.IsNullOrWhiteSpace(d.InstanceId)));
        Assert.Contains(devices, d => !string.IsNullOrEmpty(d.Class) && !string.IsNullOrEmpty(d.FriendlyName));
        Assert.Contains(devices, d => d.Status == "OK");
    }

    [Fact]
    public void WebView2_IsAllowed_ForBackupKiller()
    {
        var m = AppProcessGuard.BuildAllowMatchers(Array.Empty<AllowAppEntry>());
        Assert.True(AppProcessGuard.IsPathAllowed(
            @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\145.0.3800.97\msedgewebview2.exe", m));
        Assert.False(AppProcessGuard.IsPathAllowed(@"C:\Windows\System32\notepad.exe", m));
    }
}
