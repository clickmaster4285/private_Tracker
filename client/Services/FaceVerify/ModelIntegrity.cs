using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace client.Services.FaceVerify;

/// <summary>
/// SHA-256 checks for downloaded ONNX models. The API sends the file's hash in
/// <c>X-Content-SHA256</c> (and in the ScreenGuard manifest); a download whose content differs is
/// thrown away, and a cached copy that differs is deleted so it downloads again. A model file with
/// the right size but broken content (seen on a lab PC: "Protobuf parsing failed") can no longer stick.
/// </summary>
public static class ModelIntegrity
{
    public const string Header = "X-Content-SHA256";

    // Files already checked in this process (path → hash): each big file is hashed once per run.
    private static readonly ConcurrentDictionary<string, string> Verified = new(StringComparer.OrdinalIgnoreCase);

    public static string Sha256File(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>True when <paramref name="expected"/> is empty (old API: nothing to check) or matches the file.</summary>
    public static bool Matches(string path, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected)) return true;
        var want = expected.Trim().ToLowerInvariant();
        if (Verified.TryGetValue(path, out var known) && known == want) return true;
        var have = Sha256File(path);
        if (have != want) return false;
        Verified[path] = have;
        return true;
    }

    /// <summary>Hash already confirmed for this path in this run.</summary>
    public static bool AlreadyVerified(string path) => Verified.ContainsKey(path);

    public static void Forget(string path) => Verified.TryRemove(path, out _);

    public static string? ExpectedFrom(HttpResponseMessage resp) =>
        resp.Headers.TryGetValues(Header, out var v) ? v.FirstOrDefault() : null;
}
