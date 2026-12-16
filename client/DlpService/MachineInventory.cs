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
        // Windows activation status + product key (SoftwareLicensing, root\CIMV2).
        // ApplicationID 55c92734-… is the Windows OS licence; only the installed SKU carries a
        // PartialProductKey. LicenseStatus: 1 = Activated, 0 = Not activated, 2/3/6 = grace, 5 = notify.
        Wmi("SELECT LicenseStatus, PartialProductKey FROM SoftwareLicensingProduct " +
            "WHERE ApplicationID = '55c92734-d682-4d71-983e-d6ec3f16059f'", o =>
        {
            var partial = Str(o["PartialProductKey"]);
            if (string.IsNullOrWhiteSpace(partial)) return; // SKU rows without a key
            if (o["LicenseStatus"] is uint st)
            {
                hw["windowsLicenseStatus"] = (int)st;
                hw["windowsActivated"] = st == 1;
            }
            hw["productKeyPartial"] = partial; // last 5 characters
        });
        // The full product key embedded in the firmware (OEM machines) — the real 25-char key.
        Wmi("SELECT OA3xOriginalProductKey FROM SoftwareLicensingService", o =>
        {
            var key = Str(o["OA3xOriginalProductKey"]);
            if (!string.IsNullOrWhiteSpace(key)) hw["productKey"] = key;
        });
        // Security posture: Secure Boot (registry), TPM, BitLocker.
        hw["secureBoot"] = ReadSecureBoot(); // true = on, false = off, null = legacy BIOS / unknown
        hw["tpmPresent"] = false;
        WmiNs(@"root\CIMV2\Security\MicrosoftTpm", "SELECT IsEnabled_InitialValue, SpecVersion FROM Win32_Tpm", o =>
        {
            hw["tpmPresent"] = true;
            if (o["IsEnabled_InitialValue"] is bool en) hw["tpmEnabled"] = en;
            var spec = Str(o["SpecVersion"]); // e.g. "2.0, 0, 1.38"
            if (spec.Length > 0) hw["tpmVersion"] = spec.Split(',')[0].Trim();
        });
        // BitLocker: ProtectionStatus per fixed volume (1 = protected/on, 0 = off).
        bool anyVol = false, anyOn = false;
        WmiNs(@"root\CIMV2\Security\MicrosoftVolumeEncryption",
            "SELECT ProtectionStatus FROM Win32_EncryptableVolume", o =>
        {
            anyVol = true;
            if (o["ProtectionStatus"] is uint ps && ps == 1) anyOn = true;
        });
        if (anyVol) hw["bitlocker"] = anyOn ? "on" : "off";
        return hw;
    }

    /// <summary>Secure Boot from the firmware state key. null = the key is absent (legacy BIOS / unknown).</summary>
    private static bool? ReadSecureBoot()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
            return k?.GetValue("UEFISecureBootEnabled") is int i ? i == 1 : (bool?)null;
        }
        catch { return null; }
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
    /// <summary>
    /// Uninstall: undo DisableAutoSignIn — remove the "sign in automatically after a restart"
    /// policy we set (Windows default = value absent). AutoAdminLogon=0 is already the default.
    /// </summary>
    internal static string RestoreAutoSignIn()
    {
        if (!OperatingSystem.IsWindows()) return "unsupported_os";
        try
        {
            using var pol = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", writable: true);
            if (pol?.GetValue("DisableAutomaticRestartSignOn") is int v && v == 1)
            {
                pol.DeleteValue("DisableAutomaticRestartSignOn", throwOnMissingValue: false);
                return "removed DisableAutomaticRestartSignOn";
            }
            return "absent";
        }
        catch (Exception ex) { return "failed: " + ex.Message; }
    }

    /// <summary>
    /// Uninstall: browser policy keys Alpha created (Chrome / Edge / Brave / Chromium) are left
    /// empty after their values are removed — delete them when empty so the browser no longer
    /// says "managed by your organization" and gpedit / regedit show nothing of ours.
    /// </summary>
    internal static string RemoveEmptyBrowserPolicyKeys()
    {
        if (!OperatingSystem.IsWindows()) return "unsupported_os";
        var removed = new List<string>();
        foreach (var path in new[]
                 {
                     @"SOFTWARE\Policies\Google\Chrome", @"SOFTWARE\Policies\Google",
                     @"SOFTWARE\Policies\Microsoft\Edge",
                     @"SOFTWARE\Policies\BraveSoftware\Brave", @"SOFTWARE\Policies\BraveSoftware",
                     @"SOFTWARE\Policies\Chromium",
                 })
        {
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(path))
                {
                    if (k == null || k.ValueCount > 0 || k.SubKeyCount > 0) continue;
                }
                Registry.LocalMachine.DeleteSubKey(path, throwOnMissingSubKey: false);
                removed.Add(path);
            }
            catch { /* best effort */ }
        }
        return removed.Count == 0 ? "none" : "removed " + string.Join(", ", removed);
    }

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
        var session = WTSGetActiveConsoleSessionId();
        return session != 0xFFFFFFFF && SessionUserIsAlphaManaged((int)session, managedMarker);
    }

    /// <summary>Session id of the user at the PC's screen (-1 when none).</summary>
    internal static int ActiveConsoleSessionId()
    {
        var s = WTSGetActiveConsoleSessionId();
        return s == 0xFFFFFFFF ? -1 : (int)s;
    }

    /// <summary>
    /// The tracker follows the person at the screen: when an Alpha employee account is the
    /// active user, close trackers left running in OTHER (background / switched-away)
    /// sessions — only one tracker can run per PC, so a leftover one (e.g. started by the
    /// installer in the admin's session) would stop the employee's tracker from starting.
    /// Returns how many were closed.
    /// </summary>
    internal static int CloseTrackersOutsideActiveSession(string exeName)
    {
        var active = ActiveConsoleSessionId();
        if (active < 0) return 0;
        var n = 0;
        foreach (var p in System.Diagnostics.Process.GetProcessesByName(exeName))
        {
            using (p)
            {
                try
                {
                    if (p.SessionId == active || p.SessionId == 0) continue;
                    p.Kill();
                    n++;
                }
                catch { /* already gone / access */ }
            }
        }
        return n;
    }

    /// <summary>Windows user signed in to a session ("" when none).</summary>
    internal static string SessionUserName(int session)
    {
        try
        {
            if (!WTSQuerySessionInformationW(IntPtr.Zero, session, 5 /* WTSUserName */, out var buf, out _))
                return "";
            try { return Marshal.PtrToStringUni(buf) ?? ""; }
            finally { WTSFreeMemory(buf); }
        }
        catch { return ""; }
    }

    /// <summary>
    /// What the web shows under "Status on the PC": who is at the screen, where trackers
    /// run, whether an update is in progress. Lets an admin see why a PC is not tracking
    /// without running anything on it.
    /// </summary>
    internal static Dictionary<string, object?> TrackerStatus(string exeName, string managedMarker)
    {
        var active = ActiveConsoleSessionId();
        var activeUser = active >= 0 ? SessionUserName(active) : "";
        var trackers = new List<string>();
        foreach (var p in System.Diagnostics.Process.GetProcessesByName(exeName))
        {
            using (p)
            {
                try
                {
                    var u = SessionUserName(p.SessionId);
                    trackers.Add((u.Length > 0 ? u : "session " + p.SessionId) + (p.SessionId == active ? " (at screen)" : " (background)"));
                }
                catch { /* gone */ }
            }
        }
        return new Dictionary<string, object?>
        {
            ["userAtScreen"] = activeUser,
            ["userAtScreenIsEmployee"] = active >= 0 && activeUser.Length > 0 && SessionUserIsAlphaManaged(active, managedMarker),
            ["trackers"] = trackers.Distinct().OrderBy(x => x).ToList(),
            ["updateInProgress"] = UpdatePaths.IsUpdateInProgress(),
            // Desktop wallpaper from the web: {sha256, state, accounts, error} (no timestamps).
            ["wallpaper"] = WallpaperEnforcer.StatusForWeb(),
            ["lastAutoLogin"] = MachineAccountWorker.LastAutoLogin,
            ["faceGate"] = FaceGate.Enabled ? FaceGate.Status : "",
            ["awayLock"] = AwayLockStatus(activeUser),
            // Web "Remove restrictions": is the person at the screen unrestricted ("admin_console" |
            // "tracking_stopped" | ""), and which employees' removal this PC applies right now (the
            // web shows "restrictions off" only once the PC lists the employee here).
            ["restrictionsPaused"] = ConsolePause.Reason ?? "",
            ["trackingStopped"] = TrackingStop.InForceEmployeeIds(TrackingStop.Accounts, DateTimeOffset.UtcNow),
        };
    }

    /// <summary>The away lock's own status line, written by the tracker in the user's profile.</summary>
    private static string AwayLockStatus(string user)
    {
        try
        {
            if (user.Length == 0 || FaceGate.IsGate(user)) return "";
            var sid = ((System.Security.Principal.SecurityIdentifier)new System.Security.Principal.NTAccount(user)
                .Translate(typeof(System.Security.Principal.SecurityIdentifier))).Value;
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid);
            var profile = key?.GetValue("ProfileImagePath") as string;
            if (string.IsNullOrEmpty(profile)) return "";
            var path = Path.Combine(Environment.ExpandEnvironmentVariables(profile), "AppData", "Local", "AlphaAITracker", "away_lock_status.json");
            if (!File.Exists(path)) return "no status yet (tracker not running the away lock)";
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var state = doc.RootElement.GetProperty("state").GetString() ?? "";
            var at = doc.RootElement.GetProperty("at").GetDateTimeOffset();
            var age = DateTimeOffset.UtcNow - at;
            return age > TimeSpan.FromSeconds(45)
                ? $"{state} (last update {(int)age.TotalSeconds} s ago — away lock may be stuck)"
                : state;
        }
        catch
        {
            return "";
        }
    }

    internal static bool SessionUserIsAlphaManaged(int session, string managedMarker)
    {
        try
        {
            if (!WTSQuerySessionInformationW(IntPtr.Zero, session, 5 /* WTSUserName */, out var buf, out _))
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

    // The sign-in screen (LogonUI) is never restarted by this service any more: restarting it
    // made the screen blink in a loop (Windows re-writes the selected user each time it opens)
    // and could abort a sign-in in progress. New / removed accounts appear the next time the
    // sign-in screen opens on its own (sign-out, lock, restart).

    private const string LogonUiKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\LogonUI";
    private static readonly string[] LastUserValues =
        ["LastLoggedOnUser", "LastLoggedOnSAMUser", "LastLoggedOnDisplayName", "LastLoggedOnUserSID", "SelectedUserSID"];

    /// <summary>
    /// Employee accounts have no password, so a pre-selected "last signed-in user" on the
    /// sign-in screen is signed in by a single click / Enter. When nobody is signed in at
    /// the screen, forget the last user and refresh the sign-in screen so nobody is
    /// pre-selected — each employee clicks their own name. Off with
    /// ALPHA_MACHINE_NO_LAST_USER=false. Returns a note when it changed something.
    /// </summary>
    internal static string? ForgetLastSignedInUser()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("ALPHA_MACHINE_NO_LAST_USER"), "false",
                StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var notes = new List<string>();
            if (DisableAutoSignIn() is { } auto) notes.Add(auto);

            // Forget the last user right after every sign-in too (not only at the sign-in
            // screen): after a restart Windows would otherwise sign that passwordless user in
            // before this service even starts. Nobody remembered = the user list is shown.
            using var key = Registry.LocalMachine.OpenSubKey(LogonUiKey, writable: true);
            var removed = 0;
            if (key != null)
            {
                foreach (var v in LastUserValues)
                {
                    if (key.GetValue(v) is string s && s.Length > 0)
                    {
                        key.DeleteValue(v, throwOnMissingValue: false);
                        removed++;
                    }
                }
            }
            // Never restart the sign-in screen here: a sign-in can be in progress (password
            // being typed, "Welcome") while no user is reported yet — restarting LogonUI then
            // aborts that sign-in. Clearing is enough; the next sign-in screen shows the list.
            if (removed > 0)
                notes.Add("forgot the last signed-in user (no auto sign-in after restart)");
            return notes.Count > 0 ? string.Join("; ", notes) : null;
        }
        catch (Exception ex)
        {
            return "could not clear the last signed-in user: " + ex.Message;
        }
    }

    /// <summary>
    /// No automatic sign-in at boot: turn off Windows' "sign in automatically after a
    /// restart / update" (ARSO policy) and classic auto-logon (Winlogon AutoAdminLogon).
    /// Returns a note only when something was changed.
    /// </summary>
    private static string? DisableAutoSignIn()
    {
        var changed = new List<string>();
        try
        {
            using var pol = Registry.LocalMachine.CreateSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", writable: true);
            var current = pol?.GetValue("DisableAutomaticRestartSignOn") as int?;
            if (pol != null && current != 1)
            {
                pol.SetValue("DisableAutomaticRestartSignOn", 1, RegistryValueKind.DWord);
                changed.Add("automatic sign-in after restart turned off");
            }
            // Earlier builds set "Interactive logon: Don't display last signed-in" (=1). That hides
            // the whole users list on the sign-in screen (only an empty user-name box is left), so
            // employees could not pick their account. Auto sign-in is already off via the ARSO
            // policy above and AutoAdminLogon below, so the list is shown again: remove our value.
            if (pol?.GetValue("DontDisplayLastUserName") is int dontShowLast && dontShowLast == 1)
            {
                pol.DeleteValue("DontDisplayLastUserName", throwOnMissingValue: false);
                changed.Add("users list shown again on the sign-in screen");
            }
        }
        catch { /* best effort */ }
        try
        {
            using var wl = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", writable: true);
            if (!FaceGate.Enabled && wl?.GetValue("AutoAdminLogon") is string a && a.Trim() == "1")
            {
                wl.SetValue("AutoAdminLogon", "0", RegistryValueKind.String);
                changed.Add("Windows auto-logon turned off");
            }
        }
        catch { /* best effort */ }
        return changed.Count > 0 ? string.Join("; ", changed) : null;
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

    /// <summary>WMI query against a specific namespace (TPM / BitLocker live outside root\CIMV2).</summary>
    private static void WmiNs(string ns, string query, Action<ManagementBaseObject> each)
    {
        try
        {
            var scope = new ManagementScope(ns);
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(query));
            using var results = searcher.Get();
            foreach (var o in results)
            {
                using (o) each(o);
            }
        }
        catch { /* namespace may be absent (no TPM / BitLocker) */ }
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
