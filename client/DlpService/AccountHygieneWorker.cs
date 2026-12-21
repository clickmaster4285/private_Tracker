using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace AlphaAITracker.Service;

/// <summary>
/// Local Windows account hygiene on every PC (LocalSystem):
/// <list type="number">
/// <item><b>Idle admin sign-out</b> — an administrator (e.g. CAUAdmin) at the screen switches every
/// restriction OFF. One left signed in kept 8 PCs unrestricted for days. After
/// <c>ALPHA_ADMIN_IDLE_SIGNOUT_MIN</c> minutes (default 30, 0 = off) with no keyboard / mouse input in
/// that session it is signed out, so the face gate and every restriction come back.</item>
/// <item><b>defaultuser0</b> — the leftover Windows-setup account: removed with its profile
/// (never while it is signed in). <c>ALPHA_REMOVE_DEFAULTUSER0=false</c> turns this off.</item>
/// <item><b>Extra administrators</b> — local user accounts other than CAUAdmin and the built-in
/// Administrator (e.g. cau-01 / cau-02) are removed from Administrators and kept in Users, so the
/// tracker no longer treats them as "admin at the screen". Only done when CAUAdmin exists, is enabled
/// and is itself an administrator, so IT can never be locked out. <c>ALPHA_KEEP_ADMINS</c>
/// (comma-separated, default CAUAdmin) lists accounts that stay admin;
/// <c>ALPHA_DEMOTE_EXTRA_ADMINS=false</c> turns this off.</item>
/// </list>
/// </summary>
public sealed class AccountHygieneWorker : BackgroundService
{
    internal const string IdleProbeArg = "--idle-probe";
    private static readonly TimeSpan AccountsEvery = TimeSpan.FromHours(6);
    private static readonly TimeSpan IdleCheckEvery = TimeSpan.FromMinutes(1);

    private readonly ILogger<AccountHygieneWorker> _log;
    private DateTimeOffset _nextAccounts = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(3);

    public AccountHygieneWorker(ILogger<AccountHygieneWorker> log) => _log = log;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { await Task.Delay(TimeSpan.FromSeconds(60), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            try { CheckIdleAdmin(); }
            catch (Exception ex) { _log.LogDebug(ex, "Idle admin check failed"); }

            if (DateTimeOffset.UtcNow >= _nextAccounts)
            {
                _nextAccounts = DateTimeOffset.UtcNow + AccountsEvery;
                try { if (Flag("ALPHA_REMOVE_DEFAULTUSER0", true)) RemoveDefaultUser0(); }
                catch (Exception ex) { _log.LogWarning(ex, "Accounts: defaultuser0 clean-up failed"); }
                try { if (Flag("ALPHA_DEMOTE_EXTRA_ADMINS", true)) DemoteExtraAdmins(); }
                catch (Exception ex) { _log.LogWarning(ex, "Accounts: administrator clean-up failed"); }
            }
            try { await Task.Delay(IdleCheckEvery, ct); } catch (OperationCanceledException) { break; }
        }
    }

    // ── 1. Idle administrator sign-out ───────────────────────────────────────

    private void CheckIdleAdmin()
    {
        var limitMin = IntEnv("ALPHA_ADMIN_IDLE_SIGNOUT_MIN", 30);
        if (limitMin <= 0) return;
        var session = MachineInventory.ActiveConsoleSessionId();
        if (session <= 0) return;
        var user = MachineInventory.SessionUserName(session);
        if (user.Length == 0 || string.Equals(user, FaceGate.GateUser, StringComparison.OrdinalIgnoreCase)) return;
        if (!LocalAdmins.IsAdminSession(session)) return;

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        var idleSec = UserSessionProcessLauncher.RunAsSystemInSessionAndWait(exe, IdleProbeArg, session, 20_000, _log);
        if (idleSec is not int s || s < 0) return;
        if (s < limitMin * 60) return;

        _log.LogWarning("Admin idle sign-out: {User} has not used keyboard or mouse for {Min} min — signing out so restrictions come back",
            user, s / 60);
        if (!SessionGuardEnforcer.LogoffSession(session))
            _log.LogWarning("Admin idle sign-out: Windows refused to sign out session {Session}", session);
    }

    /// <summary>
    /// <c>AlphaAITracker.Service.exe --idle-probe</c>: runs inside the user's session and exits with
    /// the seconds since that session's last keyboard / mouse input (-1 on error).
    /// </summary>
    internal static int RunIdleProbe()
    {
        if (!OperatingSystem.IsWindows()) return -1;
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return -1;
        var idleMs = unchecked((uint)Environment.TickCount - info.dwTime);
        return (int)Math.Min(idleMs / 1000, 7 * 24 * 3600);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    // ── 2. defaultuser0 ──────────────────────────────────────────────────────

    [SupportedOSPlatform("windows")]
    private void RemoveDefaultUser0()
    {
        const string name = "defaultuser0";
        string? sid = null;
        try { sid = new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier)).Value; }
        catch { /* account does not exist */ }

        if (sid != null)
        {
            if (SessionGuardEnforcer.SignedInSessions().Any(s => string.Equals(s.User, name, StringComparison.OrdinalIgnoreCase)))
            {
                _log.LogInformation("Accounts: {User} is signed in — not removed now", name);
                return;
            }
            var (code, output) = Run("net.exe", $"user {name} /delete");
            if (code == 0) _log.LogWarning("Accounts: removed the leftover Windows-setup account {User}", name);
            else _log.LogWarning("Accounts: could not remove {User} (net exit {Code}: {Out})", name, code, output);
        }

        // Its profile (C:\Users\defaultuser0 + registry entry): Win32_UserProfile.Delete removes both.
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT * FROM Win32_UserProfile WHERE Special = FALSE AND Loaded = FALSE");
            foreach (ManagementObject p in searcher.Get())
            {
                using (p)
                {
                    var path = p["LocalPath"]?.ToString() ?? "";
                    var psid = p["SID"]?.ToString() ?? "";
                    if (!string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase) &&
                        !(sid != null && psid == sid)) continue;
                    p.Delete();
                    _log.LogWarning("Accounts: removed {User}'s profile {Path}", name, path);
                }
            }
        }
        catch (Exception ex) { _log.LogDebug(ex, "Accounts: defaultuser0 profile clean-up"); }
    }

    // ── 3. Extra administrators ──────────────────────────────────────────────

    [SupportedOSPlatform("windows")]
    private void DemoteExtraAdmins()
    {
        var adminsGroup = GroupName("S-1-5-32-544");
        var usersGroup = GroupName("S-1-5-32-545");
        if (adminsGroup == null || usersGroup == null) return;

        var keep = new HashSet<string>(
            (Environment.GetEnvironmentVariable("ALPHA_KEEP_ADMINS") ?? "CAUAdmin")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);
        if (keep.Count == 0) keep.Add("CAUAdmin");

        var members = LocalAdminUsers(adminsGroup);
        // Safety: at least one kept admin account must exist, be enabled and be an administrator.
        var keptAdmin = members.FirstOrDefault(m => keep.Contains(m.Name) && !m.Disabled);
        if (keptAdmin == null)
        {
            _log.LogWarning("Accounts: no enabled {Keep} administrator on this PC — extra administrators left unchanged",
                string.Join("/", keep));
            return;
        }

        foreach (var m in members)
        {
            if (keep.Contains(m.Name)) continue;
            if (m.Sid.EndsWith("-500", StringComparison.Ordinal)) continue; // built-in Administrator
            if (string.Equals(m.Name, FaceGate.GateUser, StringComparison.OrdinalIgnoreCase)) continue;
            var (addCode, _) = Run("net.exe", $"localgroup \"{usersGroup}\" \"{m.Name}\" /add"); // 1378 = already member
            var (code, output) = Run("net.exe", $"localgroup \"{adminsGroup}\" \"{m.Name}\" /delete");
            if (code == 0)
                _log.LogWarning("Accounts: {User} is no longer an administrator (standard user now; kept admin: {Kept})",
                    m.Name, keptAdmin.Name);
            else
                _log.LogWarning("Accounts: could not remove {User} from {Group} (net exit {Code}: {Out}; users add {Add})",
                    m.Name, adminsGroup, code, output, addCode);
        }
    }

    private sealed record LocalUser(string Name, string Sid, bool Disabled);

    /// <summary>Local user accounts (not groups, not domain accounts) in the Administrators group.</summary>
    [SupportedOSPlatform("windows")]
    private static List<LocalUser> LocalAdminUsers(string adminsGroup)
    {
        var list = new List<LocalUser>();
        var machine = Environment.MachineName.Replace("'", "''");
        var group = adminsGroup.Replace("'", "''");
        using var searcher = new ManagementObjectSearcher(
            $"ASSOCIATORS OF {{Win32_Group.Domain='{machine}',Name='{group}'}} WHERE AssocClass=Win32_GroupUser ResultClass=Win32_UserAccount");
        foreach (ManagementObject o in searcher.Get())
        {
            using (o)
            {
                if (o["LocalAccount"] is not true) continue;
                list.Add(new LocalUser(o["Name"]?.ToString() ?? "", o["SID"]?.ToString() ?? "", o["Disabled"] is true));
            }
        }
        return list.Where(u => u.Name.Length > 0).ToList();
    }

    [SupportedOSPlatform("windows")]
    private static string? GroupName(string sid)
    {
        try
        {
            var full = new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value; // BUILTIN\Administrators (localized)
            var i = full.IndexOf('\\');
            return i >= 0 ? full[(i + 1)..] : full;
        }
        catch { return null; }
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static (int Code, string Output) Run(string exe, string args)
    {
        using var p = new Process
        {
            StartInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe), args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };
        p.Start();
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch { /* ignore */ } return (-1, "timeout"); }
        var text = (o.Result + " " + e.Result).Replace("\r", " ").Replace("\n", " ").Trim();
        return (p.ExitCode, text.Length > 200 ? text[..200] : text);
    }

    private static bool Flag(string name, bool def)
    {
        var v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(v)) return def;
        return !(v.Equals("false", StringComparison.OrdinalIgnoreCase) || v == "0" || v.Equals("off", StringComparison.OrdinalIgnoreCase));
    }

    private static int IntEnv(string name, int def) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : def;
}
