using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AlphaAITracker.Service;

/// <summary>
/// "No restrictions for administrators" (2026-12-04): who is a local Windows administrator.
/// Used by the parts that act on ONE account (sign-out, startup apps, app kill) so they never
/// touch an administrator's session or settings — even while an employee is at the screen.
/// Answers are cached for 5 minutes.
/// </summary>
internal static class LocalAdmins
{
    private static readonly ConcurrentDictionary<string, (bool Admin, DateTime At)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The account (DOMAIN\user or user) is in the local Administrators group.</summary>
    internal static bool IsAdminUser(string domain, string user)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(user)) return false;
        var account = string.IsNullOrWhiteSpace(domain) ? user : domain + "\\" + user;
        if (Cache.TryGetValue(account, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(5))
            return c.Admin;
        var admin = Query(account) || (account != user && Query(user));
        Cache[account] = (admin, DateTime.UtcNow);
        return admin;
    }

    /// <summary>The user hive SID (S-1-5-21-…, optional "_Classes") belongs to an administrator.</summary>
    internal static bool IsAdminSid(string sid)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(sid)) return false;
        if (sid.EndsWith("_Classes", StringComparison.OrdinalIgnoreCase)) sid = sid[..^"_Classes".Length];
        try
        {
            var name = new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
            var i = name.IndexOf('\\');
            return i > 0 ? IsAdminUser(name[..i], name[(i + 1)..]) : IsAdminUser("", name);
        }
        catch
        {
            return false; // deleted account / unknown SID
        }
    }

    /// <summary>The user signed in to this Windows session is an administrator (UAC-split token
    /// or Administrators group). Session 0 / nobody → false.</summary>
    internal static bool IsAdminSession(int sessionId)
    {
        if (!OperatingSystem.IsWindows() || sessionId <= 0) return false;
        if (!WTSQueryUserToken((uint)sessionId, out var tok)) return false;
        try
        {
            if (GetTokenInformation(tok, 18 /* TokenElevationType */, out var type, 4, out _) && (type == 2 || type == 3))
                return true;
            using var id = new WindowsIdentity(tok);
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
        finally { CloseHandle(tok); }
    }

    private static bool Query(string account)
    {
        if (NetUserGetLocalGroups(null, account, 0, 1 /* LG_INCLUDE_INDIRECT */, out var buf, -1, out var read, out _) != 0)
            return false;
        try
        {
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
                .Translate(typeof(NTAccount)).Value.Split('\\').Last();
            for (var i = 0; i < read; i++)
                if (string.Equals(Marshal.PtrToStringUni(Marshal.ReadIntPtr(buf, i * IntPtr.Size)), admins,
                        StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
        finally { NetApiBufferFree(buf); }
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetLocalGroups(string? server, string user, int level, int flags,
        out IntPtr buffer, int prefMaxLen, out int entriesRead, out int totalEntries);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returned);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
