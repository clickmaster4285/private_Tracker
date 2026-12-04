using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using client.Core;

namespace client.Services;

/// <summary>
/// <c>client.exe --admin-uninstall</c> — run by the Inno uninstaller (Control Panel / Apps &amp;
/// features) before it removes anything. Asks the DLP service (pipe "AdminUninstall") to check
/// that an administrator is uninstalling and to clear every policy. Rule (2026-12-04): only a
/// Windows administrator or the web ("Remove tracker") can remove the tracker.
///
/// Exit codes: 0 = allowed (policies cleared), 3 = refused (not an administrator),
/// 4 = refused (service unreachable and this is not an administrator).
/// </summary>
public static class AdminUninstallCli
{
    /// <param name="checkOnly">Only check who is uninstalling (Inno InitializeUninstall, before
    /// "Are you sure?"); nothing is cleared. Without it: report to the web + clear every policy
    /// (Inno usUninstall, after the user confirmed).</param>
    public static async Task<int> RunAsync(bool checkOnly = false)
    {
        if (!OperatingSystem.IsWindows()) return 4;
        var r = await DlpPipeClient.SendDetailedAsync(
            new { op = checkOnly ? "AdminUninstallCheck" : "AdminUninstall" },
            connectTimeoutMs: 5_000, responseTimeoutMs: 600_000);
        // The service answered the connection but not in time: it is still clearing policies.
        // Never treat that as "service unreachable" (the uninstaller would kill it mid-way).
        if (r.Connected && r.TimedOut)
        {
            Console.Error.WriteLine("The service did not finish in time (" + r.Error + ").");
            return 5;
        }
        var connected = r.Connected;
        var body = r.Body;

        if (connected && !string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                {
                    Console.WriteLine(checkOnly ? "Uninstall allowed (administrator)." : "Uninstall authorized — policies cleared.");
                    return 0;
                }
                var error = root.TryGetProperty("error", out var e) ? e.GetString() : "";
                // An older service (no AdminUninstall op) → fall through to the local check.
                if (error != "unknown_op")
                {
                    Console.Error.WriteLine(root.TryGetProperty("message", out var m) ? m.GetString() : "Uninstall refused: " + error);
                    return 3;
                }
            }
            catch (JsonException) { /* fall through */ }
        }

        // Service not running (stopped by the web uninstall helper, or broken): the uninstaller
        // runs elevated already; still require that the person signed in is an administrator.
        if (IsElevatedAdmin() && SessionUserIsAdmin())
        {
            Console.WriteLine("Service not reachable — administrator uninstall allowed.");
            return 0;
        }
        Console.Error.WriteLine("Only a Windows administrator can uninstall Alpha AI Tracker, or remove it from the web.");
        return 4;
    }

    private static bool IsElevatedAdmin()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var id = WindowsIdentity.GetCurrent();
        return id.IsSystem || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>The Windows user signed in to this session is in the local Administrators group.</summary>
    private static bool SessionUserIsAdmin()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        if (session == 0) return true; // SYSTEM helper of the web uninstall
        var user = Query(session, 5 /* WTSUserName */);
        if (user.Length == 0) return false;
        var domain = Query(session, 7 /* WTSDomainName */);
        var account = domain.Length > 0 ? domain + "\\" + user : user;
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

    private static string Query(int session, int infoClass)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, session, infoClass, out var buf, out _)) return "";
        try { return Marshal.PtrToStringUni(buf) ?? ""; }
        finally { WTSFreeMemory(buf); }
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass,
        out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetLocalGroups(string? server, string user, int level, int flags,
        out IntPtr buffer, int prefMaxLen, out int entriesRead, out int totalEntries);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}
