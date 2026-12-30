using System.Text.Json;

namespace AlphaAITracker.Service;

/// <summary>
/// "The Face Gate just recognised employee X by face" — <c>%ProgramData%\AlphaAITracker\dlp\gate_match.json</c>
/// (written by the service only; the dlp folder is read-only for users). The employee's tracker
/// reads it at sign-in: when the vision host kept the same camera running from the gate to the
/// desktop, a fresh match for the same employee replaces the second face check.
/// </summary>
internal static class GateMatch
{
    internal static string FilePath => Path.Combine(DlpDataPaths.DlpRoot, "gate_match.json");

    public static void Write(string employeeId, string windowsUser)
    {
        try
        {
            Directory.CreateDirectory(DlpDataPaths.DlpRoot);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new
            {
                employeeId,
                windowsUser,
                atUtc = DateTime.UtcNow,
            }));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch { /* the tracker then runs the normal face check */ }
    }

    public static void Clear()
    {
        try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { /* ignore */ }
    }
}
