using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace AlphaAITracker.Service;

/// <summary>
/// Per-PC certificate (device identity). The PC keeps an ECDSA P-256 key in the Windows machine key
/// store — in the TPM when the PC has one, otherwise the software key store — marked non-exportable,
/// so it never leaves the PC. The server's Alpha Device CA certifies that key once
/// (<c>POST /machines/self/enroll-cert</c>), and from then on every machine-token request is signed
/// with it (<see cref="MachineRequestSigningHandler"/>); the server checks the signature against the
/// PC's certificate (server DEVICE_CERT_MODE monitor / enforce). A copied machine token or install
/// key is then useless on another device.
///
/// The key survives a tracker reinstall on purpose: a reinstalled PC proves it is the same seat when
/// it registers again. New hardware / a wiped disk needs the certificate revoked on the PCs page.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class DeviceCertificate
{
    private const string KeyName = "AlphaAITracker-DeviceIdentity";
    private const string SigVersion = "alpha-device-v1";
    internal const string TimeHeader = "X-Device-Time";
    internal const string SigHeader = "X-Device-Sig";

    private static readonly object Gate = new();
    private static ECDsaCng? _signer;
    private static DateTime _nextOpenTryUtc = DateTime.MinValue;

    internal static string Provider { get; private set; } = "";

    internal static string CertPath => Path.Combine(DeviceCredentialStore.DefaultDir, "device-cert.pem");

    /// <summary>The exact bytes the server verifies (server/internal/handlers/device_cert_verify.go).</summary>
    internal static byte[] Payload(string method, string pathAndQuery, string ts) =>
        Encoding.UTF8.GetBytes(SigVersion + "\n" + method.ToUpperInvariant() + "\n" + pathAndQuery + "\n" + ts);

    /// <summary>Adds X-Device-Time / X-Device-Sig when this PC has its key. Never throws.</summary>
    internal static void TrySign(HttpRequestMessage req)
    {
        if (!OperatingSystem.IsWindows() || req.RequestUri is null || !req.RequestUri.IsAbsoluteUri) return;
        try
        {
            var signer = OpenExisting();
            if (signer is null) return;
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            byte[] sig;
            lock (Gate)
                sig = signer.SignData(Payload(req.Method.Method, req.RequestUri.PathAndQuery, ts),
                    HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            req.Headers.Remove(TimeHeader);
            req.Headers.Remove(SigHeader);
            req.Headers.TryAddWithoutValidation(TimeHeader, ts);
            req.Headers.TryAddWithoutValidation(SigHeader, Convert.ToBase64String(sig));
        }
        catch
        {
            // TPM busy / key damaged: send unsigned (the server's mode decides) and re-open later.
            lock (Gate) { _signer?.Dispose(); _signer = null; _nextOpenTryUtc = DateTime.UtcNow.AddMinutes(1); }
        }
    }

    /// <summary>The existing key, or null when the PC has not created one yet (no creation here).</summary>
    private static ECDsaCng? OpenExisting()
    {
        lock (Gate)
        {
            if (_signer is not null) return _signer;
            if (DateTime.UtcNow < _nextOpenTryUtc) return null;
            _nextOpenTryUtc = DateTime.UtcNow.AddMinutes(1);
            foreach (var p in Providers())
            {
                try
                {
                    if (!CngKey.Exists(KeyName, p, CngKeyOpenOptions.MachineKey)) continue;
                    _signer = new ECDsaCng(CngKey.Open(KeyName, p, CngKeyOpenOptions.MachineKey));
                    Provider = p == CngProvider.MicrosoftPlatformCryptoProvider ? "tpm" : "software";
                    return _signer;
                }
                catch { /* provider unavailable: try the next */ }
            }
            return null;
        }
    }

    /// <summary>The key, created now if missing (TPM first, then the software key store).</summary>
    internal static ECDsaCng OpenOrCreate(ILogger log)
    {
        lock (Gate) { _nextOpenTryUtc = DateTime.MinValue; }
        if (OpenExisting() is { } existing) return existing;
        Exception? last = null;
        foreach (var p in Providers())
        {
            try
            {
                var key = CngKey.Create(CngAlgorithm.ECDsaP256, KeyName, new CngKeyCreationParameters
                {
                    Provider = p,
                    KeyCreationOptions = CngKeyCreationOptions.MachineKey,
                    ExportPolicy = CngExportPolicies.None,
                    KeyUsage = CngKeyUsages.Signing,
                });
                var signer = new ECDsaCng(key);
                // Prove the key signs before trusting it (some TPMs create but refuse ECDSA).
                signer.SignData(new byte[] { 1 }, HashAlgorithmName.SHA256);
                lock (Gate) { _signer = signer; }
                Provider = p == CngProvider.MicrosoftPlatformCryptoProvider ? "tpm" : "software";
                log.LogInformation("Device identity key created in the {Provider} key store", Provider);
                return signer;
            }
            catch (Exception ex)
            {
                last = ex;
                try { if (CngKey.Exists(KeyName, p, CngKeyOpenOptions.MachineKey)) CngKey.Open(KeyName, p, CngKeyOpenOptions.MachineKey).Delete(); } catch { }
            }
        }
        throw new CryptographicException("Could not create the device identity key", last);
    }

    private static IEnumerable<CngProvider> Providers()
    {
        yield return CngProvider.MicrosoftPlatformCryptoProvider; // TPM
        yield return CngProvider.MicrosoftSoftwareKeyStorageProvider;
    }

    internal static string CreateCsrPem(ECDsa key) =>
        new CertificateRequest(new X500DistinguishedName("CN=" + Environment.MachineName), key, HashAlgorithmName.SHA256)
            .CreateSigningRequestPem();
}

/// <summary>Signs every request that authenticates as this PC ("Authorization: Machine" or the
/// install-key registration). Added to every IHttpClientFactory client and to the static clients.</summary>
internal sealed class MachineRequestSigningHandler : DelegatingHandler
{
    public MachineRequestSigningHandler() { }
    public MachineRequestSigningHandler(HttpMessageHandler inner) : base(inner) { }

    internal static HttpClient NewClient(TimeSpan timeout) =>
        new(new MachineRequestSigningHandler(new SocketsHttpHandler())) { Timeout = timeout };

    private static bool IsMachineCall(HttpRequestMessage req) =>
        string.Equals(req.Headers.Authorization?.Scheme, "Machine", StringComparison.OrdinalIgnoreCase)
        || req.Headers.Contains("X-Install-Key");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows() && IsMachineCall(request)) DeviceCertificate.TrySign(request);
        return base.SendAsync(request, ct);
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows() && IsMachineCall(request)) DeviceCertificate.TrySign(request);
        return base.Send(request, ct);
    }
}

/// <summary>Enrols the PC's key with the server's Alpha Device CA and renews it 30 days before expiry.
/// Checks 90 s after start, then every 6 hours (15 minutes after a failure).</summary>
internal sealed class DeviceCertWorker : BackgroundService
{
    private readonly DlpConfig _cfg;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<DeviceCertWorker> _log;
    private string _lastWarning = "";

    public DeviceCertWorker(DlpConfig cfg, IHttpClientFactory http, ILogger<DeviceCertWorker> log)
    {
        _cfg = cfg;
        _http = http;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { await Task.Delay(TimeSpan.FromSeconds(90), ct); } catch { return; }
        while (!ct.IsCancellationRequested)
        {
            bool ok;
            try { ok = await EnsureAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { ok = false; Warn("Device certificate check failed: " + ex.Message); }
            try { await Task.Delay(ok ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(15), ct); } catch { return; }
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task<bool> EnsureAsync(CancellationToken ct)
    {
        if (MachineAccountWorker.CurrentMachineAuth(_cfg) is not { } auth) return false; // not registered yet
        var client = _http.CreateClient("dlp");

        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{auth.ServerUrl}/api/v1/machines/self/device-cert"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
            using var resp = await client.SendAsync(req, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return true; // server without certificates
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                var r = doc.RootElement;
                var enrolled = r.TryGetProperty("enrolled", out var e) && e.ValueKind == JsonValueKind.True;
                var check = r.TryGetProperty("check", out var c) ? c.GetString() ?? "" : "";
                var notAfter = r.TryGetProperty("notAfter", out var n) && n.TryGetDateTimeOffset(out var na) ? na : DateTimeOffset.MinValue;
                if (enrolled && check == "ok" && notAfter > DateTimeOffset.UtcNow.AddDays(30)) return true;
                if (enrolled && check != "ok" && check != "unsigned" && notAfter > DateTimeOffset.UtcNow.AddDays(30))
                {
                    // Certificate on the server does not match the key here (key lost / disk replaced).
                    Warn($"The server holds a certificate for this PC that this PC cannot sign for ({check}). An administrator must revoke it on the PCs page so the PC can enrol again.");
                    return false;
                }
            }
        }

        var key = DeviceCertificate.OpenOrCreate(_log);
        var csr = DeviceCertificate.CreateCsrPem(key);
        using var enrol = new HttpRequestMessage(HttpMethod.Post, $"{auth.ServerUrl}/api/v1/machines/self/enroll-cert")
        {
            Content = JsonContent.Create(new { csr }),
        };
        enrol.Headers.Authorization = new AuthenticationHeaderValue("Machine", auth.Token);
        using var er = await client.SendAsync(enrol, ct);
        var body = await er.Content.ReadAsStringAsync(ct);
        if (!er.IsSuccessStatusCode)
        {
            Warn($"Device certificate enrolment refused ({(int)er.StatusCode}): {body}");
            return false;
        }
        using (var doc = JsonDocument.Parse(body))
        {
            var pem = doc.RootElement.TryGetProperty("certificate", out var p) ? p.GetString() ?? "" : "";
            var serial = doc.RootElement.TryGetProperty("serial", out var s) ? s.GetString() ?? "" : "";
            try { File.WriteAllText(DeviceCertificate.CertPath, pem); } catch { /* informational copy only */ }
            _log.LogInformation("Device certificate issued (serial {Serial}, key in the {Provider} key store)", serial, DeviceCertificate.Provider);
        }
        _lastWarning = "";
        return true;
    }

    private void Warn(string msg)
    {
        if (msg == _lastWarning) return; // once per distinct problem, not every 15 minutes
        _lastWarning = msg;
        _log.LogWarning("{Msg}", msg);
    }
}
