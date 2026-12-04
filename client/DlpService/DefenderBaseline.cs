using System.Text.Json;

namespace AlphaAITracker.Service;

/// <summary>
/// What Microsoft Defender looked like before the antivirus guard first changed it, so removing
/// the tracker can put it back.
///
/// Why (2026-12-04): a PC uninstalled from the web kept all 16 ASR rules in Block mode, plus
/// network protection, PUA blocking and cloud block level High. The uninstall removed only the
/// exclusions, so the prevalence rule then blocked our own installer (and any other rare,
/// unsigned program) on a PC that no longer had the tracker at all.
///
/// Only the settings the guard turns ON are recorded and restored. Settings it repairs after
/// someone turned protection OFF (real-time scanning etc.) stay on: those are Windows defaults.
/// </summary>
internal static class DefenderBaseline
{
    internal static string FilePath => Path.Combine(DlpDataPaths.DlpRoot, "defender_baseline.json");

    internal sealed record Snapshot
    {
        /// <summary>The guard had already hardened this PC before the snapshot existed (older build):
        /// the real "before" is unknown, so Windows defaults are used.</summary>
        public bool Assumed { get; init; }
        public DateTimeOffset CapturedAt { get; init; }
        /// <summary>Our ASR rules that were already configured, with their action (others were absent).</summary>
        public Dictionary<string, int> AsrRules { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public int EnableControlledFolderAccess { get; init; }
        public int EnableNetworkProtection { get; init; }
        public int PUAProtection { get; init; }
        public int CloudBlockLevel { get; init; }
        public long CloudExtendedTimeout { get; init; }
        public List<string> CfaAllowedApplications { get; init; } = [];
    }

    /// <summary>Windows out-of-the-box values for the settings the guard turns on.</summary>
    internal static Snapshot WindowsDefaults(bool assumed) => new()
    {
        Assumed = assumed,
        CapturedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>
    /// Snapshot from the current preferences. When every one of our ASR rules is already at the
    /// guard's action, an older build already hardened this PC: record Windows defaults instead.
    /// </summary>
    internal static Snapshot FromPrefs(DefenderWmi.Prefs p, IReadOnlyList<string> ourAsrIds, int wantedAction)
    {
        var current = CurrentAsr(p);
        var alreadyOurs = ourAsrIds.Count > 0 &&
                          ourAsrIds.All(id => current.TryGetValue(id, out var a) && a == wantedAction);
        if (alreadyOurs) return WindowsDefaults(assumed: true);

        var rules = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ourAsrIds)
            if (current.TryGetValue(id, out var a)) rules[id] = a;
        return new Snapshot
        {
            CapturedAt = DateTimeOffset.UtcNow,
            AsrRules = rules,
            EnableControlledFolderAccess = p.EnableControlledFolderAccess,
            EnableNetworkProtection = p.EnableNetworkProtection,
            PUAProtection = p.PUAProtection,
            CloudBlockLevel = p.CloudBlockLevel,
            CloudExtendedTimeout = p.CloudExtendedTimeout,
            CfaAllowedApplications = p.CfaAllowedApplications.ToList(),
        };
    }

    /// <summary>Writes that bring Defender back to <paramref name="b"/> (only what differs).</summary>
    internal static List<DefenderPlan.Op> RestoreOps(
        DefenderWmi.Prefs p, Snapshot b, IReadOnlyList<string> ourAsrIds, IReadOnlyList<string> ourCfaApps)
    {
        var ops = new List<DefenderPlan.Op>();
        var current = CurrentAsr(p);
        var drop = new List<string>();
        foreach (var id in ourAsrIds)
        {
            var has = current.TryGetValue(id, out var act);
            if (b.AsrRules.TryGetValue(id, out var before))
            {
                if (!has || act != before)
                    ops.Add(new DefenderPlan.Op("asr_restore:" + id[..8], DefenderPlan.OpKind.AddAsrRule, id, (byte)before, true));
            }
            else if (has)
            {
                drop.Add(id);
            }
        }
        if (drop.Count > 0)
            ops.Add(new DefenderPlan.Op("asr_remove", DefenderPlan.OpKind.Remove, "AttackSurfaceReductionRules_Ids", drop.ToArray(), true));

        void Set(bool differs, string name, object value)
        {
            if (differs) ops.Add(new DefenderPlan.Op("restore:" + name, DefenderPlan.OpKind.Set, name, value, true));
        }
        Set(p.EnableControlledFolderAccess != b.EnableControlledFolderAccess, "EnableControlledFolderAccess", (byte)b.EnableControlledFolderAccess);
        Set(p.EnableNetworkProtection != b.EnableNetworkProtection, "EnableNetworkProtection", (byte)b.EnableNetworkProtection);
        Set(p.PUAProtection != b.PUAProtection, "PUAProtection", (byte)b.PUAProtection);
        Set(p.CloudBlockLevel != b.CloudBlockLevel, "CloudBlockLevel", (byte)b.CloudBlockLevel);
        Set(p.CloudExtendedTimeout != b.CloudExtendedTimeout, "CloudExtendedTimeout", (uint)Math.Max(0, b.CloudExtendedTimeout));

        // Controlled Folder Access allow entries we added (never ones that were there before).
        var before2 = new HashSet<string>(b.CfaAllowedApplications.Select(ProductAvExclusions.NormalizePath), StringComparer.OrdinalIgnoreCase);
        var ours = new HashSet<string>(ourCfaApps.Select(ProductAvExclusions.NormalizePath), StringComparer.OrdinalIgnoreCase);
        var cfaDrop = p.CfaAllowedApplications
            .Where(x => ours.Contains(ProductAvExclusions.NormalizePath(x)) && !before2.Contains(ProductAvExclusions.NormalizePath(x)))
            .ToArray();
        if (cfaDrop.Length > 0)
            ops.Add(new DefenderPlan.Op("cfa_allow_remove", DefenderPlan.OpKind.Remove, "ControlledFolderAccessAllowedApplications", cfaDrop, true));
        return ops;
    }

    private static Dictionary<string, int> CurrentAsr(DefenderWmi.Prefs p)
    {
        var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < p.AsrRuleIds.Count; i++)
            d[p.AsrRuleIds[i]] = i < p.AsrRuleActions.Count ? p.AsrRuleActions[i] : 0;
        return d;
    }

    // ── File ────────────────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Write the snapshot once (the first time the guard is about to change Defender).</summary>
    internal static void CaptureIfMissing(Func<Snapshot> build)
    {
        try
        {
            if (File.Exists(FilePath)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(build(), Json));
        }
        catch { /* best-effort: restore falls back to Windows defaults */ }
    }

    internal static Snapshot Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(FilePath)) ?? WindowsDefaults(true);
        }
        catch { /* corrupt → defaults */ }
        return WindowsDefaults(assumed: true);
    }
}
