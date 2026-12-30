using System.Text.Json;
using client.Core;

namespace client.Services.FaceVerify;

/// <summary>
/// Sign-in without a second face check (vision host PCs). The Face Gate recognised the employee by
/// face and the service wrote <c>%ProgramData%\AlphaAITracker\dlp\gate_match.json</c> (read-only for
/// users). When ALL of these hold, the sign-in face lock is not needed and the desktop opens at once:
/// <list type="bullet">
/// <item>the match is for this employee AND this Windows account, and at most 2 minutes old;</item>
/// <item>the vision host is live (the same camera kept running from the gate to the desktop, and
/// phone / person detection is already analysing);</item>
/// <item>this match was not used before (each gate match opens one sign-in only).</item>
/// </list>
/// Anything else → the normal face lock, exactly as before.
/// </summary>
internal static class GateHandoff
{
    internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

    private static string MatchPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppInfo.DataFolderName, "dlp", "gate_match.json");
    private static string UsedPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlphaAITracker", "face", "gate_match_used");

    public static bool TryConsume(string employeeId, string windowsUser, bool visionHostLive, DateTime nowUtc)
    {
        if (!visionHostLive || string.IsNullOrWhiteSpace(employeeId)) return false;
        try
        {
            if (!File.Exists(MatchPath)) return false;
            var (emp, user, at) = Parse(File.ReadAllText(MatchPath));
            if (!Matches(emp, user, at, employeeId, windowsUser, nowUtc)) return false;
            var stamp = at.ToString("O");
            if (File.Exists(UsedPath) && File.ReadAllText(UsedPath).Trim() == stamp) return false; // used once already
            Directory.CreateDirectory(Path.GetDirectoryName(UsedPath)!);
            File.WriteAllText(UsedPath, stamp);
            return true;
        }
        catch { return false; }
    }

    internal static bool Matches(string matchEmp, string matchUser, DateTime matchAtUtc,
        string employeeId, string windowsUser, DateTime nowUtc)
    {
        if (!string.Equals(matchEmp, employeeId, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(matchUser, windowsUser, StringComparison.OrdinalIgnoreCase)) return false;
        var age = nowUtc - matchAtUtc;
        return age >= TimeSpan.FromSeconds(-30) && age <= MaxAge; // small clock slack only
    }

    internal static (string EmployeeId, string WindowsUser, DateTime AtUtc) Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var at = r.TryGetProperty("atUtc", out var a) && a.TryGetDateTime(out var d) ? d.ToUniversalTime() : DateTime.MinValue;
        return (S("employeeId"), S("windowsUser"), at);
    }
}
