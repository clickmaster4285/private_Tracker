using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AlphaAITracker.Service;

/// <summary>
/// Unlock a locked PC that has no network. The lock screen shows a request code; the employee reads it
/// to the administrator by phone; the web gives a 6-digit answer; the employee types it here.
/// <para>Both sides calculate from the same secret, the SHA-256 of this PC's machine token (the server
/// stores exactly that; the token file is readable by SYSTEM / administrators only). So nothing has to
/// be downloaded first, and an employee cannot work the answer out. The same arithmetic lives in
/// server/internal/handlers/machine_offline_unlock.go.</para>
/// <para>A request code lives 10 minutes and opens one lock; 5 wrong answers close the box for 5 minutes.
/// A used code is kept in <c>dlp\offline_unlock_used.json</c> and reported when the network is back.</para>
/// </summary>
internal static class OfflineUnlock
{
    internal const int MaxWrong = 5;
    internal static readonly TimeSpan LockFor = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan CodeLife = TimeSpan.FromMinutes(10);
    /// <summary>The code before the newest one still works this long (the answer was on its way by phone).</summary>
    internal static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);
    private const string Label = "alpha-offline-unlock-v1";

    // ── arithmetic (pure) ───────────────────────────────────────────────────────────────

    internal static string TokenHash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim()))).ToLowerInvariant();

    private static string Digits(string tokenHash, string purpose, string text, uint mod, int width)
    {
        var key = HMACSHA256.HashData(Encoding.ASCII.GetBytes(tokenHash.Trim().ToLowerInvariant()), Encoding.ASCII.GetBytes(Label));
        var mac = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(purpose + "|" + text));
        return (BinaryPrimitives.ReadUInt32BigEndian(mac) % mod).ToString().PadLeft(width, '0');
    }

    /// <summary>The 2 check digits after the 6 random digits of a request code.</summary>
    internal static string Check(string tokenHash, string six) => Digits(tokenHash, "req", six, 100, 2);

    /// <summary>The 6-digit answer for a full 8-digit request code.</summary>
    internal static string Answer(string tokenHash, string request) => Digits(tokenHash, "ans", request, 1_000_000, 6);

    internal static string Show(string request) => request.Length == 8 ? request[..4] + "-" + request[4..] : request;

    internal static string OnlyDigits(string s) => new(s.Where(c => c is >= '0' and <= '9').ToArray());

    // ── state ───────────────────────────────────────────────────────────────────────────

    private static readonly object Gate = new();
    private static string _code = "", _eventId = "", _prevCode = "";
    private static DateTimeOffset _createdAt, _prevUntil, _closedUntil;
    private static int _wrong;

    internal sealed record StatusResult(bool Ok, string Error, string Code, int ExpiresInSec, int WaitSec);

    /// <summary>The request code to show for this lock right now (a new one when it is 10 minutes old).</summary>
    internal static StatusResult Status(string eventId, DateTimeOffset now, string? tokenHash, Func<int, int> random)
    {
        if (string.IsNullOrEmpty(tokenHash)) return new(false, "not_registered", "", 0, 0);
        lock (Gate)
        {
            if (_code.Length == 0 || _eventId != eventId || now - _createdAt >= CodeLife)
            {
                var sameLock = _eventId == eventId && _code.Length > 0;
                _prevCode = sameLock ? _code : "";
                _prevUntil = now + Grace;
                var six = random(1_000_000).ToString().PadLeft(6, '0');
                _code = six + Check(tokenHash, six);
                _eventId = eventId;
                _createdAt = now;
            }
            var wait = now < _closedUntil ? (int)Math.Ceiling((_closedUntil - now).TotalSeconds) : 0;
            return new(true, "", Show(_code), (int)(CodeLife - (now - _createdAt)).TotalSeconds, wait);
        }
    }

    internal sealed record VerifyResult(bool Ok, string Error, string Message, string UsedCode = "");

    internal static VerifyResult Verify(string eventId, string answer, DateTimeOffset now, string? tokenHash)
    {
        if (string.IsNullOrEmpty(tokenHash)) return new(false, "not_registered", "This PC is not registered with the server yet.");
        answer = OnlyDigits(answer);
        lock (Gate)
        {
            if (now < _closedUntil)
                return new(false, "too_many", $"Too many wrong codes. Wait {Math.Ceiling((_closedUntil - now).TotalMinutes):0} minute(s).");
            if (answer.Length != 6) return new(false, "empty", "Type the 6 digits your administrator gave you.");
            if (_code.Length == 0 || _eventId != eventId)
                return new(false, "no_code", "Read the code on this screen to your administrator first.");
            var used = "";
            if (FixedEquals(answer, Answer(tokenHash, _code))) used = _code;
            else if (_prevCode.Length > 0 && now < _prevUntil && FixedEquals(answer, Answer(tokenHash, _prevCode))) used = _prevCode;
            if (used.Length == 0)
            {
                if (++_wrong >= MaxWrong)
                {
                    _wrong = 0;
                    _closedUntil = now + LockFor;
                    return new(false, "too_many", "Too many wrong codes. Wait 5 minutes.");
                }
                return new(false, "refused", "Wrong code. Check the digits with your administrator.");
            }
            _wrong = 0;
            _code = _prevCode = _eventId = ""; // one use: the next lock gets a new code
            return new(true, "", "", used);
        }
    }

    private static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));

    /// <summary>Test hook.</summary>
    internal static void Reset()
    {
        lock (Gate) { _code = _prevCode = _eventId = ""; _wrong = 0; _closedUntil = default; _createdAt = default; }
    }

    // ── service side: this PC's secret, pipe answers, report to the server ──────────────

    private static DlpConfig? _cfg;
    internal static void Configure(DlpConfig cfg) => _cfg = cfg;

    private static string? ThisPcHash()
    {
        var cfg = _cfg;
        if (cfg is null) return null;
        try { return MachineAccountWorker.CurrentMachineAuth(cfg) is { } a ? TokenHash(a.Token) : null; }
        catch { return null; }
    }

    /// <summary>Pipe "OfflineUnlock" action "status": is the server reachable, why not, and the request code.</summary>
    internal static string StatusJson(string eventId)
    {
        var net = NetworkWatchdog.FreshState();
        var s = Status(eventId, DateTimeOffset.UtcNow, ThisPcHash(), RandomNumberGenerator.GetInt32);
        return JsonSerializer.Serialize(new
        {
            ok = s.Ok, error = s.Error, online = net.Reachable, cause = NetworkDiagnosis.EmployeeText(net.Cause),
            code = s.Code, expiresInSec = s.ExpiresInSec, waitSec = s.WaitSec,
        });
    }

    /// <summary>Pipe "OfflineUnlock" action "verify": check the answer; on yes remember it for the server.</summary>
    internal static string VerifyJson(string eventId, string answer, ILogger log)
    {
        var now = DateTimeOffset.UtcNow;
        var r = Verify(eventId, answer, now, ThisPcHash());
        if (r.Ok)
        {
            log.LogWarning("ScreenGuard lock {Event} opened with a phone code (no network)", eventId);
            SaveUsed(new Used(r.UsedCode, eventId, now));
        }
        else if (r.Error is "refused" or "too_many")
            log.LogWarning("Offline unlock: wrong code typed on the lock screen ({Error})", r.Error);
        return JsonSerializer.Serialize(new { ok = r.Ok, error = r.Error, message = r.Message });
    }

    internal sealed record Used(string RequestCode, string EventId, DateTimeOffset UsedAt);

    private static readonly object FileGate = new();
    private static string UsedPath => Path.Combine(_cfg?.DataDir ?? "", "offline_unlock_used.json");

    private static List<Used> LoadUsed()
    {
        try
        {
            return File.Exists(UsedPath) ? JsonSerializer.Deserialize<List<Used>>(File.ReadAllText(UsedPath)) ?? new() : new();
        }
        catch { return new(); }
    }

    private static void SaveUsed(Used u)
    {
        if (_cfg is null) return;
        lock (FileGate)
        {
            try
            {
                var all = LoadUsed();
                all.Add(u);
                File.WriteAllText(UsedPath, JsonSerializer.Serialize(all));
            }
            catch { /* the unlock itself already happened; the service log has it */ }
        }
    }

    private static readonly HttpClient Http = MachineRequestSigningHandler.NewClient(TimeSpan.FromSeconds(15));

    /// <summary>Network is back: tell the server which codes were used, with the real time. Kept until accepted.</summary>
    internal static async Task FlushUsedAsync(CancellationToken ct)
    {
        var cfg = _cfg;
        if (cfg is null || !File.Exists(UsedPath)) return;
        if (MachineAccountWorker.CurrentMachineAuth(cfg) is not { } auth) return;
        List<Used> all;
        lock (FileGate) all = LoadUsed();
        var left = new List<Used>();
        foreach (var u in all)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/offline-unlock-used");
                req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
                req.Content = JsonContent.Create(new { requestCode = u.RequestCode, eventId = u.EventId, usedAt = u.UsedAt });
                using var resp = await Http.SendAsync(req, ct);
                // 404 / 405 = an older server without this route: keep it for after the server update.
                if (!resp.IsSuccessStatusCode && ((int)resp.StatusCode >= 500 || (int)resp.StatusCode is 404 or 405 or 401)) left.Add(u);
            }
            catch { left.Add(u); }
        }
        lock (FileGate)
        {
            try
            {
                // Codes used while this ran stay in the file.
                var now = LoadUsed().Where(x => !all.Contains(x)).Concat(left).ToList();
                if (now.Count == 0) File.Delete(UsedPath);
                else File.WriteAllText(UsedPath, JsonSerializer.Serialize(now));
            }
            catch { /* next round */ }
        }
    }
}
