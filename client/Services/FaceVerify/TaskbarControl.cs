using System.Runtime.InteropServices;

namespace client.Services.FaceVerify;

/// <summary>
/// Hides / shows the Windows taskbar (main + secondary monitors) while a lock screen is up.
/// A marker file remembers "we hid it", so the tracker can bring it back if a lock window
/// ever dies without restoring it.
/// </summary>
public static class TaskbarControl
{
    private const int SwHide = 0;
    private const int SwShow = 5;

    private static string MarkerPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlphaAITracker", "taskbar_hidden");

    public static void Hide()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
            File.WriteAllText(MarkerPath, DateTimeOffset.UtcNow.ToString("o"));
        }
        catch { /* best effort */ }
        foreach (var h in TaskbarWindows()) ShowWindow(h, SwHide);
    }

    public static void Show()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var h in TaskbarWindows()) ShowWindow(h, SwShow);
        try { if (File.Exists(MarkerPath)) File.Delete(MarkerPath); } catch { /* ignore */ }
    }

    /// <summary>A lock hid the taskbar and is gone (crash / killed) → show it again.</summary>
    public static void RestoreIfOrphaned()
    {
        try
        {
            if (File.Exists(MarkerPath)) Show();
        }
        catch { /* ignore */ }
    }

    private static List<IntPtr> TaskbarWindows()
    {
        var list = new List<IntPtr>();
        try
        {
            var main = FindWindow("Shell_TrayWnd", null);
            if (main != IntPtr.Zero) list.Add(main);
            var h = IntPtr.Zero;
            while ((h = FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
                list.Add(h);
        }
        catch { /* ignore */ }
        return list;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
