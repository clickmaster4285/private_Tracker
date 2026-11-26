using System.Text.Json;
using System.Text.Json.Serialization;

namespace AlphaAITracker.Service;

/// <summary>
/// Camera attendance internet gate (machine-wide). While <see cref="Closed"/> the network
/// lockdown is applied in server-only mode: the PC can reach the API server (plus DHCP /
/// protective DNS) and nothing else — not even allowlisted web hosts — until a CCTV camera
/// recognises the employee in the current shift.
/// <para>
/// Fail-closed: the state is persisted (<c>dlp\camera_gate.json</c>) so a restart while
/// offline keeps the last answer, and an unknown state (first boot, no answer yet) is closed.
/// An open gate closes by itself when the shift window it was granted for ends.
/// </para>
/// </summary>
internal static class CameraGateState
{
    private static readonly object Gate = new();
    private static Snapshot _current = Load();

    internal sealed record Snapshot
    {
        [JsonPropertyName("open")] public bool Open { get; init; }
        [JsonPropertyName("reason")] public string Reason { get; init; } = "unknown";
        [JsonPropertyName("employeeId")] public string EmployeeId { get; init; } = "";
        [JsonPropertyName("workDate")] public string WorkDate { get; init; } = "";
        [JsonPropertyName("windowEnd")] public DateTimeOffset? WindowEnd { get; init; }
        [JsonPropertyName("seenAt")] public DateTimeOffset? SeenAt { get; init; }
        [JsonPropertyName("cameraName")] public string CameraName { get; init; } = "";
        [JsonPropertyName("checkedAt")] public DateTimeOffset? CheckedAt { get; init; }
    }

    private static string FilePath => Path.Combine(DlpDataPaths.DlpRoot, "camera_gate.json");

    public static Snapshot Current
    {
        get
        {
            lock (Gate)
            {
                // An open gate is valid only for the shift window it was granted for.
                if (_current.Open && _current.WindowEnd is { } end && DateTimeOffset.UtcNow >= end)
                    _current = _current with { Open = false, Reason = "shift_window_ended" };
                return _current;
            }
        }
    }

    private static string _activeEmployeeId = "";

    /// <summary>
    /// Employee at the keyboard (active console session), set by <see cref="CameraGateWorker"/>.
    /// Memory only: after a service restart it is empty until the first check, so the gate is
    /// closed for those few seconds (fail-closed).
    /// </summary>
    public static string ActiveEmployeeId
    {
        get { lock (Gate) return _activeEmployeeId; }
        set { lock (Gate) _activeEmployeeId = value ?? ""; }
    }

    /// <summary>True when the PC must stay server-only (local switch on and gate not open
    /// for the employee who is at the keyboard right now).</summary>
    public static bool IsClosed(DlpConfig cfg) => cfg.CameraGate && !IsOpenFor(Current, ActiveEmployeeId);

    /// <summary>
    /// An answer only opens the gate for the employee it was granted to. A coworker's "seen"
    /// on a shared shift PC never opens the internet for the person signed in now.
    /// </summary>
    internal static bool IsOpenFor(Snapshot s, string activeEmployeeId) =>
        s.Open && activeEmployeeId.Length > 0 &&
        string.Equals(s.EmployeeId, activeEmployeeId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether network lockdown is applied. With the camera gate switch on it is ALWAYS applied:
    /// closed → server only, open → the published allowlist. Lockdown off / an admin pause no
    /// longer opens the full internet while the gate is on.
    /// </summary>
    internal static bool WantLockdown(bool cameraGateOn, bool networkLockdown, bool paused, bool bundleLockdown) =>
        cameraGateOn || (networkLockdown && !paused && bundleLockdown);

    /// <summary>Store a new answer. Returns true when open/closed changed.</summary>
    public static bool Set(Snapshot next)
    {
        bool changed;
        lock (Gate)
        {
            changed = _current.Open != next.Open ||
                      (next.Open && !string.Equals(_current.EmployeeId, next.EmployeeId, StringComparison.OrdinalIgnoreCase));
            _current = next;
            Save(next);
        }
        return changed;
    }

    private static Snapshot Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(FilePath));
                if (s is not null)
                    return s;
            }
        }
        catch
        {
            // Corrupt file → closed (fail-closed).
        }
        return new Snapshot { Open = false, Reason = "unknown" };
    }

    private static void Save(Snapshot s)
    {
        try
        {
            Directory.CreateDirectory(DlpDataPaths.DlpRoot);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(s));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            // Memory state still applies; next Set retries the write.
        }
    }
}
