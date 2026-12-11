using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// While app blocking is on, tell Windows not to start the shell features it would otherwise
/// launch at every sign-in — they are default-denied anyway, so each start was only an
/// AppLocker refusal, an alert and a "blocked" notice (lab PC .240: Widgets four times at
/// sign-in, Click to Do on Copilot+ PCs). Standard Windows policies, removed again when
/// blocking is turned off — only when they still hold our value (an IT-set value is left).
/// </summary>
internal static class ShellFeaturePolicies
{
    private static readonly (string Key, string Name, int Value)[] Policies =
    [
        // Widgets board / "news and interests" (MicrosoftWindows.Client.WebExperience).
        (@"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0),
        // Click to Do (MicrosoftWindows.Client.CoreAI\ClickToDo.exe) on Copilot+ PCs.
        (@"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableClickToDo", 1),
    ];

    public static void Apply()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var (key, name, value) in Policies)
        {
            try
            {
                using var k = Registry.LocalMachine.CreateSubKey(key, writable: true);
                if (k?.GetValue(name) is int cur && cur == value) continue;
                k?.SetValue(name, value, RegistryValueKind.DWord);
            }
            catch { /* best-effort: the block itself still stands */ }
        }
    }

    public static void Clear()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var (key, name, value) in Policies)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(key, writable: true);
                if (k?.GetValue(name) is int cur && cur == value)
                    k.DeleteValue(name, throwOnMissingValue: false);
            }
            catch { /* best-effort */ }
        }
    }
}
