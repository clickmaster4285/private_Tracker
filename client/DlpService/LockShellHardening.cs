using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// Stops Windows itself from opening things over the lock screens (face lock, ScreenGuard warning,
/// Face Gate). The lock is an ordinary always-on-top window; Start, Search, Task View, the
/// notification centre and toasts live in a Windows layer ABOVE every such window, so the lock can
/// only close them after they appeared (LockGuard, every 150 ms). These Windows settings stop most
/// of them from opening at all:
///   • Windows-key shortcuts off (Explorer policy NoWinKeys);
///   • screen edge swipes off (EdgeUI AllowEdgeSwipe = 0);
///   • toast pop-ups off (PushNotifications NoToastApplicationNotification, also on the lock screen);
///   • touchpad three / four finger swipes and taps off (PrecisionTouchPad);
///   • "Let's finish setting up your PC" / welcome screens off (ScoobeSystemSettingEnabled,
///     ContentDeliveryManager 310093, CloudContent welcome experience).
///
/// Per account, in the user's own registry hive, ONLY for standard accounts (employees, the gate
/// account). Administrators are never touched; an employee whose restrictions are removed on the
/// web gets the earlier values back. Signed-out accounts are written by mounting their NTUSER.DAT
/// (once — the values then stay in the profile), so the next sign-in is already protected.
/// Explorer / notifications read these at sign-in: a change takes effect from the next sign-in.
///
/// Every value's earlier state is kept in <c>dlp\lock_shell.json</c> (trusted only when owned by
/// SYSTEM / Administrators) and put back when the account no longer wants it, DLP is switched off,
/// or the tracker is removed (RemoteUninstall step "lock_shell"). A value someone changed away
/// from ours is left as they set it.
/// </summary>
internal static class LockShellHardening
{
    internal readonly record struct Item(string Key, string Name, int Value)
    {
        public string Id => Key + "|" + Name;
    }

    internal static readonly Item[] Items =
    [
        new(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoWinKeys", 1),
        new(@"Software\Policies\Microsoft\Windows\EdgeUI", "AllowEdgeSwipe", 0),
        new(@"Software\Policies\Microsoft\Windows\CurrentVersion\PushNotifications", "NoToastApplicationNotification", 1),
        new(@"Software\Policies\Microsoft\Windows\CurrentVersion\PushNotifications", "NoToastApplicationNotificationOnLockScreen", 1),
        new(@"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad", "ThreeFingerSlideEnabled", 0),
        new(@"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad", "ThreeFingerTapEnabled", 0),
        new(@"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad", "FourFingerSlideEnabled", 0),
        new(@"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad", "FourFingerTapEnabled", 0),
        new(@"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement", "ScoobeSystemSettingEnabled", 0),
        new(@"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-310093Enabled", 0),
        new(@"Software\Policies\Microsoft\Windows\CloudContent", "DisableWindowsSpotlightWindowsWelcomeExperience", 1),
    ];

    /// <summary>Pure rule (unit-tested): this account gets the settings.</summary>
    internal static bool Want(bool dlpEnabled, bool removing, bool admin, bool paused) =>
        dlpEnabled && !removing && !admin && !paused;

    private const string ProfileListKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
    private static readonly object Gate = new();
    private static readonly TimeSpan MountRetry = TimeSpan.FromMinutes(10);
    private static readonly Dictionary<string, DateTime> NextMount = new(StringComparer.OrdinalIgnoreCase);

    // sid → (item id → earlier value; null = the value did not exist)
    private static Dictionary<string, Dictionary<string, int?>>? _marker;

    internal static string MarkerPath => Path.Combine(DlpDataPaths.DlpRoot, "lock_shell.json");
    private static string MountName(string sid) => ServiceIdentity.AppMutex + "LS-" + sid;

    /// <summary>One pass over every account on the PC. Returns (accounts written, accounts restored).</summary>
    [SupportedOSPlatform("windows")]
    internal static (int Applied, int Restored) Pass(bool dlpEnabled, bool removing, ILogger log)
    {
        lock (Gate)
        {
            var marker = LoadMarker(log);
            var dirty = false;
            int applied = 0, restored = 0;
            var profiles = Profiles();
            var loaded = LoadedSids();

            foreach (var (sid, dir) in profiles)
            {
                bool want;
                try
                {
                    want = Want(dlpEnabled, removing, LocalAdmins.IsAdminSid(sid), TrackingStop.FindForSid(sid) != null);
                }
                catch { continue; }

                marker.TryGetValue(sid, out var entries);
                if (want)
                {
                    // Signed out and already written once: nothing to do until the hive is loaded again.
                    if (!loaded.Contains(sid) && entries != null && entries.Count >= Items.Length) continue;
                    entries ??= new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
                    var n = WithHive(sid, dir, loaded, log, root => ApplyTo(root, entries));
                    if (n is null) continue;
                    if (entries.Count > 0) { marker[sid] = entries; dirty = true; }
                    if (n > 0) applied++;
                }
                else if (entries is { Count: > 0 })
                {
                    var n = WithHive(sid, dir, loaded, log, root => RestoreTo(root, entries));
                    if (n is null) continue;
                    if (entries.Count == 0) marker.Remove(sid); else marker[sid] = entries;
                    dirty = true;
                    restored++;
                }
            }

            // Accounts deleted from the PC: nothing left to restore.
            foreach (var gone in marker.Keys.Where(s => profiles.All(p => !p.Sid.Equals(s, StringComparison.OrdinalIgnoreCase))).ToList())
            {
                marker.Remove(gone);
                dirty = true;
            }
            if (dirty) SaveMarker(marker, log);
            return (applied, restored);
        }
    }

    /// <summary>Tracker removal: every account back to its earlier values.</summary>
    [SupportedOSPlatform("windows")]
    internal static string ClearAll(ILogger log)
    {
        var (_, restored) = Pass(dlpEnabled: false, removing: true, log);
        lock (Gate)
        {
            var left = LoadMarker(log).Count;
            if (left == 0) TryDelete(MarkerPath);
            return $"restored={restored} left={left}";
        }
    }

    // ── one hive ─────────────────────────────────────────────────────────────

    /// <summary>Runs <paramref name="work"/> on the account's hive (loaded, or mounted for the call). Null = hive not reachable.</summary>
    [SupportedOSPlatform("windows")]
    private static int? WithHive(string sid, string dir, HashSet<string> loaded, ILogger log, Func<RegistryKey, int> work)
    {
        try
        {
            if (loaded.Contains(sid))
            {
                using var root = Registry.Users.OpenSubKey(sid, writable: true);
                return root is null ? null : work(root);
            }
            if (NextMount.TryGetValue(sid, out var next) && DateTime.UtcNow < next) return null;
            var ntuser = Path.Combine(dir, "NTUSER.DAT");
            if (!File.Exists(ntuser)) return null;
            using var hive = WallpaperEnforcer.MountedHive.Mount(MountName(sid), ntuser, log);
            if (hive.Root is null)
            {
                NextMount[sid] = DateTime.UtcNow + MountRetry;
                log.LogDebug("Lock shell settings: {Sid} not reachable ({Error})", sid, hive.Error);
                return null;
            }
            NextMount.Remove(sid);
            return work(hive.Root);
        }
        catch (Exception ex)
        {
            NextMount[sid] = DateTime.UtcNow + MountRetry;
            log.LogDebug(ex, "Lock shell settings: {Sid} failed", sid);
            return null;
        }
    }

    private static int ApplyTo(RegistryKey root, Dictionary<string, int?> entries)
    {
        var changed = 0;
        foreach (var item in Items)
        {
            try
            {
                using var k = root.CreateSubKey(item.Key, writable: true);
                var cur = k.GetValue(item.Name);
                if (cur != null && cur is not int) continue; // someone else's non-DWORD value: leave it
                if (!entries.ContainsKey(item.Id)) entries[item.Id] = cur as int?;
                if (cur is int c && c == item.Value) continue;
                k.SetValue(item.Name, item.Value, RegistryValueKind.DWord);
                changed++;
            }
            catch { /* next item */ }
        }
        return changed;
    }

    private static int RestoreTo(RegistryKey root, Dictionary<string, int?> entries)
    {
        var changed = 0;
        foreach (var item in Items)
        {
            if (!entries.TryGetValue(item.Id, out var prior)) continue;
            try
            {
                using var k = root.OpenSubKey(item.Key, writable: true);
                if (k?.GetValue(item.Name) is int c && c == item.Value)
                {
                    if (prior is null) k.DeleteValue(item.Name, throwOnMissingValue: false);
                    else k.SetValue(item.Name, prior.Value, RegistryValueKind.DWord);
                    changed++;
                }
                entries.Remove(item.Id); // ours put back, or changed by someone since: theirs stays
            }
            catch { /* kept: retried next pass */ }
        }
        return changed;
    }

    // ── accounts ─────────────────────────────────────────────────────────────

    private static List<(string Sid, string Dir)> Profiles()
    {
        var list = new List<(string, string)>();
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var pl = hklm.OpenSubKey(ProfileListKey);
            if (pl is null) return list;
            foreach (var sid in pl.GetSubKeyNames())
            {
                if (!WallpaperPlan.IsProfileSid(sid)) continue;
                try
                {
                    using var key = pl.OpenSubKey(sid);
                    if (key?.GetValue("ProfileImagePath") is string raw && raw.Length > 0)
                        list.Add((sid, Environment.ExpandEnvironmentVariables(raw)));
                }
                catch { /* skip */ }
            }
        }
        catch { /* empty */ }
        return list;
    }

    private static HashSet<string> LoadedSids()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var n in Registry.Users.GetSubKeyNames())
                if (WallpaperPlan.IsProfileSid(n)) set.Add(n);
        }
        catch { /* empty */ }
        return set;
    }

    // ── marker file ──────────────────────────────────────────────────────────

    [SupportedOSPlatform("windows")]
    private static Dictionary<string, Dictionary<string, int?>> LoadMarker(ILogger log)
    {
        if (_marker != null) return _marker;
        _marker = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(MarkerPath)) return _marker;
            if (!IsTrusted(MarkerPath))
            {
                log.LogWarning("Lock shell settings: {Path} is not owned by SYSTEM/Administrators — ignored and removed", MarkerPath);
                TryDelete(MarkerPath);
                return _marker;
            }
            var raw = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int?>>>(File.ReadAllText(MarkerPath));
            if (raw != null)
                foreach (var (sid, e) in raw)
                    _marker[sid] = new Dictionary<string, int?>(e, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) { log.LogDebug(ex, "Lock shell settings: marker unreadable"); }
        return _marker;
    }

    [SupportedOSPlatform("windows")]
    private static void SaveMarker(Dictionary<string, Dictionary<string, int?>> marker, ILogger log)
    {
        try
        {
            if (marker.Count == 0) { TryDelete(MarkerPath); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
            if (File.Exists(MarkerPath) && !IsTrusted(MarkerPath)) TryDelete(MarkerPath);
            var tmp = MarkerPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(marker));
            File.Move(tmp, MarkerPath, overwrite: true);
        }
        catch (Exception ex) { log.LogWarning(ex, "Lock shell settings: could not save {Path}", MarkerPath); }
    }

    [SupportedOSPlatform("windows")]
    private static bool IsTrusted(string path)
    {
        try
        {
            var owner = new FileInfo(path).GetAccessControl().GetOwner(typeof(SecurityIdentifier))?.Value;
            return owner is "S-1-5-18" or "S-1-5-32-544";
        }
        catch { return false; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
    }
}

/// <summary>Runs <see cref="LockShellHardening"/> every 5 s (cheap: loaded hives only after the first pass).</summary>
internal sealed class LockShellHardeningWorker : BackgroundService
{
    private readonly DlpConfig _cfg;
    private readonly ILogger<LockShellHardeningWorker> _logger;

    public LockShellHardeningWorker(DlpConfig cfg, ILogger<LockShellHardeningWorker> logger)
    {
        _cfg = cfg;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        _logger.LogInformation("LockShellHardeningWorker running (Windows keys, edge swipes, toasts, touchpad gestures, setup screens off for standard accounts)");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var removing = RemoteUninstall.Active || TeardownGate.IsTrusted(_cfg.DataDir);
                var (applied, restored) = LockShellHardening.Pass(_cfg.Enabled, removing, _logger);
                if (applied > 0 || restored > 0)
                    _logger.LogInformation("Lock shell settings: written for {Applied} account(s), restored for {Restored}", applied, restored);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Lock shell settings pass failed");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { break; }
        }
    }
}
