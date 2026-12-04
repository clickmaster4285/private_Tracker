using System.Runtime.InteropServices;
using System.Security.Principal;

namespace AlphaAITracker.Service;

/// <summary>
/// "No restrictions for administrators" (2026-12-04). Most of Alpha's blocking is machine-wide in
/// Windows (firewall, hosts file, USB driver, device disable, AppLocker, Defender ASR) and cannot
/// target one account. So while the user signed in at the PC's screen is a Windows administrator,
/// the enforce loop treats every blocker as paused (reason <c>admin_console</c>) and the antivirus
/// guard puts Defender back to its baseline. When a standard user is at the screen again the
/// blockers come back within seconds (<see cref="AdminConsoleWatcher"/> wakes the enforce loop),
/// and the tracker's policy screen holds that user's desktop until they are verified.
///
/// Safe because the session guard keeps one tracked user at a time: when someone else becomes
/// active, the previous user's disconnected session is signed out.
/// </summary>
internal static class AdminConsole
{
    private static volatile bool _active;
    private static string _who = "";

    /// <summary>An administrator is the user at the console right now (last check).</summary>
    internal static bool Active => _active;

    internal static string Who => _who;

    /// <summary>Re-checks the console user. Returns true when the answer changed.</summary>
    internal static bool Refresh()
    {
        var (admin, who) = Check();
        var changed = admin != _active;
        _active = admin;
        _who = who;
        return changed;
    }

    private static (bool Admin, string Who) Check()
    {
        if (!OperatingSystem.IsWindows()) return (false, "");
        try
        {
            var session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF || session == 0) return (false, "");
            if (!WTSQueryUserToken(session, out var tok)) return (false, ""); // nobody signed in
            try
            {
                using var id = new WindowsIdentity(tok);
                var who = id.Name ?? "";
                // UAC-split token = an administrator (Full = 2, Limited = 3).
                if (GetTokenInformation(tok, 18 /* TokenElevationType */, out var type, 4, out _) &&
                    (type == 2 || type == 3))
                    return (true, who);
                return (new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator), who);
            }
            finally { CloseHandle(tok); }
        }
        catch
        {
            return (false, ""); // unknown → keep blocking
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returned);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>Checks the console user every 2 s; a change wakes the enforce loop at once.</summary>
public sealed class AdminConsoleWatcher : BackgroundService
{
    private readonly ILogger<AdminConsoleWatcher> _log;

    public AdminConsoleWatcher(ILogger<AdminConsoleWatcher> log) => _log = log;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (AdminConsole.Refresh())
                {
                    if (AdminConsole.Active)
                    {
                        _log.LogWarning("Administrator {Who} signed in at the screen — restrictions OFF", AdminConsole.Who);
                        // Internet first, at once: the full clear (hundreds of firewall rules) takes a
                        // while, and an administrator must never sit there without a connection.
                        var r = await Task.Run(LockdownNetworkEnforcer.EnsureOutboundAllowed, ct);
                        _log.LogWarning("Administrator sign-in: firewall outbound → {Result}", r);
                        // Browser download / upload block next, also at once: the enforce pass
                        // clears it only after the (slow) firewall + AppLocker clear, so a browser
                        // the administrator opened in the meantime started with the block on.
                        var ft = await Task.Run(FileTransferEnforcer.Clear, ct);
                        _log.LogWarning("Administrator sign-in: browser download/upload block → {Result}", ft.Detail);
                    }
                    else
                    {
                        _log.LogWarning("Standard user (or nobody) at the screen — every DLP policy forced back ON");
                    }
                    DlpSignals.RequestEnforce();
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Admin console check failed");
            }
            try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
        }
    }
}
