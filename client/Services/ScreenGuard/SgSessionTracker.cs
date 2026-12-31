using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace client.Services.ScreenGuard;

/// <summary>One ScreenGuard event (events.jsonl row / server upload).</summary>
public sealed class SgEvent
{
    public string Id { get; init; } = Guid.NewGuid().ToString();
    public string SessionId { get; init; } = "";
    public string Event { get; init; } = "";
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public string PersonId { get; init; } = "";
    public double? FrontS { get; init; }
    public double PresentTotalS { get; init; }
    public double AbsentTotalS { get; init; }
    public double? CaptureProb { get; init; }
    /// <summary>The full Python-compatible event object (timestamp, event, …payload).</summary>
    public JsonObject Payload { get; init; } = new();
    /// <summary>Annotated JPEG for CAPTURE_ALERT (null for the other events).</summary>
    public byte[]? SnapshotJpeg { get; set; }
    /// <summary>The same picture WITHOUT the detection drawings (evidence copy), when available.</summary>
    public byte[]? CleanJpeg { get; set; }
}

/// <summary>
/// Port of SessionTracker: PRESENT / ABSENT segments, events.jsonl, alerts_log.csv,
/// session_segments.csv and session_summary.json inside one session folder.
/// </summary>
public sealed class SgSessionTracker
{
    private readonly double _absentGraceS;
    private readonly Action<SgEvent>? _onEvent;
    private readonly string _eventsPath;
    private readonly List<Dictionary<string, object>> _segments = new();
    private readonly List<Dictionary<string, object>> _alerts = new();
    private double? _lastSeenMono;
    private string _segStartIso;
    private double _segDurS;

    public SgSessionTracker(string sessionDir, string sessionId, double absentGraceS, Action<SgEvent>? onEvent)
    {
        SessionDir = sessionDir;
        SessionId = sessionId;
        AlertsDir = Path.Combine(sessionDir, "alerts");
        ClipsDir = Path.Combine(sessionDir, "clips");
        Directory.CreateDirectory(AlertsDir);
        Directory.CreateDirectory(ClipsDir);
        _eventsPath = Path.Combine(sessionDir, "events.jsonl");
        _absentGraceS = absentGraceS;
        _onEvent = onEvent;
        StartedIso = NowIso();
        _segStartIso = StartedIso;
        Emit("SESSION_START", new JsonObject { ["session_dir"] = sessionDir, ["session_id"] = sessionId });
    }

    public string SessionDir { get; }
    public string SessionId { get; }
    public string AlertsDir { get; }
    public string ClipsDir { get; }
    public string StartedIso { get; }
    public string State { get; private set; } = "ABSENT";
    public string? ActivePid { get; private set; }
    public double PresentTotalS { get; private set; }
    public double AbsentTotalS { get; private set; }
    public double StreakS { get; private set; }
    public int AlertCount => _alerts.Count;
    /// <summary>Detection diagnostics attached to every event (set by the engine).</summary>
    public Func<JsonObject>? StatsProvider { get; set; }

    private static string NowIso() => DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    private SgEvent Emit(string type, JsonObject payload, string personId = "", double? frontS = null,
        double? prob = null, byte[]? snapshot = null)
    {
        var ev = new JsonObject { ["timestamp"] = NowIso(), ["event"] = type };
        foreach (var kv in payload) ev[kv.Key] = kv.Value?.DeepClone();
        try { if (StatsProvider?.Invoke() is { } stats) ev["stats"] = stats; } catch { /* diagnostics only */ }
        try
        {
            File.AppendAllText(_eventsPath, ev.ToJsonString() + "\n", Encoding.UTF8);
        }
        catch
        {
            // A locked / full disk must never stop monitoring.
        }

        var sgEvent = new SgEvent
        {
            SessionId = SessionId,
            Event = type,
            PersonId = personId,
            FrontS = frontS,
            PresentTotalS = Math.Round(PresentTotalS, 2),
            AbsentTotalS = Math.Round(AbsentTotalS, 2),
            CaptureProb = prob,
            Payload = ev,
            SnapshotJpeg = snapshot,
            CleanJpeg = snapshot is { Length: > 0 } ? EncodeClean() : null,
        };
        _onEvent?.Invoke(sgEvent);
        return sgEvent;
    }

    /// <summary>
    /// The engine's frame being analysed right now, before any drawing (set by SgEngine.ProcessFrame
    /// around its alert checks, null otherwise). Not owned here.
    /// </summary>
    internal OpenCvSharp.Mat? CleanFrame { get; set; }

    private byte[]? EncodeClean()
    {
        try
        {
            var f = CleanFrame;
            if (f is null || f.IsDisposed || f.Empty()) return null;
            OpenCvSharp.Cv2.ImEncode(".jpg", f, out var jpeg,
                new OpenCvSharp.ImageEncodingParam(OpenCvSharp.ImwriteFlags.JpegQuality, 92));
            return jpeg;
        }
        catch { return null; } // the alert still goes out with its annotated picture
    }

    private void CloseSegment(string nowIso)
    {
        if (_segDurS > 0.0)
        {
            _segments.Add(new Dictionary<string, object>
            {
                ["state"] = State,
                ["person_id"] = ActivePid ?? "NONE",
                ["start_time"] = _segStartIso,
                ["end_time"] = nowIso,
                ["duration_s"] = Math.Round(_segDurS, 2),
                ["duration_hms"] = SgGeometry.FmtHms(_segDurS),
            });
        }
        _segStartIso = nowIso;
        _segDurS = 0.0;
    }

    public void Update(TrackedFace? primary, double dtS, double nowMono)
    {
        var nowIso = NowIso();
        if (primary is not null)
        {
            var pid = primary.Pid;
            _lastSeenMono = nowMono;
            if (State != "PRESENT" || ActivePid != pid)
            {
                var wasAbsent = State == "ABSENT" && _segments.Count > 0;
                CloseSegment(nowIso);
                State = "PRESENT";
                ActivePid = pid;
                StreakS = 0.0;
                var front = Math.Round(primary.FrontS, 2);
                Emit(wasAbsent ? "PERSON_RETURN" : "PERSON_ENTER",
                    new JsonObject { ["person_id"] = pid, ["front_s"] = front }, pid, front);
            }
            PresentTotalS += dtS;
            StreakS += dtS;
            _segDurS += dtS;
            return;
        }

        var missS = _lastSeenMono is { } last ? nowMono - last : 1e9;
        if (State == "PRESENT" && missS < _absentGraceS)
        {
            PresentTotalS += dtS;
            StreakS += dtS;
            _segDurS += dtS;
            return;
        }

        if (State != "ABSENT")
        {
            var prevPid = ActivePid;
            CloseSegment(nowIso);
            State = "ABSENT";
            ActivePid = null;
            StreakS = 0.0;
            Emit("PERSON_ABSENT", new JsonObject { ["person_id"] = prevPid ?? "NONE" }, prevPid ?? "NONE");
        }
        AbsentTotalS += dtS;
        StreakS += dtS;
        _segDurS += dtS;
    }

    public void LogAlert(string pid, double frontS, double prob, string? snapshotName, string? clipName, byte[]? snapshotJpeg)
    {
        var row = new Dictionary<string, object>
        {
            ["timestamp"] = NowIso(),
            ["alert_type"] = "PHONE_CAPTURE",
            ["person_id"] = string.IsNullOrEmpty(pid) ? "UNKNOWN" : pid,
            ["person_front_s"] = Math.Round(frontS, 2),
            ["person_front_hms"] = SgGeometry.FmtHms(frontS),
            ["absent_total_s"] = Math.Round(AbsentTotalS, 2),
            ["capture_prob"] = Math.Round(prob, 4),
            ["snapshot_file"] = snapshotName ?? "",
            ["clip_file"] = clipName ?? "",
        };
        _alerts.Add(row);
        var payload = new JsonObject();
        foreach (var kv in row)
            payload[kv.Key] = kv.Value is double d ? JsonValue.Create(d) : JsonValue.Create(kv.Value.ToString());
        Emit("CAPTURE_ALERT", payload, (string)row["person_id"], Math.Round(frontS, 2), Math.Round(prob, 4), snapshotJpeg);
    }

    /// <summary>
    /// v3.1 WRISTWATCH_ALERT / EARBUDS_ALERT (alert only, no lock). Payload: conf (max), count, boxes
    /// [[x1,y1,x2,y2,conf],…] + person fields; the annotated picture rides as the snapshot.
    /// </summary>
    public void LogGadgetAlert(string eventType, string kind, IReadOnlyList<ScoredBox> items, string pid, double frontS,
        byte[]? snapshotJpeg, bool saveSnapshot = true)
    {
        var person = string.IsNullOrEmpty(pid) ? "UNKNOWN" : pid;
        var conf = items.Count == 0 ? 0.0 : items.Max(b => (double)b.Conf);
        string? snapName = null;
        if (saveSnapshot && snapshotJpeg is { Length: > 0 })
        {
            snapName = $"alert_{kind}_{person}_front{SgGeometry.FmtHms(frontS)}_{DateTime.Now:HHmmss}_s{conf:0.00}.jpg";
            try { File.WriteAllBytes(Path.Combine(AlertsDir, string.Concat(snapName.Split(Path.GetInvalidFileNameChars()))), snapshotJpeg); }
            catch { /* disk full / locked — the event still goes out */ }
        }
        _alerts.Add(new Dictionary<string, object>
        {
            ["timestamp"] = NowIso(),
            ["alert_type"] = eventType == "WRISTWATCH_ALERT" ? "WRISTWATCH" : "EARBUDS",
            ["person_id"] = person,
            ["person_front_s"] = Math.Round(frontS, 2),
            ["person_front_hms"] = SgGeometry.FmtHms(frontS),
            ["absent_total_s"] = Math.Round(AbsentTotalS, 2),
            ["capture_prob"] = Math.Round(conf, 4),
            ["snapshot_file"] = snapName ?? "",
            ["clip_file"] = "",
        });
        var boxes = new JsonArray();
        foreach (var b in items)
            boxes.Add(new JsonArray(Math.Round(b.X1, 1), Math.Round(b.Y1, 1), Math.Round(b.X2, 1), Math.Round(b.Y2, 1), Math.Round(b.Conf, 4)));
        var payload = new JsonObject
        {
            ["kind"] = kind,
            ["conf"] = Math.Round(conf, 4),
            ["count"] = items.Count,
            ["boxes"] = boxes,
            ["person_id"] = person,
            ["person_front_s"] = Math.Round(frontS, 2),
            ["absent_total_s"] = Math.Round(AbsentTotalS, 2),
            ["snapshot_file"] = snapName ?? "",
        };
        Emit(eventType, payload, person, Math.Round(frontS, 2), null, snapshotJpeg);
    }

    /// <summary>2+ faces near the webcam, or someone who is not the employee: locks the PC like a capture.</summary>
    public void LogPersonAlert(string reason, int faceCount, string pid, double frontS, byte[]? snapshotJpeg,
        IReadOnlyDictionary<string, double>? extra = null)
    {
        var person = string.IsNullOrEmpty(pid) ? "UNKNOWN" : pid;
        var payload = new JsonObject
        {
            ["reason"] = reason,
            ["face_count"] = faceCount,
            ["person_id"] = person,
            ["person_front_s"] = Math.Round(frontS, 2),
            ["absent_total_s"] = Math.Round(AbsentTotalS, 2),
        };
        if (extra is not null)
            foreach (var kv in extra) payload[kv.Key] = Math.Round(kv.Value, 2);
        Emit("PERSON_ALERT", payload, person, Math.Round(frontS, 2), null, snapshotJpeg);
    }

    public JsonObject Finalize(IReadOnlyDictionary<string, double> perPersonFrontS, string? sessionVideoName)
    {
        var endIso = NowIso();
        CloseSegment(endIso);
        TryWriteCsv(Path.Combine(SessionDir, "session_segments.csv"), _segments);
        TryWriteCsv(Path.Combine(SessionDir, "alerts_log.csv"), _alerts);

        var perPerson = new JsonObject();
        foreach (var kv in perPersonFrontS) perPerson[kv.Key] = Math.Round(kv.Value, 2);
        var summary = new JsonObject
        {
            ["started_at"] = StartedIso,
            ["ended_at"] = endIso,
            ["present_total_s"] = Math.Round(PresentTotalS, 2),
            ["present_total_hms"] = SgGeometry.FmtHms(PresentTotalS),
            ["absent_total_s"] = Math.Round(AbsentTotalS, 2),
            ["absent_total_hms"] = SgGeometry.FmtHms(AbsentTotalS),
            ["per_person_front_s"] = perPerson,
            ["num_segments"] = _segments.Count,
            ["num_alerts"] = _alerts.Count,
            ["session_video"] = sessionVideoName,
        };
        try
        {
            File.WriteAllText(Path.Combine(SessionDir, "session_summary.json"),
                summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }
        catch { /* best-effort */ }

        double? front = perPersonFrontS.Count > 0 ? Math.Round(perPersonFrontS.Values.First(), 2) : null;
        Emit("SESSION_END", summary, perPersonFrontS.Keys.FirstOrDefault() ?? "", front);
        return summary;
    }

    private static void TryWriteCsv(string path, List<Dictionary<string, object>> rows)
    {
        if (rows.Count == 0) return;
        try
        {
            var sb = new StringBuilder();
            var keys = rows[0].Keys.ToList();
            sb.AppendLine(string.Join(",", keys));
            foreach (var r in rows)
                sb.AppendLine(string.Join(",", keys.Select(k => CsvCell(r[k]))));
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        }
        catch { /* best-effort */ }
    }

    private static string CsvCell(object v)
    {
        var s = v is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : v?.ToString() ?? "";
        return s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}
