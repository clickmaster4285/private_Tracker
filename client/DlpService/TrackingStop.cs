using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace AlphaAITracker.Service;

/// <summary>
/// Web "Remove restrictions" for ONE employee on THIS PC (server <c>machine_assignments.tracking_stopped*</c>,
/// migration 103). Every <c>/machines/self/sync</c> carries the full list (<c>accounts[].trackingStopped</c>,
/// already evaluated by the server); <see cref="Update"/> replaces ours and keeps a copy in
/// <c>dlp\tracking_stop.json</c> (written only here: SYSTEM-owned, protected ACL) so a restart or a server
/// outage keeps it. An entry whose <c>stoppedUntil</c> has passed is not in force — checked here on the PC,
/// so a timed removal also ends while the PC is offline.
/// <para><see cref="Active"/> = the user at the PC's screen is a stopped employee → every blocker pauses with
/// reason <c>tracking_stopped</c>, exactly like an administrator at the screen (<see cref="AdminConsole"/>).
/// Logon hours use <see cref="IsStoppedAccount"/> (that account, any session). The tracker asks over the pipe
/// (op <c>GetTrackingStop</c>, answered for the caller's OWN account from its process token) — never from the
/// file: standard users can create files in the dlp folder.</para>
/// <para>Fail closed: nothing loaded, a file this service did not write, or any error → nobody is
/// unrestricted.</para>
/// </summary>
internal static class TrackingStop
{
    internal sealed record StoppedAccount(
        string EmployeeId,
        string WindowsUser,
        string WindowsSid,
        DateTimeOffset? StoppedAt,
        string StoppedBy,
        DateTimeOffset? StoppedUntil);

    internal const string FileName = "tracking_stop.json";
    internal static string FilePath => Path.Combine(DlpDataPaths.DlpRoot, FileName);

    private static readonly object Gate = new();
    private static IReadOnlyList<StoppedAccount> _accounts = Array.Empty<StoppedAccount>();
    private static volatile bool _active;
    private static volatile string _who = "";

    /// <summary>The user at the PC's screen is a stopped employee (last <see cref="Refresh"/>).</summary>
    internal static bool Active => _active;

    internal static string Who => _who;

    /// <summary>The list as the server last sent it (an entry whose time ended stays until the next sync).</summary>
    internal static IReadOnlyList<StoppedAccount> Accounts { get { lock (Gate) return _accounts; } }

    /// <summary>Entries in force right now.</summary>
    internal static IReadOnlyList<StoppedAccount> InForce() => InForce(Accounts, DateTimeOffset.UtcNow);

    internal static IReadOnlyList<StoppedAccount> InForce(IReadOnlyList<StoppedAccount> list, DateTimeOffset now) =>
        list.Where(a => IsInForce(a, now)).ToList();

    /// <summary>No end time (until an admin re-adds the restrictions) or an end still in the future.</summary>
    internal static bool IsInForce(StoppedAccount a, DateTimeOffset now) =>
        a.StoppedUntil is not { } until || until > now;

    /// <summary>pcStatus <c>trackingStopped</c>: employee ids whose removal this PC applies right now (sorted).</summary>
    internal static List<string> InForceEmployeeIds(IReadOnlyList<StoppedAccount> list, DateTimeOffset now) =>
        InForce(list, now)
            .Select(a => a.EmployeeId)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Server list from a sync (replaces ours). True when the LIST changed (then persisted). Does not
    /// recompute <see cref="Active"/>: <see cref="AdminConsoleWatcher"/> does (it keeps its own last reason, so
    /// no change notification is swallowed).
    /// </summary>
    internal static bool Update(IEnumerable<StoppedAccount> list)
    {
        var next = Normalize(list);
        bool changed;
        lock (Gate)
        {
            changed = !_accounts.SequenceEqual(next);
            if (changed) _accounts = next;
        }
        // Rewrite also when the file is missing or was not written by us (a planted copy is replaced).
        if (changed || !IsTrusted(FilePath)) Save(next);
        return changed;
    }

    /// <summary>Re-match the console user captured by <see cref="AdminConsole.Refresh"/>. True when Active changed.</summary>
    internal static bool Refresh()
    {
        bool active;
        string who;
        try
        {
            var console = AdminConsole.Console;
            var hit = Match(InForce(), console.Sid, console.Who);
            active = hit != null;
            who = hit == null ? "" : $"{console.Who} ({hit.EmployeeId})";
        }
        catch
        {
            active = false; // unknown → restrictions stay on
            who = "";
        }
        var changed = active != _active;
        _active = active;
        _who = who;
        return changed;
    }

    /// <summary>That Windows account (any session) is a stopped employee right now.</summary>
    internal static bool IsStoppedAccount(string? sid, string? user)
    {
        try { return Find(sid, user) != null; }
        catch { return false; }
    }

    /// <summary>The in-force entry for that account, or null.</summary>
    internal static StoppedAccount? Find(string? sid, string? user) =>
        Match(InForce(), sid, user, Environment.MachineName);

    internal static StoppedAccount? Match(IReadOnlyList<StoppedAccount> list, string? sid, string? user) =>
        Match(list, sid, user, Environment.MachineName);

    /// <summary>Pipe caller (SID from its process token). The account name is looked up only when an entry
    /// has no SID (name fallback).</summary>
    internal static StoppedAccount? FindForSid(string sid)
    {
        try
        {
            var list = InForce();
            if (list.Count == 0) return null;
            var name = list.Any(a => a.WindowsSid.Length == 0) ? AccountName(sid) : "";
            return Match(list, sid, name, Environment.MachineName);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>"PC\user" for a SID ("" when it cannot be resolved).</summary>
    internal static string AccountName(string sid)
    {
        if (!OperatingSystem.IsWindows()) return "";
        try { return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value; }
        catch { return ""; }
    }

    /// <summary>
    /// Pure (unit-tested). An entry with a SID matches ONLY that SID (a different SID with the same name is
    /// another account → no match). The account name is the fallback only for an entry without a SID, and
    /// only for a LOCAL account ("name", ".\name" or "THISPC\name" — never another domain's account).
    /// </summary>
    internal static StoppedAccount? Match(IReadOnlyList<StoppedAccount> list, string? sid, string? user, string machineName)
    {
        var callerSid = (sid ?? "").Trim();
        var callerName = LocalName(user, machineName);
        foreach (var a in list)
        {
            var entrySid = (a.WindowsSid ?? "").Trim();
            if (entrySid.Length > 0)
            {
                if (callerSid.Length > 0 && string.Equals(entrySid, callerSid, StringComparison.OrdinalIgnoreCase))
                    return a;
                continue;
            }
            var entryName = LocalName(a.WindowsUser, machineName);
            if (callerName.Length > 0 && entryName.Length > 0
                && string.Equals(entryName, callerName, StringComparison.OrdinalIgnoreCase))
                return a;
        }
        return null;
    }

    /// <summary>"ali", ".\ali" or "THISPC\ali" → "ali"; an account of another domain ("CORP\ali") → "".</summary>
    internal static string LocalName(string? user, string machineName)
    {
        var u = (user ?? "").Trim();
        var slash = u.LastIndexOf('\\');
        if (slash < 0) return u;
        var domain = u[..slash].Trim();
        if (domain.Length > 0 && domain != "."
            && !string.Equals(domain, machineName, StringComparison.OrdinalIgnoreCase))
            return "";
        return u[(slash + 1)..].Trim();
    }

    /// <summary>
    /// Service start: the last list this service saved (survives restarts and outages). Only a file owned by
    /// SYSTEM / Administrators is used; anything else was planted by a user → deleted, nobody unrestricted.
    /// </summary>
    internal static void LoadFromDisk()
    {
        if (!OperatingSystem.IsWindows()) return;
        var list = LoadFrom(FilePath, IsTrusted);
        lock (Gate) _accounts = list;
    }

    /// <summary>Testable core of <see cref="LoadFromDisk"/>. Any error → empty list (fail closed).</summary>
    internal static IReadOnlyList<StoppedAccount> LoadFrom(string path, Func<string, bool> trusted)
    {
        try
        {
            if (!File.Exists(path)) return Array.Empty<StoppedAccount>();
            if (!trusted(path))
            {
                try { File.Delete(path); } catch { /* best effort; ignored anyway */ }
                return Array.Empty<StoppedAccount>();
            }
            return Parse(File.ReadAllText(path));
        }
        catch
        {
            return Array.Empty<StoppedAccount>();
        }
    }

    /// <summary>File exists, is not a link, and is owned by SYSTEM or BUILTIN\Administrators.</summary>
    internal static bool IsTrusted(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || (fi.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            var owner = fi.GetAccessControl().GetOwner(typeof(SecurityIdentifier))?.Value;
            return owner is "S-1-5-18" or "S-1-5-32-544";
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Pure: <c>{version, updatedAt, accounts:[{employeeId, windowsUser, windowsSid, stoppedAt, stoppedBy, stoppedUntil}]}</c>.
    /// An entry whose stoppedUntil cannot be read is dropped (fail closed).</summary>
    internal static IReadOnlyList<StoppedAccount> Parse(string json)
    {
        var list = new List<StoppedAccount>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("accounts", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var e in arr.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            if (!TryTime(e, "stoppedUntil", out var until)) continue;
            TryTime(e, "stoppedAt", out var at);
            list.Add(new StoppedAccount(Str(e, "employeeId"), Str(e, "windowsUser"), Str(e, "windowsSid"),
                at, Str(e, "stoppedBy"), until));
        }
        return Normalize(list);
    }

    internal static string Serialize(IReadOnlyList<StoppedAccount> list, DateTimeOffset updatedAt) =>
        JsonSerializer.Serialize(new
        {
            version = 1,
            updatedAt,
            accounts = list.Select(a => new
            {
                employeeId = a.EmployeeId,
                windowsUser = a.WindowsUser,
                windowsSid = a.WindowsSid,
                stoppedAt = a.StoppedAt,
                stoppedBy = a.StoppedBy,
                stoppedUntil = a.StoppedUntil,
            }),
        });

    /// <summary>Server / file time: RFC3339 or null. False = present but unreadable.</summary>
    internal static bool TryParseTime(string? text, out DateTimeOffset? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (DateTimeOffset.TryParse(text.Trim(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
        {
            value = t;
            return true;
        }
        return false;
    }

    private static List<StoppedAccount> Normalize(IEnumerable<StoppedAccount> list) =>
        list.Select(a => a with
            {
                EmployeeId = (a.EmployeeId ?? "").Trim(),
                WindowsUser = (a.WindowsUser ?? "").Trim(),
                WindowsSid = (a.WindowsSid ?? "").Trim(),
                StoppedBy = (a.StoppedBy ?? "").Trim(),
            })
            .Where(a => a.WindowsUser.Length > 0 || a.WindowsSid.Length > 0)
            .OrderBy(a => a.EmployeeId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.WindowsUser, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static bool TryTime(JsonElement e, string name, out DateTimeOffset? value)
    {
        value = null;
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return true;
        return v.ValueKind == JsonValueKind.String && TryParseTime(v.GetString(), out value);
    }

    /// <summary>Atomic replace of a fresh, SYSTEM-owned file (never edited in place: a planted file's owner
    /// must never become ours). In-memory state stays authoritative when writing fails.</summary>
    private static void Save(IReadOnlyList<StoppedAccount> list)
    {
        if (!OperatingSystem.IsWindows()) return;
        string? tmp = null;
        try
        {
            Directory.CreateDirectory(DlpDataPaths.DlpRoot);
            tmp = Path.Combine(DlpDataPaths.DlpRoot, $"{FileName}.{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var w = new StreamWriter(fs))
                w.Write(Serialize(list, DateTimeOffset.UtcNow));
            Protect(tmp);
            File.Move(tmp, FilePath, overwrite: true);
            tmp = null;
        }
        catch { /* the next sync retries */ }
        finally
        {
            if (tmp != null) { try { File.Delete(tmp); } catch { /* ignore */ } }
        }
    }

    /// <summary>SYSTEM owner; SYSTEM + Administrators only (the tracker asks over the pipe, it never reads this).</summary>
    private static void Protect(string path)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var sec = new FileSecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        sec.SetOwner(system);
        sec.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(sec);
    }
}

/// <summary>
/// One place for "restrictions are paused for the person at the screen". Every pause check uses this, so
/// an administrator at the screen and an employee whose restrictions were removed on the web behave the
/// same. <c>admin_console</c> wins over <c>tracking_stopped</c>.
/// </summary>
internal static class ConsolePause
{
    /// <summary>"admin_console" | "tracking_stopped" | null (enforce normally).</summary>
    internal static string? Reason => ReasonOf(AdminConsole.Active, TrackingStop.Active);

    internal static bool Active => AdminConsole.Active || TrackingStop.Active;

    internal static string Who => AdminConsole.Active ? AdminConsole.Who : TrackingStop.Who;

    /// <summary>Pure precedence rule (unit-tested).</summary>
    internal static string? ReasonOf(bool adminConsole, bool trackingStopped) =>
        adminConsole ? "admin_console" : trackingStopped ? "tracking_stopped" : null;

    /// <summary>States that are an intended OFF (not a failure) for EnforceStatus / audit dedup.</summary>
    internal static bool IsIntentionalOff(string? state) =>
        state is "disabled_local" or "lockdown_off" or "admin_console" or "tracking_stopped";
}
