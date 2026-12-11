using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using client.Core;
using client.Core.Abstractions;
using client.Core.Models;

namespace client.Platform.Windows;

public class ProcessCollector : IActivityCollector
{
    private readonly string _machineId;

    public ProcessCollector(string machineId)
    {
        _machineId = machineId;
    }

    public async Task<IReadOnlyList<ActivityLog>> CollectAsync(CancellationToken ct)
    {
        var logs = new List<ActivityLog>();
        var now = DateTime.UtcNow;
        var foregroundPid = GetForegroundProcessId();
        var currentUser = Environment.UserName;

        // Enumerate ALL visible top-level windows → PID → title mapping
        // This fixes the file manager issue: every process with a visible window
        // gets its title captured, not just the foreground one.
        var knownTitles = EnumerateAllWindowTitles();

        var processes = Process.GetProcesses();
        var procTree = ParentProcessResolver.BuildProcessTree();

        // CPU measurement: single 100ms gap instead of per-process sleep
        var cpuBefore = SnapshotCpuTimes(processes);
        await Task.Delay(100, ct);
        // Refresh process list in case some exited
        processes = Process.GetProcesses();
        var cpuAfter = SnapshotCpuTimes(processes);

        foreach (var proc in processes)
        {
            if (ct.IsCancellationRequested) break;
            if (!ProcessFilter.IsUserProcess(proc)) continue;

            try
            {
                var name = proc.ProcessName;
                var pid = proc.Id;
                var isForeground = pid == foregroundPid;

                long mem = 0;
                try { mem = proc.WorkingSet64; } catch { }

                double cpu = 0;
                if (cpuBefore.TryGetValue(pid, out var prev) &&
                    cpuAfter.TryGetValue(pid, out var curr))
                {
                    cpu = (curr - prev).TotalSeconds / (Environment.ProcessorCount * 0.1) * 100;
                }

                // Filter out headless Chromium/Electron subprocesses (renderer, GPU, utility,
                // zygote, etc.) by querying the full command line via WMI.
                // ProcessName returns just "chrome" without args on Windows, so we must
                // query Win32_Process.CommandLine to detect --type= flags.
                var cmdline = GetProcessCommandLine(pid);
                if (AppProcessClassifier.IsHeadlessSubprocess(cmdline))
                    continue;

                var resolvedTitle = ParentProcessResolver.ResolveWindowTitle(
                    pid, name, procTree, knownTitles, foregroundPid);

                var profile = ParentProcessResolver.GetBrowserProfile(name, pid);

                var title = profile != null && resolvedTitle != null
                    ? $"{resolvedTitle} [{profile}]"
                    : resolvedTitle ?? profile;

                logs.Add(new ActivityLog
                {
                    MachineId = _machineId,
                    Timestamp = now,
                    ProcessName = name,
                    WindowTitle = title,
                    ProcessId = pid,
                    CpuPercent = Math.Round(cpu, 1),
                    MemoryBytes = mem,
                    IsForeground = isForeground,
                    UserName = currentUser,
                    Platform = "Windows",
                    SessionId = SessionInfo.SessionId
                });
            }
            catch
            {
                // process may have exited — skip
            }
        }

        return logs;
    }

    private static Dictionary<int, TimeSpan> SnapshotCpuTimes(Process[] processes)
    {
        var snap = new Dictionary<int, TimeSpan>();
        foreach (var proc in processes)
        {
            try { snap[proc.Id] = proc.TotalProcessorTime; } catch { }
        }
        return snap;
    }

    internal static Dictionary<int, string?> EnumerateAllWindowTitles()
    {
        var map = new Dictionary<int, string?>();
        var seenPids = new HashSet<int>();

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;

            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid <= 0 || !seenPids.Add(pid)) return true;

            var sb = new StringBuilder(256);
            GetWindowTextW(hWnd, sb, sb.Capacity);
            var title = sb.ToString();
            map[pid] = string.IsNullOrWhiteSpace(title) ? null : title;
            return true;
        }, IntPtr.Zero);

        return map;
    }

    public static IReadOnlyDictionary<string, bool> GetPermissionStatus()
    {
        var status = new Dictionary<string, bool>();
        try
        {
            var hWnd = GetForegroundWindow();
            status["user32_getforegroundwindow"] = hWnd != IntPtr.Zero;
            if (hWnd != IntPtr.Zero)
            {
                GetWindowThreadProcessId(hWnd, out _);
                status["user32_getwindowthreadprocessid"] = true;
            }
            status["user32_enumwindows"] = true;
        }
        catch
        {
            status["user32"] = false;
        }
        return status;
    }

    private static int GetForegroundProcessId()
    {
        try
        {
            var hWnd = GetForegroundWindow();
            if (hWnd == IntPtr.Zero) return -1;
            GetWindowThreadProcessId(hWnd, out var pid);
            return pid;
        }
        catch
        {
            return -1;
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    /// <summary>
    /// Full command line of a process, read in-process with NtQueryInformationProcess
    /// (ProcessCommandLineInformation, Windows 8.1+). Returns null if the process has exited
    /// or cannot be opened. Used to detect --type= flags in Chromium/Electron subprocesses.
    /// No PowerShell: under app lockdown powershell.exe is SYSTEM-only, so the old probe was
    /// refused (an AppLocker block event) for every process it looked at.
    /// </summary>
    private static string? GetProcessCommandLine(int pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero)
            return null;
        try
        {
            var size = 4096;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    var status = NtQueryInformationProcess(h, ProcessCommandLineInformation, buf, size, out var needed);
                    if (status == STATUS_INFO_LENGTH_MISMATCH || status == STATUS_BUFFER_TOO_SMALL)
                    {
                        size = Math.Max(needed, size * 2);
                        if (size > 1 << 20) return null;
                        continue;
                    }
                    if (status != 0)
                        return null;
                    // UNICODE_STRING { ushort Length; ushort MaximumLength; IntPtr Buffer; }
                    var len = (ushort)Marshal.ReadInt16(buf);
                    var ptr = Marshal.ReadIntPtr(buf, IntPtr.Size);
                    if (len == 0 || ptr == IntPtr.Zero)
                        return null;
                    var text = Marshal.PtrToStringUni(ptr, len / 2);
                    return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int ProcessCommandLineInformation = 60;
    private const int STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);
    private const int STATUS_BUFFER_TOO_SMALL = unchecked((int)0xC0000023);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr info, int length, out int returnLength);
}
