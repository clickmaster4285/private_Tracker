using System.Management;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// PC inventory and the web-managed administrator (server migration 092), used by
/// <see cref="MachineAccountWorker"/>. Runs as LocalSystem — works at the lock screen and
/// before anyone signs in.
///
/// - <see cref="Hardware"/>: manufacturer / model / serial / CPU / RAM / disks / OS (WMI).
/// - <see cref="LocalAccounts"/>: every local account, admin membership, profile folder.
/// - <see cref="SetPassword"/>: password pushed from the web (one-shot command).
/// - <see cref="ProtectAdmin"/>: keep the chosen account enabled and in Administrators, and
///   deny "Delete" on its profile folder + ProfileList key so the profile cannot be removed
///   from Settings / System Properties. Not absolute: an administrator can take ownership.
/// </summary>
internal static class MachineInventory
{
    private const string AdminsSid = "S-1-5-32-544";
    private const string UsersSid = "S-1-5-32-545";
    private const string ProfileListKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

    // ─── Hardware ───────────────────────────────────────────────────────────

    internal static Dictionary<string, object?> Hardware()
    {
        var hw = new Dictionary<string, object?>();
        Wmi("SELECT Manufacturer, Model, TotalPhysicalMemory FROM Win32_ComputerSystem", o =>
        {
            hw["manufacturer"] = Str(o["Manufacturer"]);
            hw["model"] = Str(o["Model"]);
            if (o["TotalPhysicalMemory"] is ulong mem) hw["ramMb"] = (long)(mem / 1024 / 1024);
        });
        Wmi("SELECT SerialNumber FROM Win32_BIOS", o => hw["serial"] = Str(o["SerialNumber"]));
        Wmi("SELECT Name, NumberOfCores FROM Win32_Processor", o =>
        {
            hw["cpu"] = Str(o["Name"]);
            if (o["NumberOfCores"] is uint cores) hw["cores"] = (int)cores;
        });
        long diskTotal = 0, diskFree = 0;
        Wmi("SELECT Size, FreeSpace FROM Win32_LogicalDisk WHERE DriveType = 3", o =>
        {
            if (o["Size"] is ulong size) diskTotal += (long)(size / 1024 / 1024 / 1024);
            if (o["FreeSpace"] is ulong free) diskFree += (long)(free / 1024 / 1024 / 1024);
        });
        hw["diskGb"] = diskTotal;
        hw["diskFreeGb"] = diskFree;
        Wmi("SELECT Caption, BuildNumber FROM Win32_OperatingSystem", o =>
        {
            hw["os"] = Str(o["Caption"]);
            hw["osBuild"] = Str(o["BuildNumber"]);
        });
        return hw;
    }

    // ─── Local accounts ─────────────────────────────────────────────────────

    internal static List<Dictionary<string, object?>> LocalAccounts(string managedMarker)
    {
        var admins = GroupMemberSids(AdminsSid);
        var profiles = new Dictionary<string, (string Path, string LastUse)>(StringComparer.OrdinalIgnoreCase);
        Wmi("SELECT SID, LocalPath, LastUseTime FROM Win32_UserProfile WHERE Special = FALSE", o =>
        {
            var sid = Str(o["SID"]);
            if (sid.Length > 0)
                profiles[sid] = (Str(o["LocalPath"]), LastUse(o["LastUseTime"]));
        });

        var list = new List<Dictionary<string, object?>>();
        Wmi("SELECT Name, SID, Disabled, Description FROM Win32_UserAccount WHERE LocalAccount = TRUE", o =>
        {
            var sid = Str(o["SID"]);
            var name = Str(o["Name"]);
            // Hide Windows' own service accounts (DefaultAccount, WDAGUtilityAccount, Guest).
            if (sid.EndsWith("-503") || sid.EndsWith("-504") || sid.EndsWith("-501")) return;
            profiles.TryGetValue(sid, out var prof);
            list.Add(new Dictionary<string, object?>
            {
                ["name"] = name,
                ["sid"] = sid,
                ["enabled"] = o["Disabled"] is bool d ? !d : true,
                ["isAdmin"] = admins.Contains(sid),
                ["isBuiltinAdmin"] = sid.EndsWith("-500"),
                ["alphaManaged"] = Str(o["Description"]).StartsWith(managedMarker, StringComparison.Ordinal),
                ["profilePath"] = prof.Path ?? "",
                ["lastUse"] = prof.LastUse ?? "",
            });
        });
        return list.OrderBy(a => (string)a["name"]!, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ─── Password from the web ──────────────────────────────────────────────

    /// <summary>Set a local account's password. Returns null on success, else the error.</summary>
    internal static string? SetPassword(string user, string password)
    {
        if (string.IsNullOrWhiteSpace(user) || password.Length == 0) return "missing user or password";
        var info = new USER_INFO_1003 { usri1003_password = password };
        var rc = NetUserSetInfo(null, user.Trim(), 1003, ref info, out _);
        return rc switch
        {
            0 => null,
            2221 => $"Windows account '{user}' does not exist on this PC",
            2245 => "Password does not meet this PC's password policy (length / complexity)",
            5 => "Access denied",
            _ => $"Windows error {rc}",
        };
    }

    // ─── Protected administrator ────────────────────────────────────────────

    private static string ProtectStatePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ServiceIdentity.AppMutex, "dlp", "admin-protect.txt");

    /// <summary>Keep <paramref name="account"/> enabled, an administrator, and its profile undeletable.</summary>
    internal static string ProtectAdmin(string account)
    {
        account = account.Trim();
        string sid;
        try
        {
            sid = new NTAccount(Environment.MachineName, account).Translate(typeof(SecurityIdentifier)).Value;
        }
        catch
        {
            return $"missing: Windows account '{account}' was not found on this PC";
        }

        var notes = new List<string>();
        try
        {
            // 1. Enabled. Never switch on Windows' hidden built-in Administrator (RID 500):
            // it is disabled on purpose and would appear as an extra account on the sign-in screen.
            if (NetUserGetInfo(null, account, 1, out var buf) == 0)
            {
                uint flags;
                try { flags = Marshal.PtrToStructure<USER_INFO_1_FLAGS>(buf).flags; }
                finally { NetApiBufferFree(buf); }
                if ((flags & UF_ACCOUNTDISABLE) != 0 && sid.EndsWith("-500", StringComparison.Ordinal))
                {
                    return "warning — the built-in Administrator is disabled by Windows; choose the PC's own admin account (e.g. the one used to install Windows)";
                }
                if ((flags & UF_ACCOUNTDISABLE) != 0)
                {
                    var f = new USER_INFO_1008 { usri1008_flags = flags & ~UF_ACCOUNTDISABLE };
                    if (NetUserSetInfo(null, account, 1008, ref f, out _) == 0) notes.Add("re-enabled");
                }
            }
            // 2. Administrator.
            if (!GroupMemberSids(AdminsSid).Contains(sid))
            {
                var group = new SecurityIdentifier(AdminsSid).Translate(typeof(NTAccount)).Value;
                group = group[(group.LastIndexOf('\\') + 1)..];
                var m = new LOCALGROUP_MEMBERS_INFO_3 { lgrmi3_domainandname = $"{Environment.MachineName}\\{account}" };
                if (NetLocalGroupAddMembers(null, group, 3, ref m, 1) == 0) notes.Add("re-added to Administrators");
            }
        }
        catch (Exception ex)
        {
            notes.Add("account check failed: " + ex.Message);
        }

        // 3. Profile folder + ProfileList key: deny Delete (folder object only, not its files).
        string profilePath = "";
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{ProfileListKey}\{sid}");
            profilePath = key?.GetValue("ProfileImagePath") as string ?? "";
        }
        catch { /* not signed in yet */ }

        if (profilePath.Length == 0 || !Directory.Exists(profilePath))
        {
            notes.Add("profile not created yet (protected after first sign-in)");
        }
        else
        {
            var prev = File.Exists(ProtectStatePath) ? File.ReadAllText(ProtectStatePath).Trim() : "";
            if (prev.Length > 0 && !prev.StartsWith(sid + "|", StringComparison.Ordinal))
                UnprotectAll(); // another account was protected before
            try
            {
                if (DenyDelete(profilePath, sid, add: true)) notes.Add("profile protected");
                Directory.CreateDirectory(Path.GetDirectoryName(ProtectStatePath)!);
                File.WriteAllText(ProtectStatePath, $"{sid}|{profilePath}");
            }
            catch (Exception ex)
            {
                notes.Add("profile protect failed: " + ex.Message);
            }
        }
        var head = notes.Any(n => n.Contains("failed")) ? "warning" : "ok";
        return notes.Count == 0 ? head : head + " — " + string.Join("; ", notes);
    }

    /// <summary>
    /// Undo an earlier mistake: versions ≤ 0.0.7 could switch on Windows' hidden built-in
    /// Administrator when it was picked as the managed account. If it is enabled, has never
    /// been used (no profile) and is not the account the web manages now, disable it again.
    /// Returns a note when it changed something.
    /// </summary>
    internal static string? RepairBuiltinAdmin(string? managedAccount)
    {
        try
        {
            string? name = null, sid = null;
            Wmi("SELECT Name, SID, Disabled FROM Win32_UserAccount WHERE LocalAccount = TRUE", o =>
            {
                var s = Str(o["SID"]);
                if (s.EndsWith("-500", StringComparison.Ordinal) && o["Disabled"] is false)
                {
                    name = Str(o["Name"]);
                    sid = s;
                }
            });
            if (name is null || sid is null) return null; // already disabled
            if (string.Equals(name, managedAccount?.Trim(), StringComparison.OrdinalIgnoreCase)) return null;

            using (var key = Registry.LocalMachine.OpenSubKey($@"{ProfileListKey}\{sid}"))
            {
                if (key != null) return null; // it has been used — someone enabled it on purpose
            }

            // Never disable it while someone is signed in with it.
            if (IsSignedIn(name)) return null;

            if (NetUserGetInfo(null, name, 1, out var buf) != 0) return null;
            uint flags;
            try { flags = Marshal.PtrToStructure<USER_INFO_1_FLAGS>(buf).flags; }
            finally { NetApiBufferFree(buf); }
            var f = new USER_INFO_1008 { usri1008_flags = flags | UF_ACCOUNTDISABLE };
            return NetUserSetInfo(null, name, 1008, ref f, out _) == 0
                ? $"disabled the unused built-in '{name}' account (switched on by an earlier version)"
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSignedIn(string user)
    {
        var signedIn = false;
        Wmi("SELECT UserName FROM Win32_ComputerSystem", o =>
        {
            var u = Str(o["UserName"]);
            if (u.EndsWith("\\" + user, StringComparison.OrdinalIgnoreCase)) signedIn = true;
        });
        return signedIn;
    }

    /// <summary>Remove the profile protection this service added (admin protect turned off).</summary>
    internal static string UnprotectAll()
    {
        try
        {
            if (!File.Exists(ProtectStatePath)) return "";
            var parts = File.ReadAllText(ProtectStatePath).Trim().Split('|', 2);
            if (parts.Length == 2) DenyDelete(parts[1], parts[0], add: false);
            File.Delete(ProtectStatePath);
        }
        catch { /* best effort */ }
        return "";
    }

    /// <summary>Add/remove "deny Delete" for Administrators + Users on the folder and its ProfileList key.</summary>
    private static bool DenyDelete(string folder, string sid, bool add)
    {
        var changed = false;
        var who = new[] { new SecurityIdentifier(AdminsSid), new SecurityIdentifier(UsersSid) };

        var di = new DirectoryInfo(folder);
        if (di.Exists)
        {
            var acl = di.GetAccessControl();
            foreach (var w in who)
            {
                var rule = new FileSystemAccessRule(w, FileSystemRights.Delete,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);
                if (add && !HasRule(acl.GetAccessRules(true, false, typeof(SecurityIdentifier)), w, AccessControlType.Deny))
                {
                    acl.AddAccessRule(rule);
                    changed = true;
                }
                else if (!add)
                {
                    acl.RemoveAccessRuleSpecific(rule);
                    changed = true;
                }
            }
            if (changed) di.SetAccessControl(acl);
        }

        using var key = Registry.LocalMachine.OpenSubKey($@"{ProfileListKey}\{sid}",
            RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.ReadPermissions | RegistryRights.ChangePermissions);
        if (key != null)
        {
            var racl = key.GetAccessControl();
            var keyChanged = false;
            foreach (var w in who)
            {
                var rule = new RegistryAccessRule(w, RegistryRights.Delete,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);
                if (add && !HasRule(racl.GetAccessRules(true, false, typeof(SecurityIdentifier)), w, AccessControlType.Deny))
                {
                    racl.AddAccessRule(rule);
                    keyChanged = true;
                }
                else if (!add)
                {
                    racl.RemoveAccessRuleSpecific(rule);
                    keyChanged = true;
                }
            }
            if (keyChanged) key.SetAccessControl(racl);
            changed |= keyChanged;
        }
        return changed;
    }

    private static bool HasRule(AuthorizationRuleCollection rules, SecurityIdentifier who, AccessControlType type)
    {
        foreach (AuthorizationRule r in rules)
        {
            if (r.IdentityReference is SecurityIdentifier s && s == who &&
                ((r as FileSystemAccessRule)?.AccessControlType ?? (r as RegistryAccessRule)?.AccessControlType) == type)
                return true;
        }
        return false;
    }

    // ─── Active console user ────────────────────────────────────────────────

    /// <summary>
    /// True when the user signed in at the PC's screen is a Windows account Alpha created
    /// for an employee (comment starts with <paramref name="managedMarker"/>). The tracker
    /// watchdog uses it to start the tracker there even before any Alpha login exists.
    /// </summary>
    internal static bool ActiveUserIsAlphaManaged(string managedMarker)
    {
        try
        {
            var session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF) return false;
            if (!WTSQuerySessionInformationW(IntPtr.Zero, (int)session, 5 /* WTSUserName */, out var buf, out _))
                return false;
            string user;
            try { user = Marshal.PtrToStringUni(buf) ?? ""; }
            finally { WTSFreeMemory(buf); }
            if (user.Length == 0) return false;

            if (NetUserGetInfo(null, user, 1, out var ui) != 0) return false; // not a local account
            try
            {
                var comment = Marshal.PtrToStringUni(Marshal.PtrToStructure<USER_INFO_1_FLAGS>(ui).comment) ?? "";
                return comment.StartsWith(managedMarker, StringComparison.Ordinal);
            }
            finally { NetApiBufferFree(ui); }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The Windows sign-in screen (LogonUI) reads its list of accounts only when it starts.
    /// When nobody is signed in at the PC's screen, restart LogonUI so a just-created (or
    /// just-disabled) employee account shows up / disappears at once. Winlogon restarts it
    /// immediately. Never touches a signed-in (or locked) user's session.
    /// Off with ALPHA_MACHINE_REFRESH_SIGNIN=false.
    /// </summary>
    internal static string RefreshSignInScreen()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("ALPHA_MACHINE_REFRESH_SIGNIN"), "false",
                StringComparison.OrdinalIgnoreCase))
            return "off";
        try
        {
            var session = WTSGetActiveConsoleSessionId();
            if (session == 0xFFFFFFFF) return "no console session";
            if (WTSQuerySessionInformationW(IntPtr.Zero, (int)session, 5 /* WTSUserName */, out var buf, out _))
            {
                string user;
                try { user = Marshal.PtrToStringUni(buf) ?? ""; }
                finally { WTSFreeMemory(buf); }
                if (user.Length > 0) return "user signed in — list refreshes on next lock / switch user";
            }
            var n = 0;
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("LogonUI"))
            {
                using (p)
                {
                    if (p.SessionId != (int)session) continue;
                    p.Kill();
                    n++;
                }
            }
            return n > 0 ? "sign-in screen refreshed" : "sign-in screen not open";
        }
        catch (Exception ex)
        {
            return "refresh failed: " + ex.Message;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass,
        out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    // ─── helpers ────────────────────────────────────────────────────────────

    private static void Wmi(string query, Action<ManagementBaseObject> each)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(query);
            using var results = searcher.Get();
            foreach (var o in results)
            {
                using (o) each(o);
            }
        }
        catch { /* best effort */ }
    }

    private static string Str(object? v) => (v?.ToString() ?? "").Trim();

    private static string LastUse(object? v)
    {
        var s = Str(v);
        try { return s.Length > 0 ? ManagementDateTimeConverter.ToDateTime(s).ToUniversalTime().ToString("o") : ""; }
        catch { return ""; }
    }

    private static HashSet<string> GroupMemberSids(string groupSid)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var group = new SecurityIdentifier(groupSid).Translate(typeof(NTAccount)).Value;
            group = group[(group.LastIndexOf('\\') + 1)..];
            if (NetLocalGroupGetMembers(null, group, 0, out var buf, -1, out var read, out _, IntPtr.Zero) != 0)
                return set;
            try
            {
                var size = Marshal.SizeOf<IntPtr>();
                for (var i = 0; i < read; i++)
                {
                    var psid = Marshal.ReadIntPtr(buf, i * size);
                    set.Add(new SecurityIdentifier(psid).Value);
                }
            }
            finally { NetApiBufferFree(buf); }
        }
        catch { /* best effort */ }
        return set;
    }

    private const uint UF_ACCOUNTDISABLE = 0x0002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1_FLAGS
    {
        public IntPtr name;
        public IntPtr password;
        public uint password_age;
        public uint priv;
        public IntPtr home_dir;
        public IntPtr comment;
        public uint flags;
        public IntPtr script_path;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1003 { public string usri1003_password; }

    [StructLayout(LayoutKind.Sequential)]
    private struct USER_INFO_1008 { public uint usri1008_flags; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOCALGROUP_MEMBERS_INFO_3 { public string lgrmi3_domainandname; }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? server, string user, int level, ref USER_INFO_1003 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? server, string user, int level, ref USER_INFO_1008 buf, out int parmErr);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetInfo(string? server, string user, int level, out IntPtr buf);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupAddMembers(string? server, string group, int level, ref LOCALGROUP_MEMBERS_INFO_3 buf, int count);

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(string? server, string group, int level, out IntPtr buf,
        int prefMaxLen, out int entriesRead, out int totalEntries, IntPtr resume);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buf);
}
