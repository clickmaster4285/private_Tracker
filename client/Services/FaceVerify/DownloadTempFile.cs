namespace client.Services.FaceVerify;

/// <summary>
/// Model / image downloads into LocalAppData can run in two processes at once (the tracker's
/// warm-up and the face lock both fetch det_10g.onnx at sign-in). A shared "file.tmp" made the
/// second one fail with "being used by another process" and the face lock stopped on
/// "Download failed". Each download now writes its own temp file, and if the other process has
/// already put the finished file in place, that copy is used.
/// </summary>
internal static class DownloadTempFile
{
    /// <summary>A temp path unique to this process and call, next to the destination.</summary>
    public static string For(string destPath) =>
        $"{destPath}.{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}.tmp";

    /// <summary>
    /// Moves the finished temp file into place. When the destination is held open by another
    /// process (it finished the same download first and is using it), keep that copy.
    /// </summary>
    public static void Commit(string tmp, string destPath)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmp, destPath, overwrite: true);
                return;
            }
            catch (IOException) when (File.Exists(destPath) && new FileInfo(destPath).Length > 0)
            {
                if (attempt >= 4) return; // the other process's finished copy stays in place
                Thread.Sleep(250);
            }
            catch (UnauthorizedAccessException) when (File.Exists(destPath) && new FileInfo(destPath).Length > 0)
            {
                return;
            }
        }
    }

    /// <summary>Best-effort removal of this call's temp file.</summary>
    public static void Cleanup(string tmp)
    {
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
    }
}
