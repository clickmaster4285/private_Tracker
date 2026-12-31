using System.Media;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace AlphaAITracker.Service;

/// <summary>
/// Local speaker siren for unusual activity while the PC is offline from the management server.
/// Plays a generated looping tone and forces the default endpoint unmuted / loud. Best-effort from
/// LocalSystem (Session 0 audio reaches the speakers on most office PCs).
/// </summary>
internal static class TamperSiren
{
    private static readonly object Gate = new();
    private static CancellationTokenSource? _cts;
    private static Task? _loop;
    private static DateTimeOffset _until;

    /// <summary>Start (or extend) the siren for at least <paramref name="seconds"/> seconds.</summary>
    internal static void Sound(ILogger? log = null, int seconds = 45)
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (Gate)
        {
            var until = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(seconds, 10, 300));
            if (until > _until) _until = until;
            if (_loop is { IsCompleted: false }) return;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loop = Task.Run(() => Run(log, ct), ct);
        }
    }

    internal static void Stop()
    {
        lock (Gate)
        {
            _until = DateTimeOffset.MinValue;
            try { _cts?.Cancel(); } catch { /* ignore */ }
            _cts = null;
            _loop = null;
        }
        Unmark();
    }

    /// <summary>
    /// "The siren is sounding" file, refreshed every ~3 s while it plays. The tracker and the lock
    /// screens accept the Ctrl+Shift+F11 shortcut while it is fresh. It opens a box only: stopping needs
    /// a Windows administrator's password (<see cref="SirenStop"/>), so a planted file does nothing.
    /// </summary>
    internal static string MarkerPath => Path.Combine(DlpDataPaths.DlpRoot, "siren.on");

    private static void Mark()
    {
        try { File.WriteAllText(MarkerPath, DateTimeOffset.UtcNow.ToString("O")); } catch { /* button only */ }
    }

    private static void Unmark()
    {
        try { File.Delete(MarkerPath); } catch { /* goes stale by itself */ }
    }

    private static void Run(ILogger? log, CancellationToken ct)
    {
        try
        {
            ForceLoud();
            using var player = new SoundPlayer(BuildSirenWav());
            player.Load();
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < _until)
            {
                ForceLoud();
                Mark();
                try { player.PlaySync(); }
                catch (Exception ex)
                {
                    log?.LogDebug(ex, "Tamper siren PlaySync failed — falling back to Beep");
                    try
                    {
                        Console.Beep(880, 400);
                        Console.Beep(660, 400);
                    }
                    catch { /* no console audio */ }
                }
            }
        }
        catch (Exception ex)
        {
            log?.LogWarning(ex, "Tamper siren failed");
        }
        finally
        {
            Unmark();
            lock (Gate)
            {
                if (_loop?.IsCompleted != false) { _loop = null; _cts = null; }
            }
        }
    }

    /// <summary>
    /// Mono 16-bit PCM: continuous police "wail" (smooth rise/fall like a cruiser siren).
    /// </summary>
    private static MemoryStream BuildSirenWav()
    {
        const int sampleRate = 44100;
        const short channels = 1;
        const short bits = 16;
        // One full up+down cycle ≈ 3.2 s (real police wail tempo).
        const double cycleSec = 3.2;
        const double durationSec = cycleSec;
        var n = (int)(sampleRate * durationSec);
        var samples = new short[n];
        const double vol = 0.97;
        const double loHz = 600;
        const double hiHz = 1600;
        double phase = 0;
        for (var i = 0; i < n; i++)
        {
            var u = (double)i / n; // 0..1 over one cycle
            // Cosine ease: smooth police wail (not a triangle / not stepped hi-lo).
            var sweep = 0.5 - 0.5 * Math.Cos(u * Math.PI * 2); // 0→1→0
            var hz = loHz + (hiHz - loHz) * sweep;
            phase += 2 * Math.PI * hz / sampleRate;
            while (phase > Math.PI * 2) phase -= Math.PI * 2;

            // Horn-like: strong fundamental + 2nd/3rd partials (electronic police siren).
            var s =
                Math.Sin(phase) * 0.62 +
                Math.Sin(phase * 2) * 0.25 +
                Math.Sin(phase * 3) * 0.13;
            s *= vol;
            if (s > 1.0) s = 1.0;
            if (s < -1.0) s = -1.0;
            samples[i] = (short)(s * short.MaxValue);
        }

        var dataBytes = samples.Length * (bits / 8);
        var msOut = new MemoryStream(44 + dataBytes);
        using (var w = new BinaryWriter(msOut, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            w.Write(36 + dataBytes);
            w.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
            w.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
            w.Write(16);
            w.Write((short)1); // PCM
            w.Write(channels);
            w.Write(sampleRate);
            w.Write(sampleRate * channels * bits / 8);
            w.Write((short)(channels * bits / 8));
            w.Write(bits);
            w.Write(System.Text.Encoding.ASCII.GetBytes("data"));
            w.Write(dataBytes);
            foreach (var s in samples) w.Write(s);
        }
        msOut.Position = 0;
        return msOut;
    }

    private static void ForceLoud()
    {
        try
        {
            if (GetDefaultAudioEndpoint(out var ep) != 0 || ep == IntPtr.Zero) return;
            try
            {
                var vol = (IAudioEndpointVolume)Marshal.GetObjectForIUnknown(ep);
                vol.SetMute(false, Guid.Empty);
                vol.SetMasterVolumeLevelScalar(1.0f, Guid.Empty);
            }
            finally { Marshal.Release(ep); }
        }
        catch { /* best effort */ }
    }

    private static int GetDefaultAudioEndpoint(out IntPtr endpoint)
    {
        endpoint = IntPtr.Zero;
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            return enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out endpoint);
        }
        catch
        {
            return -1;
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int NotImpl1();
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IntPtr ppEndpoint);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int NotImpl1();
        int NotImpl2();
        int NotImpl3();
        int NotImpl4();
        int NotImpl5();
        int NotImpl6();
        int NotImpl7();
        int NotImpl8();
        int NotImpl9();
        int NotImpl10();
        int NotImpl11();
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, Guid pguidEventContext);
        int NotImpl13();
        int NotImpl14();
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, Guid pguidEventContext);
    }
}
