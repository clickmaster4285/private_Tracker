using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AlphaAITracker.Service;

/// <summary>
/// Who may remove the tracker from the PC itself (2026-12-04 rule): only a Windows administrator.
/// The two ways to uninstall are the web ("Remove tracker" on /device-specs/pcs) and an
/// administrator account (Control Panel / Apps &amp; features). A standard (local) account can
/// never uninstall — not with a removal code and not by typing an admin password into a UAC
/// prompt from its own session.
///
/// The caller is identified from its own process token (cannot be faked over the pipe):
///   1. the calling process runs elevated as an administrator (the Inno uninstaller always
///      does), or as SYSTEM (deployment tools);
///   2. AND the Windows user signed in to the caller's session is an administrator, so a
///      standard user who knows an admin password still cannot remove it from their session.
/// </summary>
internal static class AdminUninstall
{
    internal static (bool Ok, string Reason) CheckCaller(NamedPipeServerStream pipe)
    {
        if (!OperatingSystem.IsWindows()) return (false, "windows_only");
        try
        {
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid))
                return (false, "caller_unknown");

            int session;
            using (var p = System.Diagnostics.Process.GetProcessById((int)pid)) session = p.SessionId;

            var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return (false, "caller_unknown");
            try
            {
                if (!OpenProcessToken(hProc, TOKEN_QUERY, out var hTok)) return (false, "caller_unknown");
                try
                {
                    using var id = new WindowsIdentity(hTok);
                    if (id.IsSystem) return (true, "system");
                    if (!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
                        return (false, "not_administrator");
                }
                finally { CloseHandle(hTok); }
            }
            finally { CloseHandle(hProc); }

            // The person at that session must be an administrator too.
            if (session <= 0) return (true, "service_session");
            return SessionUserIsAdmin(session)
                ? (true, "administrator")
                : (false, "standard_user_session");
        }
        catch (Exception ex)
        {
            return (false, "check_failed: " + ex.Message);
        }
    }

    /// <summary>
    /// The signed-in user of a session is a local administrator: their logon token is either
    /// UAC-split (limited / full = admin) or, without UAC, carries the Administrators group.
    /// </summary>
    private static bool SessionUserIsAdmin(int session)
    {
        if (!WTSQueryUserToken((uint)session, out var tok)) return false;
        try
        {
            if (GetTokenInformation(tok, 18 /* TokenElevationType */, out var type, 4, out _) &&
                (type == 2 /* Full */ || type == 3 /* Limited = admin behind UAC */))
                return true;
            using var id = new WindowsIdentity(tok);
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        finally { CloseHandle(tok); }
    }

    internal static string Explain(string reason) => reason switch
    {
        "not_administrator" => "Only a Windows administrator can uninstall Alpha AI Tracker on this PC (run the uninstaller as administrator), or remove it from the web: Device Specs → PCs → Remove tracker.",
        "standard_user_session" => "Alpha AI Tracker can only be uninstalled from an administrator's Windows account, or from the web: Device Specs → PCs → Remove tracker. A standard account cannot remove it.",
        _ => "The uninstall could not be authorized (" + reason + "). Use an administrator account, or remove the tracker from the web: Device Specs → PCs → Remove tracker.",
    };

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    // IsInRole duplicates the (primary) token internally — TOKEN_QUERY alone gives
    // "Access is denied". TOKEN_DUPLICATE (0x0002) is required.
    private const uint TOKEN_QUERY = 0x0008 | 0x0002;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returned);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
