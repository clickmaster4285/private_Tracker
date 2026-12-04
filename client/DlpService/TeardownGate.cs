namespace AlphaAITracker.Service;

/// <summary>
/// Flag file the Windows uninstaller checks. Written after a removal code is
/// verified so Inno Setup InitializeUninstall can allow ARP uninstall.
/// </summary>
internal static class TeardownGate
{
    public const string FileName = "teardown.ok";

    public static string PathIn(string dataDir) =>
        System.IO.Path.Combine(dataDir, FileName);

    public static void MarkAuthorized(string dataDir, string purpose)
    {
        Directory.CreateDirectory(dataDir);
        var path = PathIn(dataDir);
        // Re-create (not overwrite): an overwritten file keeps its old owner, and a file a user
        // planted must not become "trusted" (IsTrusted checks the owner).
        try { File.Delete(path); } catch { /* not there */ }
        File.WriteAllText(path,
            $"authorizedAt={DateTime.UtcNow:o}\npurpose={purpose}\n");
    }

    /// <summary>
    /// teardown.ok exists AND was written by SYSTEM or an elevated administrator (file owner
    /// SYSTEM / BUILTIN\Administrators). Standard users can create files in the dlp folder, so
    /// a file they planted must never pause or tear down anything.
    /// </summary>
    public static bool IsTrusted(string dataDir)
    {
        var path = PathIn(dataDir);
        if (!File.Exists(path)) return false;
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            var owner = new FileInfo(path).GetAccessControl()
                .GetOwner(typeof(System.Security.Principal.SecurityIdentifier))?.Value;
            return owner is "S-1-5-18" or "S-1-5-32-544";
        }
        catch
        {
            return false;
        }
    }

    public static void Clear(string dataDir)
    {
        try
        {
            var path = PathIn(dataDir);
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* best-effort */ }
    }
}
