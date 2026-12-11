using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using client.Configuration;
using client.Services.Streaming;

namespace client.Services;

/// <summary>One physical/virtual display the capture service can target.</summary>
public sealed class StreamMonitorInfo
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public bool IsPrimary { get; init; }
}

/// <summary>One BGRA screen frame for WebRTC encode (latest-wins channel).</summary>
public sealed class ScreenFrame
{
    public required byte[] Bgra { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public long TimestampMs { get; init; }
    public FrameBufferPool? Pool { get; init; }
    private int _released;

    /// <summary>Release or recycle resources associated with this frame.</summary>
    public void Release()
    {
        if (Pool is not null && Interlocked.Exchange(ref _released, 1) == 0)
        {
            Pool.Return(Bgra);
        }
    }
}

/// <summary>Aggregated capture time statistics across an evaluation window.</summary>
public readonly record struct CaptureStats(double AvgMs, int Count, int MaxMs);

/// <summary>
/// Captures a selected monitor to BGRA while streaming is active.
/// Windows: multi-path GDI BitBlt. Linux: xdg-desktop-portal ScreenCast + PipeWire
/// (Wayland) via an embedded python3/GStreamer probe.
/// Frames are latest-wins via a capacity-1 channel — never blocks tracker loops.
/// Encoding to VP8 is done by <see cref="LiveStreamClient"/> for WebRTC.
/// </summary>
public sealed class ScreenCaptureService : BackgroundService
{
    private readonly AppConfig _config;
    private readonly ILogger<ScreenCaptureService> _logger;
    private readonly Channel<ScreenFrame> _frames = Channel.CreateBounded<ScreenFrame>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });

    private readonly object _monitorGate = new();
    private List<StreamMonitorInfo> _monitors = new();
    private List<Rectangle> _boundsByIndex = new();
    private Rectangle _captureBounds = Rectangle.Empty;
    private int _selectedIndex = -1;

    private volatile bool _streamActive;
    private bool _loggedUnavailable;
    private MonitorEnumProc? _enumProc;
    /// <summary>Runtime max width override from adaptive degradation (0 = use config).</summary>
    private volatile int _maxWidthOverride;
    private Bitmap? _srcBitmap;
    private Bitmap? _scaledBitmap;
    private Bitmap? _splitBitmap;
    private byte[]? _bgraScratch;
    private long _framesProduced;
    private int _consecutiveCaptureFails;
    private string? _lastCaptureError;
    private LinuxScreenCapturer? _linuxCapturer;
    private readonly WebcamCaptureService? _webcam;
    private int _webcamMonitorIndex = -1;
    /// <summary>Virtual target: left = primary screen, right = webcam (one WebRTC track).</summary>
    private int _splitMonitorIndex = -1;
    /// <summary>Virtual target: webcam with the live ScreenGuard detection drawn on it.</summary>
    private int _guardMonitorIndex = -1;
    private readonly client.Services.ScreenGuard.ScreenGuardService? _screenGuard;
    private int _primaryScreenIndex;

    public ScreenCaptureService(
        AppConfig config,
        ILogger<ScreenCaptureService> logger,
        WebcamCaptureService? webcam = null,
        client.Services.ScreenGuard.ScreenGuardService? screenGuard = null)
    {
        _config = config;
        _logger = logger;
        _webcam = webcam;
        _screenGuard = screenGuard;
        StreamAvailable = OperatingSystem.IsWindows() || OperatingSystem.IsLinux();
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            RefreshMonitors();
    }

    public bool StreamAvailable { get; private set; }

    /// <summary>Total frames written to the channel since process start (diagnostics).</summary>
    public long FramesProduced => Interlocked.Read(ref _framesProduced);

    /// <summary>Last capture failure message (empty when healthy).</summary>
    public string LastCaptureError =>
        !string.IsNullOrEmpty(_lastCaptureError)
            ? _lastCaptureError
            : (_linuxCapturer?.LastError ?? "");

    public ChannelReader<ScreenFrame> Frames => _frames.Reader;

    /// <summary>
    /// One-shot still for offline screenshots — independent of live-stream
    /// <see cref="_streamActive"/>. Uses the same GDI / Linux capture path with a
    /// temporary max-width override. Returns null when capture is unavailable.
    /// </summary>
    public ScreenFrame? CaptureStill(int maxWidth)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return null;

        var prevOverride = _maxWidthOverride;
        try
        {
            var capped = Math.Clamp(maxWidth <= 0 ? _config.StreamMaxWidth : maxWidth, 320, 1920);

            if (OperatingSystem.IsWindows())
            {
                lock (_monitorGate)
                {
                    RefreshMonitorsUnlocked();
                    if (_monitors.Count == 0) return null;
                }
                // Primary monitor for periodic screenshots — passed in, so the admin's live
                // choice (Split / Cam / a screen) is never touched.
                int primary;
                lock (_monitorGate) primary = Math.Max(0, _monitors.FindIndex(m => m.IsPrimary));
                // Own display + own width: the live stream's source and size are untouched.
                return CaptureFrame(primary, capped);
            }

            // Linux: reuse a short-lived portal capturer when live stream is idle.
            _maxWidthOverride = capped;
            _linuxCapturer ??= new LinuxScreenCapturer(_config, _logger);
            lock (_monitorGate)
            {
                RefreshMonitorsUnlocked();
                var primary = _monitors.FindIndex(m => m.IsPrimary);
                if (primary >= 0) _selectedIndex = primary;
            }
            _linuxCapturer.SetSelectedMonitor(_selectedIndex);
            _linuxCapturer.SetMaxWidth(EffectiveMaxWidth);
            var startedHere = false;
            if (!_streamActive)
            {
                _linuxCapturer.Start();
                startedHere = true;
            }
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(8);
                while (DateTime.UtcNow < deadline)
                {
                    var frame = CaptureFrameLinux();
                    if (frame is not null) return frame;
                    Thread.Sleep(50);
                }
                return null;
            }
            finally
            {
                if (startedHere && !_streamActive)
                    _linuxCapturer.Stop();
            }
        }
        catch (Exception ex)
        {
            _lastCaptureError = ex.Message;
            _logger.LogDebug(ex, "CaptureStill failed");
            return null;
        }
        finally
        {
            _maxWidthOverride = prevOverride;
        }
    }

    public IReadOnlyList<StreamMonitorInfo> GetMonitors()
    {
        lock (_monitorGate)
        {
            RefreshMonitorsUnlocked();
            return _monitors.ToList();
        }
    }

    public int SelectedMonitorIndex
    {
        get { lock (_monitorGate) return _selectedIndex; }
    }

    public void SetStreamActive(bool active)
    {
        if (active && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
            RefreshMonitors();
        if (!active)
            _maxWidthOverride = 0;

        if (OperatingSystem.IsLinux())
        {
            if (active)
            {
                _linuxCapturer ??= new LinuxScreenCapturer(_config, _logger);
                _linuxCapturer.SetSelectedMonitor(_selectedIndex);
                _linuxCapturer.SetMaxWidth(EffectiveMaxWidth);
                _linuxCapturer.Start();
                StreamAvailable = true;
            }
            else
            {
                _linuxCapturer?.Stop();
            }
        }

        _streamActive = active;
    }

    /// <summary>
    /// Adaptive resolution lever (Phase 1). Pass 0 to clear and use ALPHA_STREAM_MAX_WIDTH.
    /// Values are clamped to [320, config max].
    /// </summary>
    public void SetMaxWidthOverride(int maxWidth)
    {
        if (maxWidth <= 0)
        {
            _maxWidthOverride = 0;
            return;
        }
        _maxWidthOverride = Math.Clamp(maxWidth, 320, Math.Max(320, _config.StreamMaxWidth));
        // Linux: do not restart the portal session for ABR — CaptureFrameLinux
        // downscales the latest BGRA frame when EffectiveMaxWidth shrinks.
    }

    private int _targetFps;
    private volatile int _lastCaptureMs;
    private readonly object _statsGate = new();
    private long _statsSumMs;
    private int _statsCount;
    private int _statsMaxMs;

    /// <summary>Last screen capture + composition time (ms): PC-load signal for the stream.</summary>
    public int LastCaptureMs => _lastCaptureMs;

    /// <summary>Takes and resets capture timing statistics collected since the last call.</summary>
    public CaptureStats TakeCaptureStats()
    {
        lock (_statsGate)
        {
            var count = _statsCount;
            if (count == 0)
                return new CaptureStats(0, 0, 0);

            var avg = _statsSumMs / (double)count;
            var max = _statsMaxMs;
            _statsSumMs = 0;
            _statsCount = 0;
            _statsMaxMs = 0;
            return new CaptureStats(avg, count, max);
        }
    }

    /// <summary>Frame rate chosen by the stream's PC-performance controller (at most ALPHA_STREAM_FPS).</summary>
    public void SetTargetFps(int fps) =>
        Volatile.Write(ref _targetFps, Math.Clamp(fps, 1, Math.Clamp(_config.StreamFps, 1, 30)));

    public int EffectiveMaxWidth =>
        _maxWidthOverride > 0 ? _maxWidthOverride : Math.Max(320, _config.StreamMaxWidth);

    /// <summary>LocalAppData …/stream/last_source: "split" | "webcam" | "screen:N".</summary>
    private static string LastSourcePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AlphaAITracker", "stream", "last_source");

    private void SaveLastSourceUnlocked()
    {
        try
        {
            var value = _selectedIndex == _guardMonitorIndex && _guardMonitorIndex >= 0 ? "guard"
                : _selectedIndex == _splitMonitorIndex && _splitMonitorIndex >= 0 ? "split"
                : _selectedIndex == _webcamMonitorIndex && _webcamMonitorIndex >= 0 ? "webcam"
                : $"screen:{_selectedIndex}";
            var path = LastSourcePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value);
        }
        catch { /* best effort */ }
    }

    private static string? LoadLastSource()
    {
        try
        {
            var path = LastSourcePath();
            if (!File.Exists(path)) return null;
            var v = File.ReadAllText(path).Trim().ToLowerInvariant();
            return v.Length == 0 ? null : v;
        }
        catch { return null; }
    }

    public int SetSelectedMonitor(int index)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            return 0;

        lock (_monitorGate)
        {
            RefreshMonitorsUnlocked();
            if (_monitors.Count == 0)
                return _selectedIndex;
            if (index < 0 || index >= _monitors.Count)
                return _selectedIndex;
            _selectedIndex = index;
            SaveLastSourceUnlocked(); // survives the tracker restart after an update
            ApplySelectedBoundsUnlocked();
            _linuxCapturer?.SetSelectedMonitor(_selectedIndex);
            // Wayland portal sessions bind the PipeWire node at Start — restart capture
            // so the newly selected monitor is the one published.
            if (OperatingSystem.IsLinux() && _streamActive && _linuxCapturer is not null)
            {
                _linuxCapturer.Stop();
                _linuxCapturer.SetMaxWidth(EffectiveMaxWidth);
                _linuxCapturer.Start();
            }
            var w = OperatingSystem.IsLinux() && _monitors.Count > 0
                ? _monitors[_selectedIndex].Width
                : _captureBounds.Width;
            var h = OperatingSystem.IsLinux() && _monitors.Count > 0
                ? _monitors[_selectedIndex].Height
                : _captureBounds.Height;
            _logger.LogInformation(
                "Screen capture target → monitor {Index} ({Name}) {W}x{H}",
                _selectedIndex, _monitors[_selectedIndex].Name, w, h);
            return _selectedIndex;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (client.Core.ClientProcessMode.ParkTrackingWork)
        {
            _logger.LogInformation("ScreenCaptureService parked (GUI agent)");
            try { await Task.Delay(Timeout.Infinite, stoppingToken); }
            catch (OperationCanceledException) { }
            return;
        }

        if (!_config.StreamEnabled)
        {
            _logger.LogInformation("Screen capture parked (ALPHA_STREAM_ENABLED=false)");
            try { await Task.Delay(Timeout.Infinite, stoppingToken); }
            catch (OperationCanceledException) { }
            return;
        }

        // Off in Runtime Policies: wait and start when the admin switches it back on (no restart needed).
        try
        {
            while (!RuntimeFeatureFlags.LiveStream(_config))
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
        catch (OperationCanceledException) { return; }

        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            StreamAvailable = false;
            if (!_loggedUnavailable)
            {
                _loggedUnavailable = true;
                _logger.LogInformation("Screen capture parked — unsupported OS for WebRTC live stream");
            }
            try { await Task.Delay(Timeout.Infinite, stoppingToken); }
            catch (OperationCanceledException) { }
            return;
        }

        StreamAvailable = true;
        RefreshMonitors();
        _logger.LogInformation(
            "Screen capture ready (os={Os}, fps={Fps}, maxWidth={MaxWidth}, monitors={Count})",
            OperatingSystem.IsWindows() ? "windows" : "linux",
            _config.StreamFps, _config.StreamMaxWidth, GetMonitors().Count);

        // Dedicated thread — GDI / portal capture must not block the thread pool (F12/D8).
        await Task.Factory.StartNew(
            () => CaptureLoop(stoppingToken),
            stoppingToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).ConfigureAwait(false);
    }

    public override void Dispose()
    {
        _linuxCapturer?.Dispose();
        _linuxCapturer = null;
        DisposeCaptureBitmaps();
        base.Dispose();
    }

    private void CaptureLoop(CancellationToken stoppingToken)
    {
        var fps = Math.Clamp(_config.StreamFps, 1, 30);
        var interval = TimeSpan.FromMilliseconds(1000.0 / fps);
        var adaptiveFps = fps;
        _targetFps = fps;

        while (!stoppingToken.IsCancellationRequested)
        {
            // Update download does not pause the live picture (only soft-lock does — and the
            // restrictions removed on the web for this Windows account: no live view then).
            var trackingStopped = client.Core.TrackingStop.Stopped;
            // Live picture keeps running during the face soft-lock.
            if (trackingStopped || !_streamActive)
            {
                if (trackingStopped)
                    _streamActive = false;
                adaptiveFps = fps;
                interval = TimeSpan.FromMilliseconds(1000.0 / adaptiveFps);
                try
                {
                    Task.Delay(
                            200,
                            stoppingToken)
                        .GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) { break; }
                continue;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var frame = OperatingSystem.IsLinux() ? CaptureFrameLinux() : CaptureFrame();
                if (frame is not null)
                {
                    _frames.Writer.TryWrite(frame);
                    Interlocked.Increment(ref _framesProduced);
                    _consecutiveCaptureFails = 0;
                    _lastCaptureError = null;
                }
                else
                {
                    _consecutiveCaptureFails++;
                    if (_consecutiveCaptureFails == 1 || _consecutiveCaptureFails % 30 == 0)
                    {
                        var linuxErr = _linuxCapturer?.LastError;
                        _lastCaptureError = OperatingSystem.IsLinux()
                            ? $"null_frame linux fails={_consecutiveCaptureFails} err={linuxErr}"
                            : $"null_frame bounds={_captureBounds.Width}x{_captureBounds.Height} fails={_consecutiveCaptureFails}";
                        _logger.LogWarning("Screen capture returned no frame ({Error})", _lastCaptureError);
                    }
                }
            }
            catch (Exception ex)
            {
                // Win32 ERROR_INVALID_HANDLE (6) is common after lock screen, DPI/display
                // change, or a stale GDI Bitmap HDC. Do NOT clear _streamActive here —
                // LiveStreamClient owns that flag; clearing it silently starves the
                // WebRTC media pump (PC stays "connected", SFU answers withTrack=false).
                _consecutiveCaptureFails++;
                _lastCaptureError = $"{ex.GetType().Name}: {ex.Message}";
                _logger.LogWarning(ex, "Screen capture failed — recreating surfaces and retrying");
                DisposeCaptureBitmaps();
                StreamAvailable = false;
                try { Task.Delay(1000, stoppingToken).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { break; }
                if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
                {
                    RefreshMonitors();
                    if (OperatingSystem.IsLinux() && _streamActive && _linuxCapturer is not null)
                    {
                        _linuxCapturer.Stop();
                        _linuxCapturer.Start();
                    }
                    StreamAvailable = true;
                }
                continue;
            }

            sw.Stop();
            // Capture cost feeds LiveStreamClient's PC-performance controller, which owns the
            // frame rate (SetTargetFps). One controller only: the old local throttle here
            // fought the stream's own adaptive logic and made FPS see-saw.
            var captureMs = (int)sw.ElapsedMilliseconds;
            _lastCaptureMs = captureMs;
            lock (_statsGate)
            {
                _statsSumMs += captureMs;
                _statsCount++;
                if (captureMs > _statsMaxMs)
                    _statsMaxMs = captureMs;
            }
            var target = Math.Clamp(Volatile.Read(ref _targetFps), 1, fps);
            if (target != adaptiveFps)
            {
                adaptiveFps = target;
                interval = TimeSpan.FromMilliseconds(1000.0 / adaptiveFps);
            }

            var delay = interval - sw.Elapsed;
            if (delay > TimeSpan.Zero)
            {
                try { Task.Delay(delay, stoppingToken).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void RefreshMonitors()
    {
        lock (_monitorGate)
            RefreshMonitorsUnlocked();
    }

    private void RefreshMonitorsUnlocked()
    {
        if (OperatingSystem.IsLinux())
        {
            _monitors = LinuxScreenCapturer.EnumerateMonitors(_logger);
            _boundsByIndex = _monitors
                .Select(m => new Rectangle(0, 0, m.Width, m.Height))
                .ToList();
            if (_selectedIndex < 0 || _selectedIndex >= _monitors.Count)
                _selectedIndex = 0;
            ApplySelectedBoundsUnlocked();
            return;
        }

        if (!OperatingSystem.IsWindows())
            return;

#pragma warning disable CA1416
        var list = new List<(Rectangle Bounds, string Name, bool Primary)>();
        _enumProc = (IntPtr hMonitor, IntPtr hdc, ref RECT lprc, IntPtr __) =>
        {
            var bounds = Rectangle.FromLTRB(lprc.Left, lprc.Top, lprc.Right, lprc.Bottom);
            var primary = false;
            var name = $"Display {list.Count + 1}";
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMonitor, ref info))
            {
                primary = (info.dwFlags & MONITORINFOF_PRIMARY) != 0;
                if (!string.IsNullOrWhiteSpace(info.szDevice))
                    name = info.szDevice.Trim();
                var fromInfo = Rectangle.FromLTRB(
                    info.rcMonitor.Left, info.rcMonitor.Top,
                    info.rcMonitor.Right, info.rcMonitor.Bottom);
                if (fromInfo.Width > 0 && fromInfo.Height > 0)
                    bounds = fromInfo;
            }
            if (bounds.Width <= 0 || bounds.Height <= 0)
                return true;
            list.Add((bounds, name, primary));
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, _enumProc, IntPtr.Zero);

        var reported = GetSystemMetrics(SM_CMONITORS);
        if (list.Count == 0)
        {
            var w = GetSystemMetrics(SM_CXSCREEN);
            var h = GetSystemMetrics(SM_CYSCREEN);
            if (w > 0 && h > 0)
                list.Add((new Rectangle(0, 0, w, h), "Primary", true));
        }
        else if (reported > list.Count)
        {
            _logger.LogWarning(
                "EnumDisplayMonitors returned {Found} display(s) but SM_CMONITORS={Reported}",
                list.Count, reported);
        }

        list.Sort((a, b) =>
        {
            if (a.Primary != b.Primary) return a.Primary ? -1 : 1;
            var cmp = a.Bounds.Left.CompareTo(b.Bounds.Left);
            return cmp != 0 ? cmp : a.Bounds.Top.CompareTo(b.Bounds.Top);
        });

        if (list.Count > 0 && !list.Exists(m => m.Primary))
        {
            var first = list[0];
            list[0] = (first.Bounds, first.Name, true);
        }

        _monitors = list.Select((m, i) => new StreamMonitorInfo
        {
            Index = i,
            Name = m.Primary ? $"{FriendlyMonitorName(m.Name, i)} (Primary)" : FriendlyMonitorName(m.Name, i),
            Width = m.Bounds.Width,
            Height = m.Bounds.Height,
            IsPrimary = m.Primary,
        }).ToList();

        _boundsByIndex = list.Select(m => m.Bounds).ToList();

        _primaryScreenIndex = 0;
        for (var i = 0; i < _monitors.Count; i++)
        {
            if (_monitors[i].IsPrimary)
            {
                _primaryScreenIndex = i;
                break;
            }
        }

        _webcamMonitorIndex = -1;
        _splitMonitorIndex = -1;
        _guardMonitorIndex = -1;
        if (OperatingSystem.IsWindows() && RuntimeFeatureFlags.Webcam(_config) && (_webcam == null || _webcam.IsAvailable || _webcam.IsActive || OperatingSystem.IsWindows()))
        {
            var webIdx = _monitors.Count;
            _webcamMonitorIndex = webIdx;
            var camW = _webcam?.FrameWidth > 0 ? _webcam.FrameWidth : 640;
            var camH = _webcam?.FrameHeight > 0 ? _webcam.FrameHeight : 480;
            _monitors.Add(new StreamMonitorInfo
            {
                Index = webIdx,
                Name = "Webcam",
                Width = camW,
                Height = camH,
                IsPrimary = false,
            });
            _boundsByIndex.Add(new Rectangle(0, 0, camW, camH));

            // Side-by-side composite published as one VP8 track (admin sees half screen / half cam).
            var splitIdx = _monitors.Count;
            _splitMonitorIndex = splitIdx;
            var splitW = Math.Max(640, EffectiveMaxWidth) & ~1;
            var splitH = Math.Max(360, (splitW * 9 / 16)) & ~1;
            _monitors.Add(new StreamMonitorInfo
            {
                Index = splitIdx,
                Name = "Screen + Webcam",
                Width = splitW,
                Height = splitH,
                IsPrimary = false,
            });
            _boundsByIndex.Add(new Rectangle(0, 0, splitW, splitH));

            // Live ScreenGuard view: webcam + latest detection overlay (boxes, P01, alert banner).
            if (_screenGuard is not null && RuntimeFeatureFlags.ScreenGuard(_config))
            {
                var guardIdx = _monitors.Count;
                _guardMonitorIndex = guardIdx;
                _monitors.Add(new StreamMonitorInfo
                {
                    Index = guardIdx,
                    Name = "ScreenGuard Detection",
                    Width = camW,
                    Height = camH,
                    IsPrimary = false,
                });
                _boundsByIndex.Add(new Rectangle(0, 0, camW, camH));
            }
        }

        if (_selectedIndex < 0 || _selectedIndex >= _monitors.Count)
        {
            // The admin's last choice (Split / Cam / a screen) wins over the configured default,
            // so a restart (e.g. after an update) comes back on the same view.
            var src = LoadLastSource() ?? _config.StreamDefaultSource;
            if (src.StartsWith("screen:", StringComparison.Ordinal)
                && int.TryParse(src.AsSpan(7), out var screenIdx)
                && screenIdx >= 0 && screenIdx < _monitors.Count
                && screenIdx != _webcamMonitorIndex && screenIdx != _splitMonitorIndex && screenIdx != _guardMonitorIndex)
                _selectedIndex = screenIdx;
            else if (_splitMonitorIndex >= 0 && (src == "split" || src == "dual" || src == "both"))
                _selectedIndex = _splitMonitorIndex;
            else if (_guardMonitorIndex >= 0 && src == "guard")
                _selectedIndex = _guardMonitorIndex;
            else if (_webcamMonitorIndex >= 0 && src == "webcam")
                _selectedIndex = _webcamMonitorIndex;
            else
                _selectedIndex = _primaryScreenIndex;
        }
        ApplySelectedBoundsUnlocked();
#pragma warning restore CA1416
    }

    private ScreenFrame? CaptureFrameLinux()
    {
        if (_linuxCapturer is null)
            return null;
        if (!_linuxCapturer.TryDequeueLatest(out var frame) || frame is null)
            return null;

        var maxW = EffectiveMaxWidth;
        if (frame.Width <= maxW)
            return frame;

        var newW = maxW & ~1;
        var newH = Math.Max(2, ((int)Math.Round(frame.Height * (newW / (double)frame.Width))) & ~1);
        return DownscaleBgraNearest(frame, newW, newH);
    }

    private static ScreenFrame DownscaleBgraNearest(ScreenFrame src, int newW, int newH)
    {
        var dst = new byte[newW * newH * 4];
        for (var y = 0; y < newH; y++)
        {
            var sy = Math.Min(src.Height - 1, y * src.Height / newH);
            var srcRow = sy * src.Width * 4;
            var dstRow = y * newW * 4;
            for (var x = 0; x < newW; x++)
            {
                var sx = Math.Min(src.Width - 1, x * src.Width / newW);
                var si = srcRow + sx * 4;
                var di = dstRow + x * 4;
                dst[di] = src.Bgra[si];
                dst[di + 1] = src.Bgra[si + 1];
                dst[di + 2] = src.Bgra[si + 2];
                dst[di + 3] = src.Bgra[si + 3];
            }
        }
        return new ScreenFrame
        {
            Bgra = dst,
            Width = newW,
            Height = newH,
            TimestampMs = src.TimestampMs,
        };
    }

    private static string FriendlyMonitorName(string raw, int index)
    {
        if (raw.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(raw.AsSpan(@"\\.\DISPLAY".Length), out var n))
            return $"Display {n}";
        if (string.IsNullOrWhiteSpace(raw))
            return $"Display {index + 1}";
        return raw;
    }

    private void ApplySelectedBoundsUnlocked()
    {
        if (_boundsByIndex.Count == 0)
        {
            _captureBounds = Rectangle.Empty;
            return;
        }
        if (_selectedIndex < 0 || _selectedIndex >= _boundsByIndex.Count)
            _selectedIndex = 0;
        _captureBounds = _boundsByIndex[_selectedIndex];
    }

    /// <param name="forceIndex">Capture this display instead of the live-stream selection
    /// (periodic screenshots). Never changes <see cref="_selectedIndex"/>.</param>
    private readonly object _captureGate = new();

    /// <summary>Stream and screenshot captures share GDI surfaces: never run both at once.</summary>
    internal ScreenFrame? CaptureFrame(int? forceIndex = null, int? maxWidth = null)
    {
        lock (_captureGate)
            return CaptureFrameCore(forceIndex, maxWidth);
    }

    private ScreenFrame? CaptureFrameCore(int? forceIndex, int? maxWidth)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var maxWidthNow = maxWidth ?? EffectiveMaxWidth;

        bool wantSplit;
        Rectangle primaryBounds;
        int splitOutW;
        int splitOutH;
        lock (_monitorGate)
        {
            var sel = forceIndex ?? _selectedIndex;
            if (_guardMonitorIndex >= 0 && sel == _guardMonitorIndex)
            {
                var guardFrame = _screenGuard?.GetLiveFrame();
                if (guardFrame != null)
                    return guardFrame;
                return CreateCameraOfflinePlaceholder(maxWidthNow);
            }
            if (_webcamMonitorIndex >= 0 && sel == _webcamMonitorIndex)
            {
                var camFrame = _webcam?.GetLatestFrame(maxWidthNow);
                if (camFrame != null)
                    return camFrame;
                return CreateCameraOfflinePlaceholder(maxWidthNow);
            }

            wantSplit = _splitMonitorIndex >= 0 && sel == _splitMonitorIndex;
            if (wantSplit)
            {
                if (_boundsByIndex.Count == 0 || _captureBounds.IsEmpty)
                    RefreshMonitorsUnlocked();
                var pIdx = Math.Clamp(_primaryScreenIndex, 0, Math.Max(0, _boundsByIndex.Count - 1));
                // Prefer real display bounds (not the webcam/split virtual rects).
                primaryBounds = Rectangle.Empty;
                for (var i = 0; i < _monitors.Count && i < _boundsByIndex.Count; i++)
                {
                    if (i == _webcamMonitorIndex || i == _splitMonitorIndex || i == _guardMonitorIndex)
                        continue;
                    if (_monitors[i].IsPrimary || primaryBounds.IsEmpty)
                        primaryBounds = _boundsByIndex[i];
                    if (_monitors[i].IsPrimary)
                        break;
                }
                if (primaryBounds.IsEmpty && pIdx < _boundsByIndex.Count)
                    primaryBounds = _boundsByIndex[pIdx];

                var splitMaxW = maxWidthNow & ~1;
                splitOutW = Math.Max(640, splitMaxW);
                splitOutH = Math.Max(360, (splitOutW * 9 / 16)) & ~1;
            }
            else
            {
                primaryBounds = Rectangle.Empty;
                splitOutW = splitOutH = 0;
            }
        }

        if (wantSplit)
            return CaptureSplitFrame(primaryBounds, splitOutW, splitOutH);

#pragma warning disable CA1416
        Rectangle bounds;
        lock (_monitorGate)
        {
            if (_captureBounds.IsEmpty)
                RefreshMonitorsUnlocked();
            bounds = forceIndex is int fi && fi >= 0 && fi < _boundsByIndex.Count
                ? _boundsByIndex[fi]
                : _captureBounds;
        }
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return null;

        if (_srcBitmap is null || _srcBitmap.Width != bounds.Width || _srcBitmap.Height != bounds.Height)
        {
            _srcBitmap?.Dispose();
            _srcBitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        }

        try
        {
            // Multi-strategy capture. Win11 (esp. 24H2) often breaks CopyFromScreen
            // with ERROR_INVALID_HANDLE (6); CAPTUREBLT also fails on some HD 530 drivers.
            if (!TryCaptureToBitmap(_srcBitmap, bounds))
            {
                using var g = Graphics.FromImage(_srcBitmap);
                g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, _srcBitmap.Size, CopyPixelOperation.SourceCopy);
            }
        }
        catch (Exception)
        {
            // Stale HBITMAP / display change — force recreate on the next attempt.
            DisposeCaptureBitmaps();
            throw;
        }

        var maxW = maxWidthNow;
        Bitmap toCopy = _srcBitmap;
        if (_srcBitmap.Width > maxW)
        {
            var newH = (int)Math.Round(_srcBitmap.Height * (maxW / (double)_srcBitmap.Width));
            newH = Math.Max(2, newH & ~1);
            var newW = maxW & ~1;
            if (_scaledBitmap is null || _scaledBitmap.Width != newW || _scaledBitmap.Height != newH)
            {
                _scaledBitmap?.Dispose();
                _scaledBitmap = new Bitmap(newW, newH, PixelFormat.Format32bppArgb);
            }
            using var g = Graphics.FromImage(_scaledBitmap);
            UseFastScaling(g);
            g.DrawImage(_srcBitmap, 0, 0, _scaledBitmap.Width, _scaledBitmap.Height);
            toCopy = _scaledBitmap;
        }

        var w = toCopy.Width & ~1;
        var h = toCopy.Height & ~1;
        if (w < 2 || h < 2)
            return null;

        var rect = new Rectangle(0, 0, w, h);
        var data = toCopy.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var stride = Math.Abs(data.Stride);
            var needed = stride * h;
            if (_bgraScratch is null || _bgraScratch.Length < needed)
                _bgraScratch = new byte[needed];
            Marshal.Copy(data.Scan0, _bgraScratch, 0, needed);
            // Channel ownership requires a dedicated buffer — copy packed BGRA out.
            byte[] bgra;
            if (stride != w * 4)
            {
                bgra = new byte[w * h * 4];
                for (var y = 0; y < h; y++)
                    Buffer.BlockCopy(_bgraScratch, y * stride, bgra, y * w * 4, w * 4);
            }
            else
            {
                bgra = new byte[w * h * 4];
                Buffer.BlockCopy(_bgraScratch, 0, bgra, 0, w * h * 4);
            }

            return new ScreenFrame
            {
                Bgra = bgra,
                Width = w,
                Height = h,
                TimestampMs = Environment.TickCount64,
            };
        }
        finally
        {
            toCopy.UnlockBits(data);
        }
#pragma warning restore CA1416
    }

    /// <summary>
    /// Picture-in-picture: primary desktop fills the frame, webcam small in the bottom-right (one WebRTC track).
    /// </summary>
    private ScreenFrame? CaptureSplitFrame(Rectangle screenBounds, int outW, int outH)
    {
#pragma warning disable CA1416
        if (screenBounds.Width <= 0 || screenBounds.Height <= 0 || outW < 4 || outH < 2)
            return null;

        outW &= ~1;
        outH &= ~1;

        if (_srcBitmap is null || _srcBitmap.Width != screenBounds.Width || _srcBitmap.Height != screenBounds.Height)
        {
            _srcBitmap?.Dispose();
            _srcBitmap = new Bitmap(screenBounds.Width, screenBounds.Height, PixelFormat.Format32bppArgb);
        }

        try
        {
            if (!TryCaptureToBitmap(_srcBitmap, screenBounds))
            {
                using var gCap = Graphics.FromImage(_srcBitmap);
                gCap.CopyFromScreen(screenBounds.Left, screenBounds.Top, 0, 0, _srcBitmap.Size, CopyPixelOperation.SourceCopy);
            }
        }
        catch (Exception)
        {
            DisposeCaptureBitmaps();
            throw;
        }

        if (_splitBitmap is null || _splitBitmap.Width != outW || _splitBitmap.Height != outH)
        {
            _splitBitmap?.Dispose();
            _splitBitmap = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
        }

        using (var g = Graphics.FromImage(_splitBitmap))
        {
            g.Clear(Color.Black);
            UseFastScaling(g);

            // Screen uses the whole frame (big and readable); webcam is a small inset.
            DrawLetterboxed(g, _srcBitmap, new Rectangle(0, 0, outW, outH));

            var cam = _webcam?.GetLatestFrame(0);
            if (cam != null && cam.Width > 0 && cam.Height > 0 && cam.Bgra.Length >= cam.Width * cam.Height * 4)
            {
                using var camBmp = BgraToBitmap(cam);
                var pct = Math.Clamp(_config.StreamSplitCamPercent, 10, 50);
                var camW = Math.Max(64, outW * pct / 100);
                var camH = Math.Max(48, (int)Math.Round(camW * cam.Height / (double)cam.Width));
                var margin = Math.Max(4, outW / 100);
                var box = new Rectangle(outW - camW - margin, outH - camH - margin, camW, camH);
                using (var border = new Pen(Color.White, Math.Max(2, outW / 640)))
                {
                    g.FillRectangle(Brushes.Black, box);
                    DrawLetterboxed(g, camBmp, box);
                    g.DrawRectangle(border, box);
                }
            }
        }

        return BitmapToScreenFrame(_splitBitmap);
#pragma warning restore CA1416
    }

    /// <summary>
    /// Bilinear instead of high-quality bicubic: several times cheaper per frame on office
    /// CPUs, and VP8 compression hides the difference. Text stays readable.
    /// </summary>
    private static void UseFastScaling(Graphics g)
    {
#pragma warning disable CA1416
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
        g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighSpeed;
#pragma warning restore CA1416
    }

    private static void DrawLetterboxed(Graphics g, Image src, Rectangle dest)
    {
#pragma warning disable CA1416
        if (src.Width <= 0 || src.Height <= 0 || dest.Width <= 0 || dest.Height <= 0)
            return;
        var scale = Math.Min(dest.Width / (double)src.Width, dest.Height / (double)src.Height);
        var dw = Math.Max(1, (int)Math.Round(src.Width * scale));
        var dh = Math.Max(1, (int)Math.Round(src.Height * scale));
        var dx = dest.X + (dest.Width - dw) / 2;
        var dy = dest.Y + (dest.Height - dh) / 2;
        if (dw == src.Width && dh == src.Height)
        {
            // Same size (1920 screen into a 1920 frame): plain copy, no scaling cost.
            g.DrawImageUnscaled(src, dx, dy);
            return;
        }
        g.DrawImage(src, new Rectangle(dx, dy, dw, dh));
#pragma warning restore CA1416
    }

    private static Bitmap BgraToBitmap(ScreenFrame frame)
    {
#pragma warning disable CA1416
        var bmp = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, frame.Width, frame.Height);
        var data = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var stride = Math.Abs(data.Stride);
            var rowBytes = frame.Width * 4;
            if (stride == rowBytes)
            {
                Marshal.Copy(frame.Bgra, 0, data.Scan0, rowBytes * frame.Height);
            }
            else
            {
                for (var y = 0; y < frame.Height; y++)
                    Marshal.Copy(frame.Bgra, y * rowBytes, IntPtr.Add(data.Scan0, y * stride), rowBytes);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
#pragma warning restore CA1416
    }

    private ScreenFrame? BitmapToScreenFrame(Bitmap toCopy)
    {
#pragma warning disable CA1416
        var w = toCopy.Width & ~1;
        var h = toCopy.Height & ~1;
        if (w < 2 || h < 2)
            return null;

        var rect = new Rectangle(0, 0, w, h);
        var data = toCopy.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var stride = Math.Abs(data.Stride);
            var needed = stride * h;
            if (_bgraScratch is null || _bgraScratch.Length < needed)
                _bgraScratch = new byte[needed];
            Marshal.Copy(data.Scan0, _bgraScratch, 0, needed);
            byte[] bgra;
            if (stride != w * 4)
            {
                bgra = new byte[w * h * 4];
                for (var y = 0; y < h; y++)
                    Buffer.BlockCopy(_bgraScratch, y * stride, bgra, y * w * 4, w * 4);
            }
            else
            {
                bgra = new byte[w * h * 4];
                Buffer.BlockCopy(_bgraScratch, 0, bgra, 0, w * h * 4);
            }

            return new ScreenFrame
            {
                Bgra = bgra,
                Width = w,
                Height = h,
                TimestampMs = Environment.TickCount64,
            };
        }
        finally
        {
            toCopy.UnlockBits(data);
        }
#pragma warning restore CA1416
    }

    private static ScreenFrame CreateCameraOfflinePlaceholder(int width)
    {
        var w = Math.Max(320, width & ~1);
        var h = Math.Max(240, (w * 3 / 4) & ~1);
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 16;
            bgra[i + 1] = 16;
            bgra[i + 2] = 16;
            bgra[i + 3] = 255;
        }
        return new ScreenFrame
        {
            Bgra = bgra,
            Width = w,
            Height = h,
            TimestampMs = Environment.TickCount64,
        };
    }

    private void DisposeCaptureBitmaps()
    {
#pragma warning disable CA1416
        try { _srcBitmap?.Dispose(); } catch { /* stale GDI */ }
        try { _scaledBitmap?.Dispose(); } catch { /* stale GDI */ }
        try { _splitBitmap?.Dispose(); } catch { /* stale GDI */ }
#pragma warning restore CA1416
        _srcBitmap = null;
        _scaledBitmap = null;
        _splitBitmap = null;
    }

    private const int RasterSrcCopy = 0x00CC0020;
    private const int RasterCaptureBlt = unchecked((int)0x40CC0020); // SRCCOPY | CAPTUREBLT

    /// <summary>
    /// Try several Win32 BitBlt sources before falling back to CopyFromScreen.
    /// Order matters: plain SRCCOPY is the most reliable on Win11 + Intel HD.
    /// </summary>
    private static bool TryCaptureToBitmap(Bitmap dest, Rectangle bounds)
    {
#pragma warning disable CA1416
        if (TryBitBltFromWindow(IntPtr.Zero, dest, bounds, RasterSrcCopy))
            return true;
        if (TryBitBltFromWindow(IntPtr.Zero, dest, bounds, RasterCaptureBlt))
            return true;

        var desktop = GetDesktopWindow();
        if (desktop != IntPtr.Zero)
        {
            if (TryBitBltFromWindow(desktop, dest, bounds, RasterSrcCopy))
                return true;
            if (TryBitBltFromWindow(desktop, dest, bounds, RasterCaptureBlt))
                return true;
        }

        var hdcDisplay = CreateDC("DISPLAY", null, null, IntPtr.Zero);
        if (hdcDisplay != IntPtr.Zero)
        {
            try
            {
                if (TryBitBltFromHdc(hdcDisplay, dest, bounds, RasterSrcCopy))
                    return true;
            }
            finally
            {
                DeleteDC(hdcDisplay);
            }
        }

        return false;
#pragma warning restore CA1416
    }

    private static bool TryBitBltFromWindow(IntPtr hwnd, Bitmap dest, Rectangle bounds, int raster)
    {
#pragma warning disable CA1416
        var hdcScreen = GetDC(hwnd);
        if (hdcScreen == IntPtr.Zero)
            return false;
        try
        {
            return TryBitBltFromHdc(hdcScreen, dest, bounds, raster);
        }
        finally
        {
            ReleaseDC(hwnd, hdcScreen);
        }
#pragma warning restore CA1416
    }

    private static bool TryBitBltFromHdc(IntPtr hdcScreen, Bitmap dest, Rectangle bounds, int raster)
    {
#pragma warning disable CA1416
        try
        {
            using var g = Graphics.FromImage(dest);
            var hdcDest = g.GetHdc();
            try
            {
                return BitBlt(hdcDest, 0, 0, dest.Width, dest.Height, hdcScreen, bounds.Left, bounds.Top, raster);
            }
            finally
            {
                g.ReleaseHdc(hdcDest);
            }
        }
        catch
        {
            return false;
        }
#pragma warning restore CA1416
    }

    private const int SM_CXSCREEN = 0;
    private const int SM_CYSCREEN = 1;
    private const int SM_CMONITORS = 80;
    private const uint MONITORINFOF_PRIMARY = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDesktopWindow();

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDC(string? lpszDriver, string? lpszDevice, string? lpszOutput, IntPtr lpInitData);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight,
        IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);
}
