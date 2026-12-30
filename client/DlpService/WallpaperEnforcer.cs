using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// One desktop wallpaper for every account (web: Settings → Runtime Policies → Desktop wallpaper),
/// applied by this LocalSystem service. Writes the per-user "Desktop Wallpaper" + "Prevent changing
/// desktop background" policy values (+ the matching Control Panel values) into every profile hive —
/// signed-in users' loaded hives, signed-out users' NTUSER.DAT (mounted with RegLoadKey only when the
/// picture or style changed) and the Default profile (so new accounts get it at their first sign-in) —
/// plus HKLM NoChangingWallPaper. Administrators are included; nothing here pauses for the admin
/// console, "Remove restrictions" or "Pause lockdown". Only Remove (web), uninstall / teardown and
/// the local switch ALPHA_DLP_WALLPAPER=false clear it.
///
/// Files (<c>%ProgramData%\&lt;folder&gt;\wallpaper\</c>, protected DACL: SYSTEM/Administrators full,
/// Authenticated Users read): <c>&lt;sha256&gt;.jpg|.png</c>, <c>state.json</c> (what this PC enforces —
/// read by <c>client.exe --wallpaper-apply</c>) and <c>marker.json</c> (every value we changed with its
/// prior data; SYSTEM + Administrators only). Both json files are trusted only when owned by SYSTEM /
/// Administrators.
/// </summary>
internal static class WallpaperEnforcer
{
    private static readonly object Gate = new();         // registry + marker
    private static readonly object DesiredLock = new();  // state.json
    private static readonly object StatusLock = new();
    private static readonly object HashLock = new();
    private static readonly object AclLock = new();

    private static volatile WallpaperDesired _desired = WallpaperDesired.Off;
    private static bool _stateDirty;
    private static WallpaperMarker _marker = new();
    private static bool _loaded;
    /// <summary>Uninstall / teardown cleared everything: never apply again in this process.</summary>
    private static volatile bool _frozen;
    private static volatile int _entries;

    private static readonly Dictionary<string, (long Length, DateTime Write, string Sha)> HashCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static bool _aclOk;
    private static List<(string Sid, string Dir)> _profiles = new();
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase);

    // Status for the web (pcStatus.wallpaper) — no timestamps, so pcStatus is re-sent only on change.
    private static bool _passDone;
    private static bool _localOff;
    private static int _accountsApplied, _accountsTotal;
    private static string? _hiveError;
    private static string _dlSha = "", _dlState = "", _dlError = "";
    private static bool _refreshPending;
    private static string? _refreshError;

    private const string ProfileListKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
    private const string ApplyResultFile = "wallpaper_apply.json";

    internal static string Root => DlpDataPaths.WallpaperRoot;
    private static string StatePath => Path.Combine(Root, "state.json");
    private static string MarkerPath => Path.Combine(Root, "marker.json");

    /// <summary>Temp mount names: HKU\&lt;AppMutex&gt;WP-&lt;sid&gt; / HKU\&lt;AppMutex&gt;WP-Default.</summary>
    internal static string MountPrefix => ServiceIdentity.AppMutex + "WP-";

    internal sealed record Result(bool Changed, int Written, bool ConsoleWritten, bool ConsoleDrift,
        int AccountsApplied, int AccountsTotal, IReadOnlyList<string> Errors, string Detail)
    {
        public static readonly Result None = new(false, 0, false, false, 0, 0, Array.Empty<string>(), "");
    }

    /// <summary>What this PC enforces (from the server, or state.json after a restart).</summary>
    internal static WallpaperDesired Desired => _desired;

    /// <summary>The marker still lists values we changed (something to restore).</summary>
    internal static bool HasAppliedState
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            lock (Gate)
            {
                EnsureLoaded(null);
                return _marker.Hives.Count > 0;
            }
        }
    }

    /// <summary>Writes state.json (delete + create → owner SYSTEM). True when the shown picture / style changed.</summary>
    internal static bool SetDesired(WallpaperDesired d)
    {
        if (!OperatingSystem.IsWindows()) return false;
        lock (DesiredLock)
        {
            var old = _desired;
            var changed = !string.Equals(old.Key, d.Key, StringComparison.Ordinal);
            if (changed || old != d || _stateDirty || !File.Exists(StatePath))
            {
                try
                {
                    WriteStateFile(d);
                    _stateDirty = false;
                }
                catch
                {
                    _stateDirty = true; // retried at the next sync / pass
                }
            }
            _desired = d;
            return changed;
        }
    }

    /// <summary>state.json + marker.json from disk; a file not owned by SYSTEM / Administrators is ignored.</summary>
    internal static void LoadFromDisk(ILogger log)
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (Gate)
        {
            _loaded = false;
            EnsureLoaded(log);
        }
    }

    /// <summary>Image exists and its SHA-256 matches (hash cached by path + length + write time).</summary>
    internal static bool IsReady(WallpaperDesired d)
    {
        if (!d.Active || !OperatingSystem.IsWindows()) return false;
        var path = ImagePath(d);
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length != d.Bytes) return false;
            var write = fi.LastWriteTimeUtc;
            lock (HashLock)
            {
                if (HashCache.TryGetValue(path, out var c) && c.Length == fi.Length && c.Write == write)
                    return string.Equals(c.Sha, d.Sha256, StringComparison.Ordinal);
            }
            string sha;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                sha = Convert.ToHexStringLower(SHA256.HashData(fs));
            lock (HashLock) HashCache[path] = (fi.Length, write, sha);
            return string.Equals(sha, d.Sha256, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Root\&lt;sha256&gt;.jpg|.png — built here, never taken from the server.</summary>
    internal static string ImagePath(WallpaperDesired d) =>
        Path.Combine(Root, d.Sha256 + (WallpaperPlan.ExtensionFor(d.ContentType) ?? ".jpg"));

    /// <summary>
    /// The wallpaper folder with a protected DACL: SYSTEM + Administrators full control, Authenticated
    /// Users read (they open the picture and state.json by full path). Without it the default ProgramData
    /// ACL would let any user drop or replace files here.
    /// </summary>
    internal static void EnsureFolderAcl()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (AclLock)
        {
            if (_aclOk && Directory.Exists(Root)) return;
            try
            {
                // A link (junction / symlink) planted where our folder belongs: remove the link only —
                // never what it points to — so the service never writes through it.
                var existing = new DirectoryInfo(Root);
                if (existing.Exists && existing.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    Directory.Delete(Root, recursive: false);
                var di = Directory.CreateDirectory(Root);
                // A folder someone else created first (owner not SYSTEM / Administrators): start clean.
                if (!IsTrustedOwner(OwnerOf(di)))
                {
                    try
                    {
                        Directory.Delete(Root, recursive: true);
                        di = Directory.CreateDirectory(Root);
                    }
                    catch { /* their DACL may lock us out: taking ownership below fixes that */ }
                }
                var sec = new DirectorySecurity();
                sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                    FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
                sec.SetOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
                try
                {
                    di.SetAccessControl(sec);
                }
                catch
                {
                    // Someone else's folder that shuts SYSTEM out: take it over with the backup /
                    // restore / take-ownership privileges (LocalSystem holds them). Only while no other
                    // thread has a profile hive mounted (Gate): ending the scope switches them off again.
                    var gate = Monitor.TryEnter(Gate);
                    try
                    {
                        try
                        {
                            if (!gate) throw new InvalidOperationException("hive pass running");
                            using var privileges = PrivilegeScope.Enable(takeOwnership: true);
                            di.SetAccessControl(sec);
                        }
                        catch
                        {
                            var dacl = new DirectorySecurity();
                            dacl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                            foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, false, typeof(SecurityIdentifier)))
                                dacl.AddAccessRule(rule);
                            di.SetAccessControl(dacl);
                        }
                    }
                    finally
                    {
                        if (gate) Monitor.Exit(Gate);
                    }
                }
                RemoveUntrustedEntries();
                _aclOk = true;
            }
            catch
            {
                // Best effort: retried at the next pass. Files are still verified by sha256 / owner.
            }
        }
    }

    /// <summary>
    /// Anything in the folder we did not create (owner not SYSTEM / Administrators, a link, a sub
    /// folder) — e.g. planted before the protected DACL was set — is deleted.
    /// </summary>
    private static void RemoveUntrustedEntries()
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(Root))
        {
            try
            {
                var attrs = File.GetAttributes(path);
                var link = attrs.HasFlag(FileAttributes.ReparsePoint);
                if (attrs.HasFlag(FileAttributes.Directory))
                {
                    Directory.Delete(path, recursive: !link); // a link: the link only
                    continue;
                }
                if (link || !IsTrustedOwner(OwnerOf(new FileInfo(path))))
                    File.Delete(path);
            }
            catch { /* retried when the folder ACL is checked again */ }
        }
    }

    private static string? OwnerOf(FileSystemInfo item)
    {
        try
        {
            FileSystemSecurity sec = item is DirectoryInfo dir
                ? dir.GetAccessControl(AccessControlSections.Owner)
                : ((FileInfo)item).GetAccessControl(AccessControlSections.Owner);
            return sec.GetOwner(typeof(SecurityIdentifier))?.Value;
        }
        catch
        {
            return null;
        }
    }

    // ─── full pass / console pass / restore ────────────────────────────────

    /// <summary>
    /// Full pass: HKLM → console hive → every other loaded hive (drift only) → signed-out profiles and
    /// the Default profile (mounted only when they do not hold this picture + style yet) → marker →
    /// old pictures no hive points to any more.
    /// </summary>
    internal static Result Apply(WallpaperDesired d, ILogger log)
    {
        if (!OperatingSystem.IsWindows() || !d.Active || _frozen || RemoteUninstall.Active) return Result.None;
        lock (Gate)
        {
            if (_frozen || RemoteUninstall.Active) return Result.None;
            EnsureLoaded(log);
            EnsureFolderAcl();
            UnmountLeftoversCore(log);

            var errors = new List<string>();
            var markerChanged = false;
            var written = 0;
            var consoleWritten = false;
            var consoleDrift = false;
            var userItems = WallpaperPlan.UserItems(ImagePath(d), d.Style);

            using (var hklm = OpenHklm())
                written += ApplyHiveKey(hklm, WallpaperPlan.HklmHive, WallpaperPlan.MachineItems(), d, null, "this PC",
                    errors, ref markerChanged, out _);

            var profiles = Profiles();
            var loaded = LoadedSids();
            var consoleSid = SessionSid(MachineInventory.ActiveConsoleSessionId());
            foreach (var sid in loaded.OrderBy(s => string.Equals(s, consoleSid, StringComparison.OrdinalIgnoreCase) ? 0 : 1))
            {
                using var root = OpenUserHive(sid);
                if (root is null) continue;
                var dir = profiles.FirstOrDefault(p => string.Equals(p.Sid, sid, StringComparison.OrdinalIgnoreCase)).Dir
                          ?? ProfileDir(sid);
                var w = ApplyHiveKey(root, sid, userItems, d, dir is null ? null : WallpaperPlan.TranscodedPathFor(dir),
                    AccountLabel(sid), errors, ref markerChanged, out var drift);
                written += w;
                if (string.Equals(sid, consoleSid, StringComparison.OrdinalIgnoreCase))
                {
                    consoleWritten = w > 0;
                    consoleDrift = drift;
                }
            }

            // Signed-out accounts: only when they do not hold this picture + style yet (a mounted
            // NTUSER.DAT blocks that user's sign-in for the few ms it is mounted).
            foreach (var (sid, dir) in profiles)
            {
                if (loaded.Contains(sid)) continue;
                _marker.Hives.TryGetValue(sid, out var e);
                if (!WallpaperPlan.NeedsHiveLoad(e, d)) continue;
                if (IsHiveLoaded(sid)) continue; // signed in meanwhile → loaded branch next pass
                written += MountAndApply(sid, Path.Combine(dir, "NTUSER.DAT"), userItems, d,
                    WallpaperPlan.TranscodedPathFor(dir), AccountLabel(sid), errors, ref markerChanged, log);
            }

            // Default profile: new accounts get the wallpaper (and the greyed setting) at first sign-in.
            var defaultDir = DefaultProfileDir();
            if (defaultDir != null && File.Exists(Path.Combine(defaultDir, "NTUSER.DAT")))
            {
                _marker.Hives.TryGetValue(WallpaperPlan.DefaultHive, out var e);
                if (WallpaperPlan.NeedsHiveLoad(e, d))
                    written += MountAndApply(WallpaperPlan.DefaultHive, Path.Combine(defaultDir, "NTUSER.DAT"), userItems, d,
                        null, "new accounts (Default profile)", errors, ref markerChanged, log);
            }

            // Profiles deleted since: nothing left to restore for them.
            foreach (var key in _marker.Hives.Keys.ToList())
            {
                if (!WallpaperPlan.IsProfileSid(key)) continue;
                if (loaded.Contains(key) || profiles.Any(p => string.Equals(p.Sid, key, StringComparison.OrdinalIgnoreCase))) continue;
                _marker.Hives.Remove(key);
                markerChanged = true;
            }

            if (markerChanged) SaveMarkerCore(errors);
            DeleteOldFiles(d, all: false);

            _profiles = profiles;
            _passDone = true;
            var (applied, total) = CountAccounts(d);
            SetPassStatus(applied, total, errors);
            return new Result(written > 0 || markerChanged, written, consoleWritten, consoleDrift, applied, total, errors,
                Summary(d, applied, total, errors));
        }
    }

    /// <summary>Every 3 s: HKLM + the console user's hive only (no mounting).</summary>
    internal static Result ApplyConsole(WallpaperDesired d, string? consoleSid, string? consoleProfile, ILogger log)
    {
        if (!OperatingSystem.IsWindows() || !d.Active || _frozen || RemoteUninstall.Active) return Result.None;
        lock (Gate)
        {
            if (_frozen || RemoteUninstall.Active) return Result.None;
            EnsureLoaded(log);
            var errors = new List<string>();
            var markerChanged = false;
            var written = 0;
            using (var hklm = OpenHklm())
                written += ApplyHiveKey(hklm, WallpaperPlan.HklmHive, WallpaperPlan.MachineItems(), d, null, "this PC",
                    errors, ref markerChanged, out _);

            var consoleWritten = 0;
            var consoleDrift = false;
            if (WallpaperPlan.IsProfileSid(consoleSid))
            {
                using var root = OpenUserHive(consoleSid!);
                if (root != null)
                {
                    consoleWritten = ApplyHiveKey(root, consoleSid!, WallpaperPlan.UserItems(ImagePath(d), d.Style), d,
                        consoleProfile is null ? null : WallpaperPlan.TranscodedPathFor(consoleProfile),
                        AccountLabel(consoleSid!), errors, ref markerChanged, out consoleDrift);
                    written += consoleWritten;
                }
            }
            if (markerChanged) SaveMarkerCore(errors);
            var (applied, total) = CountAccounts(d);
            if (markerChanged || written > 0 || errors.Count > 0) SetPassStatus(applied, total, errors);
            return new Result(written > 0 || markerChanged, written, consoleWritten > 0, consoleDrift, applied, total, errors,
                Summary(d, applied, total, errors));
        }
    }

    /// <summary>
    /// Restore every value in the marker (HKLM, loaded hives, signed-out hives mounted, Default): a
    /// value is put back only while it still holds our data. Desired → off (state.json {active:false});
    /// pictures are deleted once no hive is left to restore.
    /// </summary>
    internal static Result Clear(string reason, ILogger log)
    {
        if (!OperatingSystem.IsWindows()) return Result.None;
        if (reason is "uninstall" or "teardown") _frozen = true;
        lock (Gate)
        {
            EnsureLoaded(log);
            var errors = new List<string>();
            var had = _marker.Hives.Count;
            var restored = 0;
            if (had > 0)
            {
                UnmountLeftoversCore(log);
                var profiles = Profiles();
                var loaded = LoadedSids();
                foreach (var key in _marker.Hives.Keys.ToList())
                {
                    var entry = _marker.Hives[key];
                    var before = errors.Count;
                    bool done;
                    if (string.Equals(key, WallpaperPlan.HklmHive, StringComparison.OrdinalIgnoreCase))
                    {
                        using var hklm = OpenHklm();
                        done = RestoreHive(hklm, entry, null, "this PC", errors);
                    }
                    else if (string.Equals(key, WallpaperPlan.DefaultHive, StringComparison.OrdinalIgnoreCase))
                    {
                        var dir = DefaultProfileDir();
                        done = dir is null || !File.Exists(Path.Combine(dir, "NTUSER.DAT"))
                            || MountAndRestore(WallpaperPlan.DefaultHive, Path.Combine(dir, "NTUSER.DAT"), entry, null,
                                "new accounts (Default profile)", errors, log);
                    }
                    else if (loaded.Contains(key) || IsHiveLoaded(key))
                    {
                        using var root = OpenUserHive(key);
                        var dir = ProfileDir(key);
                        done = root != null && RestoreHive(root, entry, dir is null ? null : WallpaperPlan.TranscodedPathFor(dir),
                            AccountLabel(key), errors);
                    }
                    else
                    {
                        var p = profiles.FirstOrDefault(x => string.Equals(x.Sid, key, StringComparison.OrdinalIgnoreCase));
                        done = p.Sid is null // profile deleted: nothing left to restore
                            || MountAndRestore(key, Path.Combine(p.Dir, "NTUSER.DAT"), entry, WallpaperPlan.TranscodedPathFor(p.Dir),
                                AccountLabel(key), errors, log);
                    }
                    if (done)
                    {
                        _marker.Hives.Remove(key);
                        restored++;
                    }
                    else
                    {
                        entry.Error = errors.Count > before ? errors[^1] : "restore failed";
                    }
                }
                SaveMarkerCore(errors);
            }

            SetDesired(WallpaperDesired.Off);
            if (_marker.Hives.Count == 0) DeleteOldFiles(null, all: true);
            var left = _marker.Hives.Count;
            lock (StatusLock)
            {
                _hiveError = left > 0 ? errors.FirstOrDefault() : null;
                _refreshError = null;
                _dlSha = _dlState = _dlError = "";
            }
            var detail = left == 0
                ? $"removed ({reason}): {restored} hive(s) restored"
                : $"removing ({reason}): {left} hive(s) not restored yet — {errors.FirstOrDefault() ?? "will retry"}";
            if (had > 0)
                log.Log(left == 0 ? LogLevel.Information : LogLevel.Warning, "Wallpaper: {Detail}", detail);
            return new Result(had > 0, restored, false, false, 0, 0, errors, had > 0 ? detail : "");
        }
    }

    /// <summary>HKU\&lt;AppMutex&gt;WP-* left mounted by a crash → unload (that user could not sign in).</summary>
    internal static void UnmountLeftovers(ILogger log)
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (Gate) UnmountLeftoversCore(log);
    }

    /// <summary>SID of the user signed in to a session (null when nobody).</summary>
    internal static string? SessionSid(int session)
    {
        if (!OperatingSystem.IsWindows() || session <= 0) return null;
        try
        {
            if (!WTSQueryUserToken((uint)session, out var token)) return null;
            try
            {
                using var id = new WindowsIdentity(token);
                return id.User?.Value;
            }
            finally { CloseHandle(token); }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Profile folder of an account (ProfileList), null when unknown.</summary>
    internal static string? ProfileDir(string sid)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var hklm = OpenHklm();
            using var key = hklm.OpenSubKey(ProfileListKey + "\\" + sid);
            var p = key?.GetValue("ProfileImagePath") as string;
            return string.IsNullOrWhiteSpace(p) ? null : Environment.ExpandEnvironmentVariables(p);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Re-applies (or restores) the wallpaper on the signed-in desktop at once: starts
    /// <c>client.exe --wallpaper-apply</c> as the console user (not in the Face Gate session).
    /// </summary>
    internal static void LaunchSessionRefresh(ILogger? log)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var session = MachineInventory.ActiveConsoleSessionId();
            if (session <= 0) return;
            var user = MachineInventory.SessionUserName(session);
            if (user.Length == 0 || FaceGate.IsGate(user)) return;
            var exe = TrackerWatchdogWorker.ResolveClientExe();
            if (exe is null) return;
            if (UserSessionProcessLauncher.TryLaunch(exe, "--wallpaper-apply", log))
                log?.LogInformation("Wallpaper: refreshing {User}'s desktop", user);
        }
        catch (Exception ex)
        {
            log?.LogDebug(ex, "Wallpaper: session refresh failed");
        }
    }

    /// <summary>The session helper wrote its answer for <paramref name="key"/> after <paramref name="since"/>.</summary>
    internal static bool ReadApplyResult(string profileDir, string key, DateTimeOffset since)
    {
        try
        {
            var path = Path.Combine(profileDir, "AppData", "Local", ServiceIdentity.DataFolderName, ApplyResultFile);
            if (!File.Exists(path)) return false;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != System.Text.Json.JsonValueKind.True) return false;
            if (!root.TryGetProperty("at", out var at) || !at.TryGetDateTimeOffset(out var when)) return false;
            if (when < since - TimeSpan.FromSeconds(2)) return false; // an older run
            var active = root.TryGetProperty("active", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.True;
            var sha = root.TryGetProperty("sha256", out var s) ? s.GetString() ?? "" : "";
            if (key == "off") return !active;
            return active && WallpaperPlan.IsHex64(sha) && key.StartsWith(sha + "|", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    // ─── status (pcStatus.wallpaper) ────────────────────────────────────────

    internal static void SetLocalOff(bool off)
    {
        lock (StatusLock) _localOff = off;
    }

    internal static void NoteDownload(string sha, string state, string error)
    {
        lock (StatusLock)
        {
            _dlSha = sha;
            _dlState = state;
            _dlError = error;
        }
    }

    internal static void NoteDownloadDone() => NoteDownload("", "", "");

    /// <summary>The worker's view of the console desktop refresh (pending launch / gave up).</summary>
    internal static void SetRefreshState(bool pending, string? error)
    {
        lock (StatusLock)
        {
            _refreshPending = pending;
            _refreshError = error;
        }
    }

    /// <summary>{sha256, state: off|downloading|applying|applied|removing|failed|disabled_local, accounts: "a/t", error}.</summary>
    internal static Dictionary<string, object?> StatusForWeb()
    {
        if (!OperatingSystem.IsWindows()) return Status("", "off", "", "");
        var d = _desired;
        bool localOff, passDone, refreshPending;
        string dlSha, dlState, dlError;
        int applied, total;
        string? hiveError, refreshError;
        lock (StatusLock)
        {
            localOff = _localOff;
            passDone = _passDone;
            refreshPending = _refreshPending;
            dlSha = _dlSha;
            dlState = _dlState;
            dlError = _dlError;
            applied = _accountsApplied;
            total = _accountsTotal;
            hiveError = _hiveError;
            refreshError = _refreshError;
        }
        if (localOff) return Status("", "disabled_local", "", "");
        // A new picture on its way (the old one stays until it is verified).
        if (dlState.Length > 0 && !(d.Active && string.Equals(d.Sha256, dlSha, StringComparison.Ordinal)))
            return Status(dlSha, dlState, "", dlError);
        if (!d.Active)
            return _entries > 0 ? Status("", "removing", "", hiveError ?? "") : Status("", "off", "", "");
        if (!IsReady(d)) return Status(d.Sha256, dlState.Length > 0 ? dlState : "downloading", "", dlError);
        var accounts = passDone && total > 0 ? $"{applied}/{total}" : "";
        if (refreshError != null) return Status(d.Sha256, "failed", accounts, refreshError);
        if (!passDone || applied < total || refreshPending) return Status(d.Sha256, "applying", accounts, hiveError ?? "");
        return Status(d.Sha256, "applied", accounts, "");
    }

    private static Dictionary<string, object?> Status(string sha, string state, string accounts, string error) => new()
    {
        ["sha256"] = sha,
        ["state"] = state,
        ["accounts"] = accounts,
        ["error"] = error,
    };

    private static void SetPassStatus(int applied, int total, List<string> errors)
    {
        lock (StatusLock)
        {
            _accountsApplied = applied;
            _accountsTotal = total;
            _hiveError = errors.FirstOrDefault();
        }
    }

    private static (int Applied, int Total) CountAccounts(WallpaperDesired d)
    {
        var applied = 0;
        foreach (var (sid, _) in _profiles)
        {
            if (_marker.Hives.TryGetValue(sid, out var e) && e.Error is null
                && string.Equals(e.Sha256, d.Sha256, StringComparison.Ordinal)
                && string.Equals(e.Style, d.Style, StringComparison.Ordinal))
                applied++;
        }
        return (applied, _profiles.Count);
    }

    private static string Summary(WallpaperDesired d, int applied, int total, List<string> errors) =>
        $"{(applied >= total ? "applied" : "applying")} {WallpaperPlan.Short(d.Sha256)} ({d.Style}) on {applied}/{total} account(s)"
        + (errors.Count > 0 ? " — " + errors[0] : "");

    // ─── one hive ───────────────────────────────────────────────────────────

    /// <summary>
    /// Applies <paramref name="items"/> to one hive. First every prior value and every key we are about
    /// to create is recorded (and saved) — then only the values that differ are written. A hive that
    /// already holds this picture + style is in "re-assert" mode: drift is reported, and the Control
    /// Panel wallpaper may read empty / the transcode cache without being rewritten.
    /// </summary>
    private static int ApplyHiveKey(RegistryKey root, string markerKey, IReadOnlyList<RegItem> items, WallpaperDesired d,
        string? transcodedPath, string label, List<string> errors, ref bool markerChanged, out bool drift)
    {
        drift = false;
        if (!_marker.Hives.TryGetValue(markerKey, out var entry))
        {
            entry = new HiveEntry();
            _marker.Hives[markerKey] = entry;
            markerChanged = true;
        }
        var upToDate = !WallpaperPlan.NeedsHiveLoad(entry, d);

        // 1. Read + remember (saved before anything changes, so a crash never loses a prior value).
        var currents = new object?[items.Count];
        var recorded = false;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            object? current = null;
            var kind = RegistryValueKind.Unknown;
            try
            {
                using var key = root.OpenSubKey(item.SubKey);
                if (key is null)
                {
                    foreach (var level in WallpaperPlan.MissingKeyLevels(item.SubKey, p => KeyExists(root, p)))
                    {
                        if (entry.CreatedKeys.Contains(level, StringComparer.OrdinalIgnoreCase)) continue;
                        entry.CreatedKeys.Add(level);
                        recorded = true;
                    }
                }
                else
                {
                    current = key.GetValue(item.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (current != null) kind = key.GetValueKind(item.Name);
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{label}: cannot read {item.Name} ({ex.GetType().Name})");
            }
            currents[i] = current;

            var mv = entry.Items.FirstOrDefault(x =>
                string.Equals(x.SubKey, item.SubKey, StringComparison.OrdinalIgnoreCase)
                && string.Equals(x.Name, item.Name, StringComparison.OrdinalIgnoreCase));
            if (mv is null)
            {
                var (prior, priorKind) = WallpaperPlan.PriorFor(item, current, kind, Root);
                mv = new MarkerValue { SubKey = item.SubKey, Name = item.Name, Prior = prior, PriorKind = priorKind };
                entry.Items.Add(mv);
                recorded = true;
            }
            var oursKind = item.Kind.ToString();
            if (mv.Ours != item.Data || mv.OursKind != oursKind)
            {
                mv.Ours = item.Data;
                mv.OursKind = oursKind;
                recorded = true;
            }
        }
        if (recorded)
        {
            markerChanged = true;
            SaveMarkerCore(errors);
        }

        // 2. Write what is not in sync.
        var written = 0;
        var failed = false;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var inSync = upToDate
                ? WallpaperPlan.InSync(item, currents[i], transcodedPath)
                : WallpaperPlan.Equal(item, currents[i]);
            if (inSync) continue;
            try
            {
                using var key = root.CreateSubKey(item.SubKey, writable: true);
                key.SetValue(item.Name, WallpaperPlan.ItemValue(item), item.Kind);
                written++;
                if (upToDate) drift = true;
            }
            catch (Exception ex)
            {
                failed = true;
                errors.Add($"{label}: cannot write {item.Name} ({ex.GetType().Name})");
            }
        }

        if (failed)
        {
            if (entry.Error is null) markerChanged = true;
            entry.Error = $"{label}: some values could not be written";
        }
        else if (entry.Error != null
                 || !string.Equals(entry.Sha256, d.Sha256, StringComparison.Ordinal)
                 || !string.Equals(entry.Style, d.Style, StringComparison.Ordinal))
        {
            entry.Sha256 = d.Sha256;
            entry.Style = d.Style;
            entry.Error = null;
            markerChanged = true;
        }
        return written;
    }

    /// <summary>
    /// Undoes the values that still hold our data: the account's desktop picture goes to the Windows
    /// default (<see cref="WallpaperPlan.DefaultAfterRemoval"/>), everything else gets its recorded
    /// prior back (or is deleted). Removes empty keys we created.
    /// </summary>
    private static bool RestoreHive(RegistryKey root, HiveEntry entry, string? transcodedPath, string label, List<string> errors)
    {
        var ok = true;
        var windowsDefault = WindowsDefaultWallpaper();
        foreach (var mv in entry.Items)
        {
            try
            {
                using var key = root.OpenSubKey(mv.SubKey, writable: true);
                if (key is null) continue; // key gone → value gone
                var current = key.GetValue(mv.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                var action = WallpaperPlan.PlanRestore(mv, current, Root, transcodedPath);
                if (action != WallpaperPlan.RestoreAction.Skip
                    && WallpaperPlan.DefaultAfterRemoval(mv, windowsDefault) is { } def)
                {
                    key.SetValue(mv.Name, def.Value, def.Kind);
                    continue;
                }
                switch (action)
                {
                    case WallpaperPlan.RestoreAction.DeleteValue:
                        key.DeleteValue(mv.Name, throwOnMissingValue: false);
                        break;
                    case WallpaperPlan.RestoreAction.WritePrior:
                        if (WallpaperPlan.PriorValue(mv) is { } prior)
                        {
                            var value = prior.Value;
                            if (value is string own && WallpaperPlan.IsDesktopWallpaperMarker(mv))
                                value = WallpaperPlan.RestoreWallpaperPath(own, transcodedPath, TranscodedSource(root), Root,
                                    WindowsDefaultWallpaper());
                            key.SetValue(mv.Name, value, prior.Kind);
                        }
                        else
                        {
                            key.DeleteValue(mv.Name, throwOnMissingValue: false);
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                ok = false;
                errors.Add($"{label}: cannot restore {mv.Name} ({ex.GetType().Name})");
            }
        }
        foreach (var path in entry.CreatedKeys.OrderByDescending(p => p.Count(c => c == '\\')))
        {
            try
            {
                using (var key = root.OpenSubKey(path))
                {
                    if (key is null || key.ValueCount > 0 || key.SubKeyCount > 0) continue;
                }
                root.DeleteSubKey(path, throwOnMissingSubKey: false);
            }
            catch { /* an empty key left behind is harmless */ }
        }
        return ok;
    }

    /// <summary>Source of the hive's TranscodedWallpaper copy (null when unknown).</summary>
    private static string? TranscodedSource(RegistryKey root)
    {
        try
        {
            using var key = root.OpenSubKey(WallpaperPlan.DesktopKey);
            return WallpaperPlan.ParseTranscodedSource(key?.GetValue("TranscodedImageCache") as byte[]);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>%WINDIR%\Web\Wallpaper\Windows\img0.jpg when present.</summary>
    private static string? WindowsDefaultWallpaper()
    {
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "Web", "Wallpaper", "Windows", "img0.jpg");
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    private static int MountAndApply(string markerKey, string ntuserPath, IReadOnlyList<RegItem> items, WallpaperDesired d,
        string? transcodedPath, string label, List<string> errors, ref bool markerChanged, ILogger log)
    {
        using var hive = MountedHive.Mount(MountPrefix + markerKey, ntuserPath, log);
        if (hive.Root is null)
        {
            var why = $"{label}: {hive.Error} — will retry";
            errors.Add(why);
            if (!_marker.Hives.TryGetValue(markerKey, out var e))
            {
                e = new HiveEntry();
                _marker.Hives[markerKey] = e;
            }
            if (e.Error != why)
            {
                e.Error = why;
                markerChanged = true;
            }
            return 0;
        }
        return ApplyHiveKey(hive.Root, markerKey, items, d, transcodedPath, label, errors, ref markerChanged, out _);
    }

    private static bool MountAndRestore(string markerKey, string ntuserPath, HiveEntry entry, string? transcodedPath,
        string label, List<string> errors, ILogger log)
    {
        using var hive = MountedHive.Mount(MountPrefix + markerKey, ntuserPath, log);
        if (hive.Root is null)
        {
            errors.Add($"{label}: {hive.Error}");
            return false;
        }
        return RestoreHive(hive.Root, entry, transcodedPath, label, errors);
    }

    // ─── files ──────────────────────────────────────────────────────────────

    private static void EnsureLoaded(ILogger? log)
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(StatePath))
            {
                if (!IsTrustedFile(StatePath))
                {
                    log?.LogWarning("Wallpaper: state.json is not owned by SYSTEM/Administrators — ignored and removed");
                    TryDelete(StatePath);
                }
                else if (WallpaperPlan.ParseStateJson(File.ReadAllText(StatePath)) is { } d)
                {
                    lock (DesiredLock) _desired = d;
                }
            }
        }
        catch (Exception ex)
        {
            log?.LogWarning(ex, "Wallpaper: state.json unreadable — starting from 'off'");
        }
        try
        {
            if (File.Exists(MarkerPath))
            {
                if (!IsTrustedFile(MarkerPath))
                    log?.LogWarning("Wallpaper: marker.json is not owned by SYSTEM/Administrators — ignored");
                else
                    _marker = WallpaperPlan.DeserializeMarker(File.ReadAllText(MarkerPath));
            }
        }
        catch (Exception ex)
        {
            log?.LogWarning(ex, "Wallpaper: marker.json unreadable — previous wallpapers unknown");
        }
        _entries = _marker.Hives.Count;
    }

    private static void WriteStateFile(WallpaperDesired d)
    {
        EnsureFolderAcl();
        var json = WallpaperPlan.StateJson(d, d.Active ? ImagePath(d) : "");
        var tmp = StatePath + ".tmp";
        TryDelete(tmp); // re-create (never overwrite): the file must be ours (owner SYSTEM)
        File.WriteAllText(tmp, json);
        MoveReplace(tmp, StatePath);
    }

    /// <summary>marker.json: protected file ACL (SYSTEM + Administrators only); deleted when empty.</summary>
    private static void SaveMarkerCore(List<string> errors)
    {
        _entries = _marker.Hives.Count;
        try
        {
            if (_marker.Hives.Count == 0)
            {
                TryDelete(MarkerPath);
                return;
            }
            EnsureFolderAcl();
            var tmp = MarkerPath + ".tmp";
            TryDelete(tmp);
            File.WriteAllText(tmp, WallpaperPlan.SerializeMarker(_marker));
            try
            {
                var sec = new FileSecurity();
                sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.FullControl, AccessControlType.Allow));
                sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    FileSystemRights.FullControl, AccessControlType.Allow));
                new FileInfo(tmp).SetAccessControl(sec);
            }
            catch { /* the folder ACL already keeps users from writing it */ }
            MoveReplace(tmp, MarkerPath);
        }
        catch (Exception ex)
        {
            errors.Add("cannot save marker.json (" + ex.GetType().Name + ")");
        }
    }

    /// <summary>Pictures no hive points to any more (a just-downloaded one is kept 15 min), old temp files.</summary>
    private static void DeleteOldFiles(WallpaperDesired? keep, bool all)
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            var keepSha = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (keep is { Active: true }) keepSha.Add(keep.Sha256);
            foreach (var e in _marker.Hives.Values)
                if (e.Sha256.Length > 0) keepSha.Add(e.Sha256);
            var now = DateTime.UtcNow;
            foreach (var file in Directory.EnumerateFiles(Root))
            {
                var name = Path.GetFileName(file);
                var age = now - File.GetLastWriteTimeUtc(file);
                if (WallpaperPlan.ShaOfImageFile(name) is { } sha)
                {
                    if (!all && (keepSha.Contains(sha) || age < TimeSpan.FromMinutes(15))) continue;
                    TryDelete(file);
                    lock (HashLock) HashCache.Remove(file);
                }
                else if ((name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
                          || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                         && age > TimeSpan.FromHours(1))
                {
                    TryDelete(file);
                }
            }
        }
        catch { /* retried at the next pass */ }
    }

    private static void MoveReplace(string from, string to)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(from, to, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 3 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100); // the session helper may be reading it
            }
        }
    }

    private static bool IsTrustedFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return !fi.Attributes.HasFlag(FileAttributes.ReparsePoint) && IsTrustedOwner(OwnerOf(fi));
        }
        catch
        {
            return false;
        }
    }

    private static bool IsTrustedOwner(string? sid) => sid is "S-1-5-18" or "S-1-5-32-544";

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* ignore */ }
    }

    // ─── profiles / hives ───────────────────────────────────────────────────

    private static RegistryKey OpenHklm() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

    private static RegistryKey? OpenUserHive(string name)
    {
        try { return Registry.Users.OpenSubKey(name, writable: true); }
        catch { return null; }
    }

    private static bool IsHiveLoaded(string name)
    {
        try
        {
            using var key = Registry.Users.OpenSubKey(name);
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool KeyExists(RegistryKey root, string path)
    {
        try
        {
            using var key = root.OpenSubKey(path);
            return key != null;
        }
        catch
        {
            return true; // unreadable: treat as existing, so it is never recorded as "created by us"
        }
    }

    /// <summary>Accounts with a profile on this PC (local / domain / Entra; NTUSER.DAT present).</summary>
    private static List<(string Sid, string Dir)> Profiles()
    {
        var list = new List<(string Sid, string Dir)>();
        try
        {
            using var hklm = OpenHklm();
            using var profileList = hklm.OpenSubKey(ProfileListKey);
            if (profileList is null) return list;
            foreach (var sid in profileList.GetSubKeyNames())
            {
                if (!WallpaperPlan.IsProfileSid(sid)) continue;
                try
                {
                    using var key = profileList.OpenSubKey(sid);
                    if (key?.GetValue("ProfileImagePath") is not string raw || string.IsNullOrWhiteSpace(raw)) continue;
                    var dir = Environment.ExpandEnvironmentVariables(raw);
                    if (File.Exists(Path.Combine(dir, "NTUSER.DAT"))) list.Add((sid, dir));
                }
                catch { /* skip this profile */ }
            }
        }
        catch { /* empty list */ }
        return list;
    }

    private static string? DefaultProfileDir()
    {
        try
        {
            using var hklm = OpenHklm();
            using var key = hklm.OpenSubKey(ProfileListKey);
            var p = key?.GetValue("Default") as string;
            return string.IsNullOrWhiteSpace(p) ? null : Environment.ExpandEnvironmentVariables(p);
        }
        catch
        {
            return null;
        }
    }

    private static HashSet<string> LoadedSids()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var name in Registry.Users.GetSubKeyNames())
                if (WallpaperPlan.IsProfileSid(name)) set.Add(name);
        }
        catch { /* empty */ }
        return set;
    }

    /// <summary>"PC\user" for logs and the web; the SID when it cannot be translated.</summary>
    private static string AccountLabel(string sid)
    {
        if (Labels.TryGetValue(sid, out var label)) return label;
        try { label = new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value; }
        catch { label = sid; }
        Labels[sid] = label;
        return label;
    }

    private static void UnmountLeftoversCore(ILogger? log)
    {
        string[] names;
        try { names = Registry.Users.GetSubKeyNames(); }
        catch { return; }
        var left = names.Where(n => n.StartsWith(MountPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        if (left.Count == 0) return;
        using var privileges = PrivilegeScope.Enable();
        foreach (var name in left)
        {
            if (Unload(name, log))
                log?.LogWarning("Wallpaper: unloaded a leftover hive HKU\\{Mount}", name);
        }
    }

    /// <summary>RegUnLoadKey with retries: an open handle (5 = access denied) is usually a key the GC has not closed yet.</summary>
    private static bool Unload(string mountName, ILogger? log)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var rc = RegUnLoadKeyW(HKEY_USERS, mountName);
            if (rc == 0 || rc == ERROR_FILE_NOT_FOUND) return true;
            if (attempt == 3)
            {
                log?.LogError(
                    "Wallpaper: HKU\\{Mount} is still mounted (error {Rc}) — that account cannot sign in until it is unloaded; retried every pass",
                    mountName, rc);
                return false;
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(200);
        }
        return false;
    }

    /// <summary>A signed-out user's NTUSER.DAT mounted under HKU for the duration of one write / restore.</summary>
    internal sealed class MountedHive : IDisposable
    {
        private readonly string _name;
        private readonly ILogger? _log;
        private readonly PrivilegeScope _privileges;
        private bool _mounted;

        public RegistryKey? Root { get; private set; }
        public string Error { get; private set; } = "";

        private MountedHive(string name, ILogger? log, PrivilegeScope privileges)
        {
            _name = name;
            _log = log;
            _privileges = privileges;
        }

        public static MountedHive Mount(string mountName, string ntuserPath, ILogger? log)
        {
            var hive = new MountedHive(mountName, log, PrivilegeScope.Enable());
            if (!hive._privileges.Ok)
            {
                hive.Error = "cannot load the profile (" + hive._privileges.Error + ")";
                return hive;
            }
            var rc = RegLoadKeyW(HKEY_USERS, mountName, ntuserPath);
            if (rc != 0)
            {
                hive.Error = rc == ERROR_SHARING_VIOLATION
                    ? "profile in use (signing in?)"
                    : $"cannot load the profile (error {rc})";
                return hive;
            }
            hive._mounted = true;
            try
            {
                hive.Root = Registry.Users.OpenSubKey(mountName, writable: true);
                if (hive.Root is null) hive.Error = "profile not visible after loading";
            }
            catch (Exception ex)
            {
                hive.Error = "cannot open the profile (" + ex.GetType().Name + ")";
            }
            return hive;
        }

        public void Dispose()
        {
            Root?.Dispose();
            Root = null;
            if (_mounted)
            {
                _mounted = false;
                Unload(_name, _log); // always: a hive left mounted blocks that user's sign-in
            }
            _privileges.Dispose();
        }
    }

    /// <summary>
    /// SeBackupPrivilege + SeRestorePrivilege (RegLoadKey / RegUnLoadKey), optionally
    /// SeTakeOwnershipPrivilege (folder ACL repair); the previous state is restored on dispose.
    /// </summary>
    private sealed class PrivilegeScope : IDisposable
    {
        private IntPtr _token;
        private TOKEN_PRIVILEGES3 _previous;
        private bool _restore;

        public bool Ok { get; private set; }
        public string Error { get; private set; } = "";

        public static PrivilegeScope Enable(bool takeOwnership = false)
        {
            var scope = new PrivilegeScope();
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out scope._token))
                {
                    scope.Error = "OpenProcessToken " + Marshal.GetLastWin32Error();
                    return scope;
                }
                var owner = default(LUID);
                if (!LookupPrivilegeValueW(null, "SeBackupPrivilege", out var backup)
                    || !LookupPrivilegeValueW(null, "SeRestorePrivilege", out var restore)
                    || (takeOwnership && !LookupPrivilegeValueW(null, "SeTakeOwnershipPrivilege", out owner)))
                {
                    scope.Error = "LookupPrivilegeValue " + Marshal.GetLastWin32Error();
                    return scope;
                }
                var wanted = new TOKEN_PRIVILEGES3
                {
                    PrivilegeCount = takeOwnership ? 3u : 2u,
                    P0 = new LUID_AND_ATTRIBUTES { Luid = backup, Attributes = SE_PRIVILEGE_ENABLED },
                    P1 = new LUID_AND_ATTRIBUTES { Luid = restore, Attributes = SE_PRIVILEGE_ENABLED },
                    P2 = new LUID_AND_ATTRIBUTES { Luid = owner, Attributes = takeOwnership ? SE_PRIVILEGE_ENABLED : 0 },
                };
                if (!AdjustTokenPrivileges(scope._token, false, ref wanted, Marshal.SizeOf<TOKEN_PRIVILEGES3>(),
                        out scope._previous, out _))
                {
                    scope.Error = "AdjustTokenPrivileges " + Marshal.GetLastWin32Error();
                    return scope;
                }
                var err = Marshal.GetLastWin32Error();
                scope._restore = scope._previous.PrivilegeCount > 0;
                if (err == ERROR_NOT_ALL_ASSIGNED)
                {
                    scope.Error = "backup/restore privilege not held by the service";
                    return scope;
                }
                scope.Ok = true;
            }
            catch (Exception ex)
            {
                scope.Error = ex.GetType().Name;
            }
            return scope;
        }

        public void Dispose()
        {
            if (_token == IntPtr.Zero) return;
            try
            {
                if (_restore) AdjustTokenPrivilegesRestore(_token, false, ref _previous, 0, IntPtr.Zero, IntPtr.Zero);
            }
            catch { /* ignore */ }
            CloseHandle(_token);
            _token = IntPtr.Zero;
        }
    }

    // ─── P/Invoke ───────────────────────────────────────────────────────────

    private static readonly IntPtr HKEY_USERS = new(unchecked((int)0x80000003));
    private const int ERROR_FILE_NOT_FOUND = 2;
    private const int ERROR_SHARING_VIOLATION = 32;
    private const int ERROR_NOT_ALL_ASSIGNED = 1300;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID_AND_ATTRIBUTES
    {
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES3
    {
        public uint PrivilegeCount;
        public LUID_AND_ATTRIBUTES P0;
        public LUID_AND_ATTRIBUTES P1;
        public LUID_AND_ATTRIBUTES P2;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegLoadKeyW(IntPtr hKey, string lpSubKey, string lpFile);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegUnLoadKeyW(IntPtr hKey, string lpSubKey);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValueW(string? systemName, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES3 newState,
        int bufferLength, out TOKEN_PRIVILEGES3 previousState, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true, EntryPoint = "AdjustTokenPrivileges")]
    private static extern bool AdjustTokenPrivilegesRestore(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES3 newState,
        int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
