using System.Text.Json;

namespace AlphaAITracker.Service;

/// <summary>
/// USB storage plugged in while USB is blocked → an event file for the tracker of the employee at the
/// screen (same folder and shape as the vision host's ScreenGuard events: SYSTEM writes, users only
/// read). The tracker takes the desktop screenshot and opens the administrator-unlock lock screen.
/// </summary>
internal static class UsbLockEvent
{
    /// <summary>True when an event was written (an employee, not an administrator, is at the screen).</summary>
    internal static bool Write(string id, string device, string details, ILogger log)
    {
        if (!OperatingSystem.IsWindows() || ConsolePause.Active) return false;
        try
        {
            var session = MachineInventory.ActiveConsoleSessionId();
            if (session <= 0 || LocalAdmins.IsAdminSession(session)) return false;
            var user = MachineInventory.SessionUserName(session);
            if (user.Length == 0 || FaceGate.IsGate(user)) return false;
            var employeeId = FaceGate.EmployeeForUser(user);
            if (string.IsNullOrEmpty(employeeId)) return false;

            VisionHostWorker.EnsureVisionDir();
            var dir = Directory.CreateDirectory(Path.Combine(VisionHostWorker.VisionDir, "events")).FullName;
            var now = DateTimeOffset.UtcNow;
            var basePath = Path.Combine(dir, $"{now.UtcTicks:D19}_{id}");
            File.WriteAllText(basePath + ".tmp", ToJson(id, employeeId, device, details, now));
            File.Move(basePath + ".tmp", basePath + ".usb.json", overwrite: true);
            foreach (var f in Directory.EnumerateFiles(dir, "*.usb.json"))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromMinutes(30)) File.Delete(f);
            return true;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "USB lock event could not be written");
            return false;
        }
    }

    internal static string ToJson(string id, string employeeId, string device, string details, DateTimeOffset at) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["sessionId"] = SessionId,
            ["event"] = "USB_ALERT",
            ["timestamp"] = at.ToString("O"),
            ["personId"] = "",
            ["employeeId"] = employeeId,
            ["payload"] = new Dictionary<string, object?> { ["reason"] = "usb", ["device"] = device, ["details"] = details },
        });

    private static readonly string SessionId = Guid.NewGuid().ToString();
}
