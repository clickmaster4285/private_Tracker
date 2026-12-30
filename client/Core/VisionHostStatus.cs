using System.Text.Json;

namespace client.Core;

/// <summary>
/// The vision host's status file (<c>%ProgramData%\AlphaAITracker\dlp\vision_host.json</c>, every 5 s).
/// "Starting" = the host process runs but has not got the camera yet: the Face Gate and the tracker
/// then wait a few seconds for its picture instead of taking the camera themselves (whoever opens the
/// camera first keeps it, and the host must be the one).
/// </summary>
public static class VisionHostStatus
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppInfo.DataFolderName, "dlp", "vision_host.json");

    /// <summary>Host alive (status fresh) and still trying to open the camera.</summary>
    public static bool Starting()
    {
        try
        {
            if (!File.Exists(FilePath)) return false;
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(FilePath) > TimeSpan.FromSeconds(15)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            var state = doc.RootElement.TryGetProperty("State", out var s) ? s.GetString() : null;
            return state is "starting" or "no_camera" or "running";
        }
        catch { return false; }
    }

    /// <summary>Wait up to <paramref name="timeoutMs"/> for the host's picture while it is starting.</summary>
    public static bool WaitForPicture(int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            if (WebcamSharedMemoryReader.IsVisionHostActive()) return true;
            if (!Starting()) return false;
            Thread.Sleep(250);
        }
        return WebcamSharedMemoryReader.IsVisionHostActive();
    }
}
