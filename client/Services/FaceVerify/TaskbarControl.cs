using System.Diagnostics;
using System.Runtime.InteropServices;

namespace client.Services.FaceVerify;

/// <summary>
/// Hides / shows the Windows taskbar (main + secondary monitors) while a lock screen is up.
///
/// Several locks can be up at once in separate processes (face lock, ScreenGuard warning, the policy
/// screen in the tracker), so every process that hides the taskbar leaves its own marker file
/// <c>taskbar_hidden.&lt;pid&gt;</c> (pid + process start time). The taskbar comes back only when
/// the LAST live holder lets go; <see cref="RestoreIfOrphaned"/> (tracker start, lock supervisors,
/// away-lock watcher) brings it back when a holder died without restoring it.
/// </summary>
public static class TaskbarControl
{
    private const int SwHide = 0;
    private const int SwShow = 5;
    private const string MarkerName = "taskbar_hidden";

    private static readonly object Gate = new();
    /// <summary>Who hides the taskbar in THIS process (one lock guard each; null owner = legacy caller).</summary>
    private static readonly HashSet<object> Holders = new();
    private static readonly object DefaultOwner = new();

    private static string MarkerDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlphaAITracker");

    private static string OwnMarkerPath => Path.Combine(MarkerDirectory, MarkerFileName(Environment.ProcessId));

    /// <summary>Hide the taskbar and keep it hidden until <paramref name="owner"/> calls <see cref="Show"/>.</summary>
    public static void Hide(object? owner = null)
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (Gate)
        {
            if (Holders.Add(owner ?? DefaultOwner) && Holders.Count == 1) WriteOwnMarker();
        }
        HideNow();
    }

    /// <summary>
    /// Hide it again when Explorer showed it (Explorer restart, new monitor). No file access and
    /// never blocks (asynchronous show request): safe to call several times a second.
    /// </summary>
    public static void HideNow()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            foreach (var h in TaskbarWindows())
                if (IsWindowVisible(h)) ShowWindowAsync(h, SwHide);
        }
        catch { /* next call */ }
    }

    /// <summary>
    /// <paramref name="owner"/> no longer needs the taskbar hidden. It comes back only when no other
    /// lock — in this process or another one — still holds it.
    /// </summary>
    public static void Show(object? owner = null)
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (Gate)
        {
            Holders.Remove(owner ?? DefaultOwner);
            if (Holders.Count > 0) return;
            TryDelete(OwnMarkerPath);
        }
        try
        {
            if (ScanMarkers().AnyLive) return; // another lock process still covers the PC
        }
        catch { /* unreadable: show it — a visible taskbar is the safe side */ }
        ShowNow();
    }

    /// <summary>
    /// A lock hid the taskbar and is gone (crash / killed) → show it again. Markers of locks that
    /// are still running are left alone, so this is safe to call at any time.
    /// </summary>
    public static void RestoreIfOrphaned()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var scan = ScanMarkers();
            if (scan.AnyStale && !scan.AnyLive) ShowNow();
        }
        catch { /* ignore */ }
    }

    // ── markers ─────────────────────────────────────────────────────────────

    internal static string MarkerFileName(int pid) => MarkerName + "." + pid;

    /// <summary>
    /// <c>taskbar_hidden.&lt;pid&gt;</c> → pid. The marker of older builds (<c>taskbar_hidden</c>,
    /// no owner) parses as pid 0, which is never alive.
    /// </summary>
    internal static bool TryParseHolderPid(string fileName, out int pid)
    {
        pid = 0;
        if (string.Equals(fileName, MarkerName, StringComparison.OrdinalIgnoreCase)) return true;
        if (!fileName.StartsWith(MarkerName + ".", StringComparison.OrdinalIgnoreCase)) return false;
        return int.TryParse(fileName.AsSpan(MarkerName.Length + 1), System.Globalization.NumberStyles.None,
                   System.Globalization.CultureInfo.InvariantCulture, out pid)
               && pid > 0;
    }

    /// <summary>
    /// The holder process is still the one that wrote the marker: it runs and started at the
    /// recorded time (a reused pid of another process does not count).
    /// </summary>
    /// <param name="recordedStartTicks">UTC start ticks written in the marker (0 = not recorded).</param>
    /// <param name="actualStartTicks">UTC start ticks of the running process with that pid (null = not running / not ours).</param>
    internal static bool IsHolderAlive(int pid, long recordedStartTicks, long? actualStartTicks)
    {
        if (pid <= 0 || actualStartTicks is not { } actual) return false;
        return recordedStartTicks == 0 || Math.Abs(actual - recordedStartTicks) <= TimeSpan.TicksPerSecond;
    }

    private static void WriteOwnMarker()
    {
        try
        {
            Directory.CreateDirectory(MarkerDirectory);
            var start = StartTicks(Environment.ProcessId) ?? 0;
            File.WriteAllText(OwnMarkerPath, $"{Environment.ProcessId}|{start}|{DateTimeOffset.UtcNow:o}");
        }
        catch { /* best effort: without a marker only the crash restore is lost */ }
    }

    private readonly record struct MarkerScan(bool AnyLive, bool AnyStale);

    /// <summary>Checks every marker; deletes the stale ones.</summary>
    private static MarkerScan ScanMarkers()
    {
        var dir = MarkerDirectory;
        if (!Directory.Exists(dir)) return default;
        bool live = false, stale = false;
        foreach (var path in Directory.EnumerateFiles(dir, MarkerName + "*"))
        {
            if (!TryParseHolderPid(Path.GetFileName(path), out var pid)) continue;
            if (pid > 0 && IsHolderAlive(pid, RecordedStartTicks(path), StartTicks(pid)))
            {
                live = true;
                continue;
            }
            stale = true;
            TryDelete(path);
        }
        return new MarkerScan(live, stale);
    }

    private static long RecordedStartTicks(string path)
    {
        try
        {
            var parts = File.ReadAllText(path).Split('|');
            return parts.Length > 1 && long.TryParse(parts[1], out var t) ? t : 0;
        }
        catch { return 0; }
    }

    private static long? StartTicks(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return null;
            return p.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            return null; // not running, or not a process of this user (so not one of our locks)
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }

    // ── taskbar windows ─────────────────────────────────────────────────────

    private static void ShowNow()
    {
        try
        {
            foreach (var h in TaskbarWindows()) ShowWindowAsync(h, SwShow);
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
    private static extern bool IsWindowVisible(IntPtr hWnd);

    /// <summary>Posts the request to Explorer: never waits for a busy / hung Explorer.</summary>
    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
}
