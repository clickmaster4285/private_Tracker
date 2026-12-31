using System.Text.Json;
using System.Text.Json.Nodes;
using client.Core;

namespace client.Services.ScreenGuard;

/// <summary>
/// Tracker side of ScreenGuard in the vision host: is the host analysing for this employee right
/// now, and which of its events (<c>%ProgramData%\AlphaAITracker\vision\events</c>) are new.
/// The host writes them as SYSTEM (users can only read), so an employee cannot forge or delete them.
/// </summary>
internal static class VisionHostEvents
{
    private static string ProgramDataRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppInfo.DataFolderName);
    internal static string StatusPath => Path.Combine(ProgramDataRoot, "dlp", "vision_host.json");
    internal static string EventsDir => Path.Combine(ProgramDataRoot, "vision", "events");
    private static string DonePath => Path.Combine(ScreenGuardPaths.Root, "vision_events_done.txt");

    private static readonly object Gate = new();
    private static HashSet<string>? _done;
    private static List<string> _doneOrder = new();

    /// <summary>
    /// The vision host has the camera and runs a ScreenGuard session for <paramref name="employeeId"/>
    /// (status file fresh: written every 5 s).
    /// </summary>
    public static bool ReadyFor(string employeeId)
    {
        try
        {
            if (!File.Exists(StatusPath)) return false;
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(StatusPath) > TimeSpan.FromSeconds(20)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(StatusPath));
            var r = doc.RootElement;
            return Str(r, "State") == "running"
                   && Str(r, "SgState") == "running"
                   && string.Equals(Str(r, "SgEmployee"), employeeId, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>
    /// New events of the host for <paramref name="employeeId"/>, oldest first. Each is returned
    /// once (remembered across tracker restarts). Read only — the host prunes the folder.
    /// </summary>
    /// <param name="usbOnly">Only the service's USB_ALERT events; the host's own stay untouched.</param>
    public static List<SgEvent> TakeNew(string employeeId, bool usbOnly = false)
    {
        var list = new List<SgEvent>();
        try
        {
            if (!Directory.Exists(EventsDir)) return list;
            lock (Gate)
            {
                LoadDone();
                var changed = false;
                foreach (var f in Directory.EnumerateFiles(EventsDir, usbOnly ? "*.usb.json" : "*.json").OrderBy(p => p, StringComparer.Ordinal))
                {
                    var name = Path.GetFileNameWithoutExtension(f);
                    if (_done!.Contains(name)) continue;
                    JsonObject? doc;
                    try { doc = JsonNode.Parse(File.ReadAllText(f)) as JsonObject; }
                    catch { continue; } // being written (should not happen: written via rename)
                    if (doc == null) continue;
                    if (!string.Equals(doc["employeeId"]?.GetValue<string>(), employeeId, StringComparison.OrdinalIgnoreCase))
                    {
                        MarkDone(name); // another employee's session: never ours
                        changed = true;
                        continue;
                    }
                    var jpg = Path.ChangeExtension(f, ".jpg");
                    list.Add(new SgEvent
                    {
                        Id = doc["id"]?.GetValue<string>() ?? name,
                        SessionId = doc["sessionId"]?.GetValue<string>() ?? "",
                        Event = doc["event"]?.GetValue<string>() ?? "",
                        Timestamp = DateTimeOffset.TryParse(doc["timestamp"]?.GetValue<string>(), out var ts) ? ts : DateTimeOffset.UtcNow,
                        PersonId = doc["personId"]?.GetValue<string>() ?? "",
                        FrontS = Num(doc["frontS"]),
                        PresentTotalS = Num(doc["presentTotalS"]) ?? 0,
                        AbsentTotalS = Num(doc["absentTotalS"]) ?? 0,
                        CaptureProb = Num(doc["captureProb"]),
                        Payload = doc["payload"]?.DeepClone() as JsonObject ?? new JsonObject(),
                        SnapshotJpeg = File.Exists(jpg) ? File.ReadAllBytes(jpg) : null,
                        CleanJpeg = File.Exists(Path.ChangeExtension(f, ".clean.jpg"))
                            ? File.ReadAllBytes(Path.ChangeExtension(f, ".clean.jpg")) : null,
                    });
                    MarkDone(name);
                    changed = true;
                }
                if (changed) SaveDone();
            }
        }
        catch { /* next poll */ }
        return list;
    }

    private static double? Num(JsonNode? n)
    {
        try { return n?.GetValue<double>(); } catch { return null; }
    }

    private static void LoadDone()
    {
        if (_done != null) return;
        _done = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(DonePath))
                foreach (var l in File.ReadAllLines(DonePath))
                    if (l.Length > 0 && _done.Add(l)) _doneOrder.Add(l);
        }
        catch { /* start empty */ }
    }

    private static void MarkDone(string name)
    {
        if (_done!.Add(name)) _doneOrder.Add(name);
    }

    private static void SaveDone()
    {
        try
        {
            if (_doneOrder.Count > 2000)
            {
                _doneOrder = _doneOrder.Skip(_doneOrder.Count - 1000).ToList();
                _done = new HashSet<string>(_doneOrder, StringComparer.Ordinal);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(DonePath)!);
            File.WriteAllLines(DonePath, _doneOrder);
        }
        catch { /* ignore */ }
    }
}
