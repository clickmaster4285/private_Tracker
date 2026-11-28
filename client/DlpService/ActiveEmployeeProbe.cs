using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// Which employee is at the keyboard right now: the user of the ACTIVE console session and the
/// tracker login stored in that user's profile.
/// <para>
/// The camera gate must ask the server about this employee — not about whichever profile's
/// tracker database was written last (<see cref="TrackerTokenProbe"/>). On a shared shift PC
/// three accounts can each hold a valid device token; the newest one is often a coworker who
/// was already seen by a camera.
/// </para>
/// </summary>
internal static class ActiveEmployeeProbe
{
    internal readonly record struct ActiveEmployee(string Account, string EmployeeId, string DeviceToken);

    private const int WtsActive = 0;
    private const int WtsConnectState = 8;
    private const int WtsUserName = 5;
    private const int WtsDomainName = 7;

    private static readonly object Gate = new();
    private static string _cachedKey = "";
    private static ActiveEmployee? _cached;
    private static DateTimeOffset _cachedAt;

    /// <summary>
    /// The active console employee, or <c>null</c> when nobody is signed in and active
    /// (sign-in / lock-out screen, disconnected) or the user has no tracker login.
    /// The profile database is re-read when the session / user changes, or every 30 s.
    /// </summary>
    public static ActiveEmployee? Current()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            var session = (int)WTSGetActiveConsoleSessionId();
            if (session <= 0 || session == unchecked((int)0xFFFFFFFF))
                return null;
            if (QueryInt(session, WtsConnectState) != WtsActive)
                return null;
            var user = QueryString(session, WtsUserName);
            if (user.Length == 0)
                return null;
            var domain = QueryString(session, WtsDomainName);
            var account = domain.Length > 0 ? domain + "\\" + user : user;
            var key = session + "|" + account;

            lock (Gate)
            {
                if (key == _cachedKey && DateTimeOffset.UtcNow - _cachedAt < TimeSpan.FromSeconds(30))
                    return _cached;
            }

            ActiveEmployee? found = null;
            var profileDir = ProfileDirFor(account);
            if (profileDir is not null && LogonHoursWorker.ReadTrackerLogin(profileDir) is { } login
                && !string.IsNullOrWhiteSpace(login.DeviceToken))
                found = new ActiveEmployee(account, login.EmployeeId, login.DeviceToken);

            lock (Gate)
            {
                _cachedKey = key;
                _cached = found;
                _cachedAt = DateTimeOffset.UtcNow;
            }
            return found;
        }
        catch
        {
            return null; // unknown → caller treats as "nobody", i.e. closed
        }
    }

    private static string? ProfileDirFor(string account)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            var sid = ((SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier))).Value;
            using var k = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid);
            var dir = Environment.ExpandEnvironmentVariables(k?.GetValue("ProfileImagePath") as string ?? "");
            return dir.Length > 0 && Directory.Exists(dir) ? dir : null;
        }
        catch
        {
            return null;
        }
    }

    private static string QueryString(int sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out var buf, out _))
            return "";
        try { return Marshal.PtrToStringUni(buf) ?? ""; }
        finally { WTSFreeMemory(buf); }
    }

    private static int QueryInt(int sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out var buf, out var bytes))
            return -1;
        try { return bytes >= 4 ? Marshal.ReadInt32(buf) : -1; }
        finally { WTSFreeMemory(buf); }
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr hServer, int sessionId, int infoClass,
        out IntPtr ppBuffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
