using System.Runtime.InteropServices;
using SIPSorceryMedia.Abstractions;
using vpxmd;

namespace client.Services.Streaming;

/// <summary>
/// Screen-share VP8 encoder that actually honors TargetKbps.
/// Windows: SIPSorceryMedia.Encoders native <c>vpxmd.dll</c> (with ConfigDefault-then-bitrate
/// order — stock Vp8Codec wiped TargetKbps).
/// Linux: GStreamer <c>vp8enc</c> via <see cref="LinuxGstVp8Encoder"/> — the NuGet package
/// only ships Windows natives; linking system libvpx as libvpxmd.so segfaults on ABI mismatch.
/// </summary>
public sealed class ScreenVp8Encoder : IDisposable
{
    // Soft deadline in µs for speed level 0 ("good" quality, sharp text). 1 = VPX_DL_REALTIME.
    private const uint GoodDeadlineUs = 100_000;
    private const uint RealtimeDeadline = 1;
    private const int VpxEncoderAbiVersion = 23;
    private const int VpxEflagForceKf = 1;
    // Timebase is milliseconds; each frame carries its real duration, so the bitrate stays
    // correct at any frame rate and FPS changes never rebuild the encoder.
    private const int TimebaseDen = 1000;

    // libvpx VP8E_* control ids (vp8cx.h).
    private const int Vp8eSetCpuUsed = 13;
    private const int Vp8eSetStaticThreshold = 17;
    private const int Vp8eSetTokenPartitions = 18;
    private const int Vp8eSetScreenContentMode = 31;

    // The NuGet binding's VpxCodecControl drops the value argument, so call the C export.
    [DllImport("vpxmd", EntryPoint = "vpx_codec_control_", CallingConvention = CallingConvention.Cdecl)]
    private static extern int VpxCodecControlInt(IntPtr ctx, int ctrlId, int value);

    /// <summary>(deadline, cpu-used) per speed level: 0 = sharpest, 3 = lightest on the CPU.</summary>
    private static readonly (uint Deadline, int CpuUsed)[] SpeedLevels =
    {
        (GoodDeadlineUs, 3),
        (RealtimeDeadline, 6),
        (RealtimeDeadline, 10),
        (RealtimeDeadline, 14),
    };
    public const int MaxSpeedLevel = 3;

    private readonly object _gate = new();
    private readonly LinuxGstVp8Encoder? _linux;
    private VpxCodecCtx? _ctx;
    private VpxImage? _img;
    private uint _width;
    private uint _height;
    private uint _targetKbps;
    private uint _kfMaxDist;
    private uint _fps = 10;
    private uint _lagFrames = 1;
    private long _pts;
    private long _lastEncodeTick;
    private int _speedLevel;
    private int _threads = 1;
    private VpxCodecEncCfg? _cfg;
    private byte[]? _i420;
    private bool _forceKeyFrame = true;
    private bool _disposed;

    public ScreenVp8Encoder()
    {
        if (OperatingSystem.IsLinux())
            _linux = new LinuxGstVp8Encoder();
        else if (OperatingSystem.IsWindows())
            VpxNativeBootstrap.EnsureWindows();
    }

    public uint TargetKbps
    {
        get => _targetKbps;
        set
        {
            lock (_gate)
            {
                if (_targetKbps == value) return;
                _targetKbps = value;
                if (_linux is not null)
                {
                    _linux.TargetKbps = value;
                    return;
                }
                // Live reconfigure: no encoder rebuild and no forced keyframe (each rebuild
                // used to cause a size spike, i.e. another FPS dip).
                if (_ctx is not null && _cfg is not null)
                {
                    _cfg.RcTargetBitrate = Math.Max(500, value);
                    if (vpx_encoder.VpxCodecEncConfigSet(_ctx, _cfg) == VpxCodecErrT.VPX_CODEC_OK)
                        return;
                }
                DisposeNativeUnlocked();
                _forceKeyFrame = true;
            }
        }
    }

    /// <summary>Capture/encode FPS — drives libvpx timebase so TargetKbps is spent correctly.</summary>
    public uint Fps
    {
        get => _fps;
        set
        {
            lock (_gate)
            {
                var next = Math.Clamp(value, 1, 30);
                if (_fps == next) return;
                _fps = next;
                if (_linux is not null)
                    _linux.Fps = next;
                // Windows: frames carry their real duration (ms timebase) — nothing to rebuild.
            }
        }
    }

    /// <summary>Encoder threads (set before the first frame). 0 = auto: cores - 1, max 4.</summary>
    public int Threads
    {
        get => _threads;
        set
        {
            lock (_gate)
            {
                _threads = value <= 0
                    ? Math.Clamp(Environment.ProcessorCount - 1, 1, 4)
                    : Math.Clamp(value, 1, 8);
            }
        }
    }

    /// <summary>
    /// CPU workload lever for the PC-performance controller: 0 = sharpest (default) …
    /// <see cref="MaxSpeedLevel"/> = lightest. Applied live, no rebuild.
    /// </summary>
    public int SpeedLevel
    {
        get => _speedLevel;
        set
        {
            lock (_gate)
            {
                var next = Math.Clamp(value, 0, MaxSpeedLevel);
                if (_speedLevel == next) return;
                _speedLevel = next;
                if (_ctx is not null)
                    TryControl(Vp8eSetCpuUsed, SpeedLevels[_speedLevel].CpuUsed);
            }
        }
    }

    /// <summary>Max distance between keyframes (frames). Default ~1s at 10 fps.</summary>
    public uint KeyframeMaxDistance
    {
        get => _kfMaxDist;
        set
        {
            _kfMaxDist = Math.Max(1, value);
            if (_linux is not null)
                _linux.KeyframeMaxDistance = _kfMaxDist;
        }
    }

    /// <summary>libvpx GLagInFrames (altref). Changing rebuilds the encoder. Linux GStreamer path ignores lag.</summary>
    public uint LagInFrames
    {
        get => _lagFrames;
        set
        {
            lock (_gate)
            {
                var next = Math.Min(5, value);
                if (_lagFrames == next) return;
                _lagFrames = next;
                if (_linux is not null)
                    return;
                DisposeNativeUnlocked();
                _forceKeyFrame = true;
            }
        }
    }

    public void ForceKeyFrame()
    {
        _forceKeyFrame = true;
        _linux?.ForceKeyFrame();
    }

    public byte[]? EncodeBgra(int width, int height, byte[] bgra)
    {
        if (width < 2 || height < 2 || bgra.Length < width * height * 4)
            return null;

        if (_linux is not null)
            return _linux.EncodeBgra(width, height, bgra);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_ctx is null || _width != (uint)width || _height != (uint)height)
                InitEncoderUnlocked((uint)width, (uint)height);

            var i420 = BgraToI420(width, height, bgra);
            return EncodeI420Unlocked(i420);
        }
    }

    /// <summary>
    /// BT.601 limited-range BGRA → I420, rows split across cores. Replaces the library's
    /// single-threaded per-pixel converter, which cost a large share of each full-HD frame.
    /// </summary>
    private byte[] BgraToI420(int width, int height, byte[] bgra)
    {
        var ySize = width * height;
        var cw = (width + 1) / 2;
        var ch = (height + 1) / 2;
        var size = ySize + 2 * cw * ch;
        if (_i420 is null || _i420.Length != size)
            _i420 = new byte[size];
        var dst = _i420;
        var uOff = ySize;
        var vOff = ySize + cw * ch;

        Parallel.For(0, ch, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _threads) }, cy =>
        {
            var y0 = cy * 2;
            for (var dy = 0; dy < 2; dy++)
            {
                var y = y0 + dy;
                if (y >= height) break;
                var src = y * width * 4;
                var drow = y * width;
                for (var x = 0; x < width; x++)
                {
                    int b = bgra[src], g = bgra[src + 1], r = bgra[src + 2];
                    dst[drow + x] = (byte)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
                    src += 4;
                }
            }
            var y1 = Math.Min(y0 + 1, height - 1);
            for (var cx = 0; cx < cw; cx++)
            {
                var x0 = cx * 2;
                var x1 = Math.Min(x0 + 1, width - 1);
                int p00 = (y0 * width + x0) * 4, p01 = (y0 * width + x1) * 4;
                int p10 = (y1 * width + x0) * 4, p11 = (y1 * width + x1) * 4;
                var b = (bgra[p00] + bgra[p01] + bgra[p10] + bgra[p11] + 2) >> 2;
                var g = (bgra[p00 + 1] + bgra[p01 + 1] + bgra[p10 + 1] + bgra[p11 + 1] + 2) >> 2;
                var r = (bgra[p00 + 2] + bgra[p01 + 2] + bgra[p10 + 2] + bgra[p11 + 2] + 2) >> 2;
                var ci = cy * cw + cx;
                dst[uOff + ci] = (byte)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
                dst[vOff + ci] = (byte)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
            }
        });
        return dst;
    }

    private void TryControl(int id, int value)
    {
        try
        {
            if (_ctx is not null)
                VpxCodecControlInt(_ctx.__Instance, id, value);
        }
        catch
        {
            /* older vpxmd without the export: keep defaults */
        }
    }

    private void InitEncoderUnlocked(uint width, uint height)
    {
        DisposeNativeUnlocked();

        _width = width;
        _height = height;
        _pts = 0;

        try
        {
            InitEncoderNativeUnlocked(width, height);
        }
        catch (DllNotFoundException ex)
        {
            var hint = VpxNativeBootstrap.ProbeWindowsLoadError()
                       ?? "Install VC++ 2015-2022 x64 redistributable, or use a client build that ships VCRUNTIME140.dll app-local.";
            throw new InvalidOperationException(
                $"Unable to load vpxmd (VP8 encode). {hint} ({ex.Message})", ex);
        }
        catch (BadImageFormatException ex)
        {
            throw new InvalidOperationException(
                $"vpxmd.dll is the wrong architecture for this process. ({ex.Message})", ex);
        }
    }

    private void InitEncoderNativeUnlocked(uint width, uint height)
    {
        _ctx = new VpxCodecCtx();
        _img = new VpxImage();

        var cfg = new VpxCodecEncCfg();
        // MUST call default FIRST — then override bitrate/size (SIPSorcery bug did the opposite).
        var defRes = vpx_encoder.VpxCodecEncConfigDefault(vp8cx.VpxCodecVp8Cx(), cfg, 0);
        if (defRes != VpxCodecErrT.VPX_CODEC_OK)
            throw new InvalidOperationException($"VP8 ConfigDefault failed: {defRes}");

        cfg.GW = width;
        cfg.GH = height;
        // timebase 1/fps + duration 1 ⇒ libvpx budgets TargetKbps across real wall-clock fps.
        cfg.GTimebase.Num = 1;
        cfg.GTimebase.Den = TimebaseDen;
        // Several cores instead of one (the stream pinned exactly one core before).
        cfg.GThreads = (uint)Math.Max(1, _threads);
        cfg.RcTargetBitrate = Math.Max(500, _targetKbps);
        // VBR spends bits on hard frames (UI text) instead of padding CBR on static P-frames.
        cfg.RcEndUsage = VpxRcMode.VPX_VBR;
        // Altref (lag>0) helps screen compression; default 0 for live latency.
        // Tunable via ALPHA_STREAM_VP8_LAG_FRAMES.
        cfg.GLagInFrames = _lagFrames;
        cfg.GErrorResilient = 0;
        cfg.RcUndershootPct = 100;
        cfg.RcOvershootPct = 100;
        // Screen text: keep quantizer low so edges stay sharp.
        cfg.RcMinQuantizer = 2;
        cfg.RcMaxQuantizer = 36;
        cfg.KfMode = VpxKfMode.VPX_KF_AUTO;
        cfg.KfMinDist = 0;
        cfg.KfMaxDist = _kfMaxDist > 0 ? _kfMaxDist : Math.Max(1, _fps * 3);

        var initRes = vpx_encoder.VpxCodecEncInitVer(
            _ctx, vp8cx.VpxCodecVp8Cx(), cfg, 0, VpxEncoderAbiVersion);
        if (initRes != VpxCodecErrT.VPX_CODEC_OK)
            throw new InvalidOperationException(
                $"VP8 EncInit failed: {vpx_codec.VpxCodecErrToString(initRes)}");

        _cfg = cfg;
        TryControl(Vp8eSetCpuUsed, SpeedLevels[_speedLevel].CpuUsed);
        // Skip macroblocks that did not change (most of a desktop between frames).
        TryControl(Vp8eSetStaticThreshold, 100);
        // Lets the threads work on separate token partitions (2 → 4 partitions).
        TryControl(Vp8eSetTokenPartitions, 2);
        // Screen content: text / UI tuned rate control.
        TryControl(Vp8eSetScreenContentMode, 1);
        _lastEncodeTick = 0;
        _forceKeyFrame = true;
    }

    private byte[]? EncodeI420Unlocked(byte[] i420)
    {
        if (_ctx is null || _img is null)
            return null;

        // VpxImgWrap only — never VpxImgAlloc. Freeing a wrapped image with
        // VpxImgFree would release a GC-pinned managed pointer (heap corruption).
        unsafe
        {
            fixed (byte* pFrame = i420)
            {
                VpxImage.VpxImgWrap(_img, VpxImgFmt.VPX_IMG_FMT_I420, _width, _height, 1, pFrame);
                var flags = _forceKeyFrame ? VpxEflagForceKf : 0;
                // Real elapsed duration (ms timebase) — rate control spends TargetKbps over
                // wall-clock time whatever the current frame rate is.
                var now = Environment.TickCount64;
                var duration = _lastEncodeTick == 0
                    ? (uint)(1000 / Math.Max(1u, _fps))
                    : (uint)Math.Clamp(now - _lastEncodeTick, 1, 1000);
                _lastEncodeTick = now;
                var pts = _pts;
                _pts += duration;
                var encodeRes = vpx_encoder.VpxCodecEncode(
                    _ctx, _img, pts, duration, flags, SpeedLevels[_speedLevel].Deadline);
                if (encodeRes != VpxCodecErrT.VPX_CODEC_OK)
                    throw new InvalidOperationException(
                        $"VP8 encode failed: {vpx_codec.VpxCodecErrToString(encodeRes)}");

                if (_forceKeyFrame)
                    _forceKeyFrame = false;

                IntPtr iter = IntPtr.Zero;
                var pkt = vpx_encoder.VpxCodecGetCxData(_ctx, (void**)&iter);
                byte[]? encoded = null;
                while (pkt is not null)
                {
                    if (pkt.Kind == VpxCodecCxPktKind.VPX_CODEC_CX_FRAME_PKT)
                    {
                        encoded = new byte[pkt.data.Raw.Sz];
                        Marshal.Copy(pkt.data.Raw.Buf, encoded, 0, encoded.Length);
                    }
                    pkt = vpx_encoder.VpxCodecGetCxData(_ctx, (void**)&iter);
                }
                return encoded;
            }
        }
    }

    private void DisposeNativeUnlocked()
    {
        if (_img is not null)
        {
            // Image was only ever wrapped around managed buffers — do not VpxImgFree.
            _img.Dispose();
            _img = null;
        }
        if (_ctx is not null)
        {
            vpx_codec.VpxCodecDestroy(_ctx);
            _ctx.Dispose();
            _ctx = null;
        }
        _width = 0;
        _height = 0;
        _pts = 0;
        _cfg = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            DisposeNativeUnlocked();
            _linux?.Dispose();
        }
    }
}
