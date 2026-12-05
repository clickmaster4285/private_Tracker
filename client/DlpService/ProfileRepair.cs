using Microsoft.Win32;

namespace AlphaAITracker.Service;

/// <summary>
/// Windows keeps each account's profile folder in ProfileList\&lt;SID&gt;. When that folder is gone
/// (deleted by hand) or cannot be loaded, Windows renames the entry to "&lt;SID&gt;.bak" and signs the
/// account in with a TEMPORARY profile (C:\Users\TEMP.*) — every time, and whatever is written
/// there is lost at sign-out. This fixes the entries of an account that is NOT signed in, the same
/// way an administrator would: restore a ".bak" whose folder still exists, otherwise remove the
/// broken entries so the next sign-in creates a fresh profile. Profile folders are never deleted.
/// </summary>
internal static class ProfileRepair
{
    private const string ProfileListKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

    /// <summary>ProfileList State bit set while an account uses a temporary profile.</summary>
    internal const int StateTemporary = 0x0800;

    internal sealed record Entry(string Path, int State, bool DirExists);

    internal enum RepairStep { RestoreBackup, RemoveBackup, RemoveMain }

    /// <summary>A C:\Users\TEMP or C:\Users\TEMP.&lt;anything&gt; folder.</summary>
    internal static bool IsTempPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var leaf = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
        return leaf.Equals("TEMP", StringComparison.OrdinalIgnoreCase)
               || leaf.StartsWith("TEMP.", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsBroken(Entry e) => IsTempPath(e.Path) || (e.State & StateTemporary) != 0 || !e.DirExists;

    /// <summary>Pure: what to do with the main and ".bak" entries of one signed-out account.</summary>
    internal static List<RepairStep> Plan(Entry? main, Entry? bak)
    {
        var actions = new List<RepairStep>();
        var mainBroken = main != null && IsBroken(main);
        if (bak != null)
        {
            var bakUsable = bak.DirExists && !IsTempPath(bak.Path);
            if (bakUsable && (main == null || mainBroken))
            {
                actions.Add(RepairStep.RestoreBackup); // replaces the broken main entry
                return actions;
            }
            if (!bakUsable) actions.Add(RepairStep.RemoveBackup);
        }
        if (mainBroken) actions.Add(RepairStep.RemoveMain);
        return actions;
    }

    /// <summary>The account is signed in right now with a temporary profile (or Windows flags it so).</summary>
    internal static bool IsTemporary(string sid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var list = Registry.LocalMachine.OpenSubKey(ProfileListKey);
            if (list == null) return false;
            var main = Read(list, sid);
            return (main != null && (IsTempPath(main.Path) || (main.State & StateTemporary) != 0))
                   || list.OpenSubKey(sid + ".bak") is { } bak && Dispose(bak);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Safe while the account is signed in with a temporary profile: drop a ".bak" entry whose
    /// folder no longer exists. Windows removes the temporary entry itself at sign-out, so the
    /// next sign-in finds no entry and creates a fresh profile (instead of "backup → folder
    /// missing → temporary" again). Returns the removed folder path, or null.
    /// </summary>
    internal static string? RemoveDeadBackup(string sid)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var list = Registry.LocalMachine.OpenSubKey(ProfileListKey, writable: true);
            if (list == null) return null;
            var bak = Read(list, sid + ".bak");
            if (bak == null || (bak.DirExists && !IsTempPath(bak.Path))) return null;
            list.DeleteSubKeyTree(sid + ".bak", throwOnMissingSubKey: false);
            return bak.Path;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Repair one account that is not signed in. Returns what was done (for the log).</summary>
    internal static List<string> Repair(string sid)
    {
        var done = new List<string>();
        if (!OperatingSystem.IsWindows()) return done;
        try
        {
            // Hive still loaded (signing in / out right now): leave it alone this time.
            using (var loaded = Registry.Users.OpenSubKey(sid))
                if (loaded != null) return done;

            using var list = Registry.LocalMachine.OpenSubKey(ProfileListKey, writable: true);
            if (list == null) return done;
            var main = Read(list, sid);
            var bak = Read(list, sid + ".bak");
            foreach (var action in Plan(main, bak))
            {
                switch (action)
                {
                    case RepairStep.RestoreBackup:
                        if (main != null) list.DeleteSubKeyTree(sid, throwOnMissingSubKey: false);
                        CopyValues(list, sid + ".bak", sid);
                        list.DeleteSubKeyTree(sid + ".bak", throwOnMissingSubKey: false);
                        done.Add($"restored its backed-up profile entry ({bak!.Path})");
                        break;
                    case RepairStep.RemoveBackup:
                        list.DeleteSubKeyTree(sid + ".bak", throwOnMissingSubKey: false);
                        done.Add($"removed the backup entry of a missing profile folder ({bak!.Path})");
                        break;
                    case RepairStep.RemoveMain:
                        list.DeleteSubKeyTree(sid, throwOnMissingSubKey: false);
                        done.Add($"removed the entry of a missing / temporary profile ({main!.Path}) — a fresh profile is created at the next sign-in");
                        break;
                }
            }
        }
        catch
        {
            // best effort: retried on the next pass
        }
        return done;
    }

    private static Entry? Read(RegistryKey list, string name)
    {
        using var k = list.OpenSubKey(name);
        if (k == null) return null;
        var path = Environment.ExpandEnvironmentVariables(k.GetValue("ProfileImagePath") as string ?? "");
        var state = k.GetValue("State") is int s ? s : 0;
        bool exists;
        try { exists = path.Length > 0 && Directory.Exists(path); }
        catch { exists = false; }
        return new Entry(path, state, exists);
    }

    private static void CopyValues(RegistryKey list, string from, string to)
    {
        using var src = list.OpenSubKey(from) ?? throw new InvalidOperationException("backup entry vanished");
        using var dst = list.CreateSubKey(to, writable: true);
        foreach (var name in src.GetValueNames())
        {
            if (name.Equals("State", StringComparison.OrdinalIgnoreCase))
            {
                dst.SetValue(name, 0, RegistryValueKind.DWord); // clear "temporary" / "backup" flags
                continue;
            }
            dst.SetValue(name, src.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)!, src.GetValueKind(name));
        }
    }

    private static bool Dispose(RegistryKey k)
    {
        k.Dispose();
        return true;
    }
}
