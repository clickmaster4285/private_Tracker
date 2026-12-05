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
    /// <summary>The user signed in at the console (PC\user + SID; empty = nobody / unknown).</summary>
    internal sealed record ConsoleIdentity(string Who, string Sid);

    private static volatile bool _active;
    private static volatile ConsoleIdentity _console = new("", "");

    /// <summary>An administrator is the user at the console right now (last check).</summary>
    internal static bool Active => _active;

    internal static string Who => _console.Who;

    /// <summary>The console user of the last check (also used by <see cref="TrackingStop.Refresh"/>).</summary>
    internal static ConsoleIdentity Console => _console;

    /// <summary>Re-checks the console user. Returns true when the answer changed.</summary>
    internal static bool Refresh()
    {
        var (admin, who, sid) = Check();
        var changed = admin != _active;
        _active = admin;
        _console = new ConsoleIdentity(who, sid);
        return changed;
    }

    private static (bool Admin, string Who, string Sid) Check()
    {
        if (!OperatingSystem.IsWindows()) return (false, "", "");
        try
        {
            var session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF || session == 0) return (false, "", "");
            if (!WTSQueryUserToken(session, out var tok)) return (false, "", ""); // nobody signed in
            try
            {
                using var id = new WindowsIdentity(tok);
                var who = id.Name ?? "";
                var sid = id.User?.Value ?? "";
                // UAC-split token = an administrator (Full = 2, Limited = 3).
                if (GetTokenInformation(tok, 18 /* TokenElevationType */, out var type, 4, out _) &&
                    (type == 2 || type == 3))
                    return (true, who, sid);
                return (new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator), who, sid);
            }
            finally { CloseHandle(tok); }
        }
        catch
        {
            return (false, "", ""); // unknown → keep blocking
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

/// <summary>
/// Checks the console user every 2 s (and at once when the web changed the "Remove restrictions" list);
/// a change of the pause reason (<see cref="ConsolePause"/>: administrator / restrictions removed for the
/// employee at the screen / none) wakes the enforce loop at once. Keeps its own last reason, so a
/// Refresh() by another worker can never swallow a change.
/// </summary>
public sealed class AdminConsoleWatcher : BackgroundService
{
    private readonly ILogger<AdminConsoleWatcher> _log;
    private string? _lastReason;
    private string? _lastInForce;

    public AdminConsoleWatcher(ILogger<AdminConsoleWatcher> log) => _log = log;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                AdminConsole.Refresh();
                TrackingStop.Refresh();

                // Removals in force changed (new list from the web, or a timed removal ended — also
                // offline): that account's sign-in hours follow at once.
                var inForce = string.Join(",", TrackingStop.InForceEmployeeIds(TrackingStop.Accounts, DateTimeOffset.UtcNow));
                if (inForce != _lastInForce)
                {
                    if (_lastInForce != null)
                        _log.LogWarning("Restrictions removed (web) now in force for: {List}", inForce.Length == 0 ? "nobody" : inForce);
                    _lastInForce = inForce;
                    DlpSignals.RequestLogonHours();
                }

                var reason = ConsolePause.Reason;
                if (reason != _lastReason)
                {
                    if (reason != null)
                    {
                        _log.LogWarning("{Reason}: {Who} at the screen — restrictions OFF", reason, ConsolePause.Who);
                        // Internet first, at once: the full clear (hundreds of firewall rules) takes a
                        // while, and nobody without restrictions must sit there without a connection.
                        var r = await Task.Run(LockdownNetworkEnforcer.EnsureOutboundAllowed, ct);
                        _log.LogWarning("{Reason}: firewall outbound → {Result}", reason, r);
                        // Browser download / upload block next, also at once: the enforce pass
                        // clears it only after the (slow) firewall + AppLocker clear, so a browser
                        // opened in the meantime started with the block on.
                        var ft = await Task.Run(FileTransferEnforcer.Clear, ct);
                        _log.LogWarning("{Reason}: browser download/upload block → {Result}", reason, ft.Detail);
                    }
                    else
                    {
                        _log.LogWarning("Standard user (or nobody) at the screen — every DLP policy forced back ON");
                    }
                    _lastReason = reason;
                    DlpSignals.RequestEnforce();
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Admin console check failed");
            }
            try { await DlpSignals.WaitConsoleCheckAsync(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) { break; }
        }
    }
}
