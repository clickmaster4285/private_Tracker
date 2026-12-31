using System.Diagnostics;
using System.Text.Json;
using client.Core;

namespace client.Services.ScreenGuard;

/// <summary>The PC's current capture lock (LocalAppData screenguard\lock.json).</summary>
public sealed class ScreenGuardLockState
{
    /// <summary>Id of the CAPTURE_ALERT event that locked the PC (the server's lock key).</summary>
    public string EventId { get; set; } = "";
    public string EmployeeId { get; set; } = "";
    public DateTimeOffset LockedAt { get; set; }
    public double? CaptureProb { get; set; }
    /// <summary>capture | multiple_persons | unknown_person | camera_blocked | wristwatch | earbuds | usb - picks the lock screen's wording.</summary>
    public string Reason { get; set; } = "capture";
}

/// <summary>Admin's unlock message shown to the employee when the lock screen goes away.</summary>
public sealed class ScreenGuardUnlockMessage
{
    public string UnlockedBy { get; set; } = "";
    public string Note { get; set; } = "";
    public DateTimeOffset UnlockedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Lock-on-capture: when ScreenGuard raises a capture alert the PC's screen is covered by a
/// topmost warning (<c>client.exe --screenguard-lock</c>) until an administrator unlocks it from the
/// web. The state file survives restarts, the tracker relaunches the window while it exists, and the
/// window closes itself only when the tracker deletes the file after the server reports "unlocked".
/// </summary>
public static class ScreenGuardLock
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly object Gate = new();

    public static string StatePath => Path.Combine(ScreenGuardPaths.Root, "lock.json");

    /// <summary>One lock window per Windows sign-in.</summary>
    public static string MutexName => SingleInstanceService.PerSessionName("-screenguard-lock");

    public static ScreenGuardLockState? Read()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(StatePath)) return null;
                return JsonSerializer.Deserialize<ScreenGuardLockState>(File.ReadAllText(StatePath), Json);
            }
            catch
            {
                // Unreadable file: stay locked (fail closed) with an unknown id.
                return File.Exists(StatePath) ? new ScreenGuardLockState { EventId = "", LockedAt = DateTimeOffset.UtcNow } : null;
            }
        }
    }

    // Not while the restrictions are removed on the web for this Windows account (TrackingStop): the
    // window closes itself and stays away; lock.json is kept, so the lock is back once they are re-added
    // (unless an administrator unlocks it first).
    public static bool IsLocked => File.Exists(StatePath) && !client.Core.TrackingStop.Stopped;

    public static void Write(ScreenGuardLockState state)
    {
        lock (Gate)
        {
            ScreenGuardPaths.EnsureDirs();
            var tmp = StatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json));
            File.Move(tmp, StatePath, overwrite: true);
        }
    }

    /// <summary>Only after the server reports the admin unlock.</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            try { if (File.Exists(StatePath)) File.Delete(StatePath); } catch { /* retried next tick */ }
        }
    }

    public static string MessagePath => Path.Combine(ScreenGuardPaths.Root, "unlock_message.json");

    public static void WriteUnlockMessage(ScreenGuardUnlockMessage msg)
    {
        lock (Gate)
        {
            try
            {
                ScreenGuardPaths.EnsureDirs();
                var tmp = MessagePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(msg, Json));
                File.Move(tmp, MessagePath, overwrite: true);
            }
            catch { /* the unlock itself must not fail */ }
        }
    }

    public static ScreenGuardUnlockMessage? ReadUnlockMessage()
    {
        lock (Gate)
        {
            try
            {
                return File.Exists(MessagePath)
                    ? JsonSerializer.Deserialize<ScreenGuardUnlockMessage>(File.ReadAllText(MessagePath), Json)
                    : null;
            }
            catch { return null; }
        }
    }

    public static bool HasUnlockMessage => File.Exists(MessagePath);

    public static void ClearUnlockMessage()
    {
        lock (Gate)
        {
            try { if (File.Exists(MessagePath)) File.Delete(MessagePath); } catch { /* ignore */ }
        }
    }

    public static bool IsWindowRunning()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            if (Mutex.TryOpenExisting(MutexName, out var m))
            {
                m.Dispose();
                return true;
            }
        }
        catch (UnauthorizedAccessException)
        {
            return true; // exists, owned by the window process
        }
        catch { /* not running */ }
        return false;
    }

    /// <summary>
    /// Keep the lock window pre-loaded and hidden ("standby"): a fresh client.exe takes seconds to
    /// start, so the warning used to appear long after the phone was seen. The standby process holds
    /// the lock mutex, waits for lock.json and shows the warning at once. It exits with the tracker.
    /// Cheap to call often (mutex check only).
    /// </summary>
    public static void EnsureStandby()
    {
        if (!OperatingSystem.IsWindows() || IsWindowRunning()) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"--screenguard-lock --standby --standby-parent={Environment.ProcessId}",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[client] Failed to start the standby lock window: {ex.Message}");
        }
    }

    public static void LaunchWindow()
    {
        if (!OperatingSystem.IsWindows() || IsWindowRunning()) return;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--screenguard-lock",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[client] Failed to launch --screenguard-lock: {ex.Message}");
        }
    }
}
