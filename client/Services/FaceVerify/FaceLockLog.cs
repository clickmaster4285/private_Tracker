namespace client.Services.FaceVerify;

/// <summary>
/// Timestamped steps of the face lock (%LocalAppData%\AlphaAITracker\face-lock.log of the signed-in
/// user), like the gate's gate.log: shows where the time goes between "lock opened" and "face check
/// started". Kept under 1 MB (the old half is dropped). Never throws.
/// </summary>
internal static class FaceLockLog
{
    private static readonly object Gate = new();
    private const long MaxBytes = 1_000_000;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlphaAITracker", "face-lock.log");

    public static void Write(string step)
    {
        try
        {
            lock (Gate)
            {
                var path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                {
                    var keep = File.ReadAllLines(path);
                    File.WriteAllLines(path, keep.Skip(keep.Length / 2));
                }
                File.AppendAllText(path,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [pid {Environment.ProcessId}] {step}{Environment.NewLine}");
            }
        }
        catch { /* logging must never break the lock */ }
    }
}
