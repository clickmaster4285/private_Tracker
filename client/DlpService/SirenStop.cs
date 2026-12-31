using System.Runtime.InteropServices;

namespace AlphaAITracker.Service;

/// <summary>
/// Secret Ctrl+Shift+F11 "stop siren" on the PC (works offline): the user name and password of a Windows
/// administrator of this PC, checked by Windows. Five wrong tries close it for five minutes. The
/// password is never stored or logged.
/// </summary>
internal static class SirenStop
{
    internal const int MaxWrong = 5;
    internal static readonly TimeSpan LockFor = TimeSpan.FromMinutes(5);

    private static readonly object Gate = new();
    private static int _wrong;
    private static DateTimeOffset _closedUntil;

    internal static object TryStop(string user, string password, ILogger log) =>
        TryStop(user, password, DateTimeOffset.UtcNow, IsAdministrator, () =>
        {
            log.LogWarning("Tamper siren stopped on the PC by administrator '{User}'", user.Trim());
            OfflineTamperGuard.StopAndSnooze(10);
            MachineAccountWorker.RaiseSecurityAlert("siren_stopped", "low",
                $"The siren was stopped on the PC by Windows administrator '{user.Trim()}'.", action: "alerted");
        });

    internal static object TryStop(string user, string password, DateTimeOffset now,
        Func<string, string, bool> isAdministrator, Action stop)
    {
        lock (Gate)
        {
            if (now < _closedUntil)
                return new { ok = false, error = "too_many", message = "Too many wrong tries. Wait 5 minutes." };
            if (string.IsNullOrWhiteSpace(user) || password.Length == 0)
                return new { ok = false, error = "empty", message = "Type the administrator's user name and password." };
            if (!isAdministrator(user.Trim(), password))
            {
                if (++_wrong >= MaxWrong)
                {
                    _wrong = 0;
                    _closedUntil = now + LockFor;
                }
                // One text for a wrong password and for a correct one of a normal account.
                return new { ok = false, error = "refused", message = "Not accepted. A Windows administrator of this PC is needed." };
            }
            _wrong = 0;
        }
        stop();
        return new { ok = true };
    }

    /// <summary>Test hook.</summary>
    internal static void Reset()
    {
        lock (Gate) { _wrong = 0; _closedUntil = default; }
    }

    private static bool IsAdministrator(string account, string password)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var domain = ".";
        var user = account;
        var i = account.IndexOf('\\');
        if (i >= 0) { domain = account[..i]; user = account[(i + 1)..]; }
        if (user.Length == 0) return false;
        var ok = LogonUserW(user, domain, password, 3 /* network */, 0, out var token);
        // Network sign-in not allowed for this account by policy: ask as a normal sign-in.
        if (!ok && Marshal.GetLastWin32Error() == 1385)
            ok = LogonUserW(user, domain, password, 2 /* interactive */, 0, out token);
        if (!ok) return false;
        CloseHandle(token);
        return LocalAdmins.IsAdminUser(domain == "." ? "" : domain, user);
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LogonUserW(string user, string domain, string password, int type, int provider, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
