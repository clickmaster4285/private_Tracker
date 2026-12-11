using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using client.Configuration;
using client.Core;
using client.Core.Abstractions;
using client.Core.Models;
using client.Services.Streaming;

namespace client.Services;

/// <summary>
/// WebRTC publisher to the server SFU via GET /api/v1/live-stream/push (DeviceAuth signaling).
/// Captures only after the server sends {"type":"start"}; stops on {"type":"stop"}.
/// Independent of <see cref="WsClient"/> (presence) — this socket is media signaling only.
/// </summary>
public sealed class LiveStreamClient : BackgroundService
{
    private readonly ILogStore _store;
    private readonly AppConfig _config;
    private readonly ScreenCaptureService _capture;
    private readonly NetProbeService _probe;
    private readonly ILogger<LiveStreamClient> _logger;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly object _sessionGate = new();
    private ClientWebSocket? _activeWs;
    private CancellationTokenSource? _sessionKill;

    public LiveStreamClient(
        ILogStore store,
        AppConfig config,
        ScreenCaptureService capture,
        NetProbeService probe,
        ILogger<LiveStreamClient> logger)
    {
        _store = store;
        _config = config;
        _capture = capture;
        _probe = probe;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (client.Core.ClientProcessMode.ParkTrackingWork)
        {
            _logger.LogInformation("LiveStreamClient parked (GUI agent)");
            try { await Task.Delay(Timeout.Infinite, stoppingToken); }
            catch (OperationCanceledException) { }
            return;
        }

        if (!_config.StreamEnabled)
        {
            _logger.LogInformation("LiveStreamClient parked (ALPHA_STREAM_ENABLED=false)");
            try { await Task.Delay(Timeout.Infinite, stoppingToken); }
            catch (OperationCanceledException) { }
            return;
        }

        // Live stream switched off in Runtime Policies: wait, and start as soon as the admin switches it
        // back on (before, the tracker parked for good and needed a restart to stream again).
        if (!RuntimeFeatureFlags.LiveStream(_config))
        {
            _logger.LogInformation("LiveStreamClient waiting: live stream is off in Runtime Policies");
            try
            {
                while (!RuntimeFeatureFlags.LiveStream(_config))
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            catch (OperationCanceledException) { return; }
            _logger.LogInformation("LiveStreamClient: live stream switched on in Runtime Policies — starting");
        }

        var backoffSec = 2;
        while (!stoppingToken.IsCancellationRequested)
        {
            EmployeeInfo? employee = null;
            try { employee = await _store.GetEmployeeInfoAsync(stoppingToken); }
            catch (Exception ex) { _logger.LogDebug(ex, "LiveStreamClient: employee lookup failed"); }

            // A pending update does NOT stop the live stream (it is light next to the download);
            // only the install itself restarts the tracker. Soft-lock still parks it, and so do the
            // restrictions removed on the web for this Windows account (no live view then).
            // Live stream always runs (also while the face soft-lock is open); only the admin's
            // "restrictions removed" switch for this Windows account parks it.
            if (client.Core.TrackingStop.Stopped)
            {
                _capture.SetStreamActive(false);
                try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            if (employee is null ||
                (string.IsNullOrWhiteSpace(employee.DeviceToken) && string.IsNullOrWhiteSpace(employee.Token)))
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            using var sessionKill = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            lock (_sessionGate) { _sessionKill = sessionKill; }
            try
            {
                await RunSessionAsync(employee, sessionKill.Token);
                backoffSec = 2;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (sessionKill.IsCancellationRequested)
            {
                _logger.LogInformation("LiveStreamClient session closed on request (DropSession)");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "LiveStreamClient session ended; reconnect in {Sec}s",
                    backoffSec);
            }
            finally
            {
                lock (_sessionGate) { _sessionKill = null; }
                _capture.SetStreamActive(false);
            }

            try { await Task.Delay(TimeSpan.FromSeconds(backoffSec), stoppingToken); }
            catch (OperationCanceledException) { break; }
            backoffSec = Math.Min(30, backoffSec * 2);
        }
    }

    /// <summary>
    /// End the running live-view session now (restrictions removed on the web for this Windows account);
    /// the loop then waits instead of reconnecting (client.Core.TrackingStop).
    /// </summary>
    internal void DropSession(string reason)
    {
        lock (_sessionGate)
        {
            try { _sessionKill?.Cancel(); } catch (ObjectDisposedException) { /* session already over */ }
        }
        _capture.SetStreamActive(false);
        _logger.LogInformation("LiveStreamClient: dropping the live session ({Reason})", reason);
    }

    private async Task RunSessionAsync(EmployeeInfo employee, CancellationToken ct)
    {
        var wsUrl = BuildWsUrl(_config.ServerUrl);
        if (wsUrl is null)
        {
            _logger.LogWarning("LiveStreamClient: ALPHA_SERVER_URL missing or invalid");
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return;
        }

        using var ws = new ClientWebSocket();
        lock (_sessionGate) { _activeWs = ws; }
        try
        {
        if (!string.IsNullOrWhiteSpace(employee.DeviceToken))
            ws.Options.SetRequestHeader("Authorization", $"Device {employee.DeviceToken}");
        else
            ws.Options.SetRequestHeader("Authorization", $"Bearer {employee.Token}");
        ClientIdentityHeaders.Apply(ws.Options);

        _logger.LogInformation("LiveStreamClient connecting to {Url}", wsUrl);
        await ws.ConnectAsync(new Uri(wsUrl), ct);

        await SendHelloAsync(ws, ct);

        List<RTCIceServer> iceServers = new()
        {
            new RTCIceServer { urls = "stun:stun.l.google.com:19302" },
        };

        RTCPeerConnection? pc = null;
        ScreenVp8Encoder? encoder = null;
        CancellationTokenSource? mediaCts = null;
        Task? mediaPump = null;
        // ICE candidates that arrive before the answer is applied cannot be
        // added to the peer connection (remote description not set yet) — they
        // are buffered here and flushed right after setRemoteDescription.
        var pendingIce = new List<RTCIceCandidateInit>();
        var remoteIceReady = false;
        var buffer = new byte[64 * 1024];
        var messageBuf = new MemoryStream(8 * 1024);
        // Max socket lifetime (Phase 1.8) — force reconnect so tokens/ICE stay fresh.
        using var lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetimeCts.CancelAfter(TimeSpan.FromHours(4));

        try
        {
            while (ws.State == WebSocketState.Open && !lifetimeCts.Token.IsCancellationRequested)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await ws.ReceiveAsync(buffer, lifetimeCts.Token);
                }
                catch (OperationCanceledException) when (lifetimeCts.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    _logger.LogInformation("LiveStreamClient: max socket lifetime reached — reconnecting");
                    break;
                }
                catch (WebSocketException ex)
                {
                    _logger.LogDebug(ex, "LiveStreamClient receive ended");
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                    break;
                if (result.MessageType != WebSocketMessageType.Text)
                {
                    messageBuf.SetLength(0);
                    continue;
                }

                messageBuf.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                    continue;

                var json = Encoding.UTF8.GetString(messageBuf.GetBuffer(), 0, (int)messageBuf.Length);
                messageBuf.SetLength(0);

                try
                {
                    using var doc = JsonDocument.Parse(json);
                    if (!doc.RootElement.TryGetProperty("type", out var typeProp))
                        continue;
                    var type = typeProp.GetString();

                    switch (type)
                    {
                        case "ice_servers":
                            iceServers = ParseIceServers(doc.RootElement);
                            break;

                        case "start":
                            _logger.LogInformation("LiveStreamClient: start capture (WebRTC)");
                            try
                            {
                                await StopMediaAsync(pc, encoder, mediaCts, mediaPump);
                                (pc, encoder, mediaCts, mediaPump) = await StartPublisherAsync(ws, iceServers, ct);
                                pendingIce.Clear();
                                remoteIceReady = false;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, "LiveStreamClient: failed to start WebRTC publisher");
                                await StopMediaAsync(pc, encoder, mediaCts, mediaPump);
                                pc = null;
                                encoder = null;
                                mediaCts = null;
                                mediaPump = null;
                                _capture.SetStreamActive(false);
                                try
                                {
                                    var err = JsonSerializer.Serialize(new { type = "error", code = "publisher_start_failed" }, JsonOpts);
                                    await ws.SendAsync(Encoding.UTF8.GetBytes(err), WebSocketMessageType.Text, true, ct);
                                }
                                catch { /* ignored */ }
                            }
                            break;

                        case "stop":
                            _logger.LogInformation("LiveStreamClient: stop capture");
                            await StopMediaAsync(pc, encoder, mediaCts, mediaPump);
                            pc = null;
                            encoder = null;
                            mediaCts = null;
                            mediaPump = null;
                            pendingIce.Clear();
                            remoteIceReady = false;
                            _capture.SetStreamActive(false);
                            break;

                        case "force_keyframe":
                            encoder?.ForceKeyFrame();
                            break;

                        case "net_stats":
                            // Server-measured packet loss on the way to the SFU (percent).
                            if (doc.RootElement.TryGetProperty("lossPct", out var lossProp) &&
                                lossProp.ValueKind == JsonValueKind.Number)
                            {
                                Volatile.Write(ref _netLossPct, Math.Clamp(lossProp.GetDouble(), 0, 100));
                                Volatile.Write(ref _netLossAt, Environment.TickCount64);
                            }
                            break;

                        case "select_monitor":
                        {
                            var idx = 0;
                            if (doc.RootElement.TryGetProperty("index", out var idxProp) &&
                                idxProp.ValueKind == JsonValueKind.Number)
                                idx = idxProp.GetInt32();
                            var applied = _capture.SetSelectedMonitor(idx);
                            _logger.LogInformation("LiveStreamClient: select_monitor → {Index}", applied);
                            encoder?.ForceKeyFrame();
                            await SendHelloAsync(ws, ct);
                            break;
                        }

                        case "answer":
                            if (pc is not null && doc.RootElement.TryGetProperty("sdp", out var sdpProp))
                            {
                                var sdp = sdpProp.GetString();
                                if (!string.IsNullOrEmpty(sdp))
                                {
                                    var answer = new RTCSessionDescriptionInit
                                    {
                                        type = RTCSdpType.answer,
                                        sdp = sdp,
                                    };
                                    var setResult = pc.setRemoteDescription(answer);
                                    remoteIceReady = setResult == SetDescriptionResultEnum.OK;
                                    if (!remoteIceReady)
                                        _logger.LogWarning("LiveStreamClient setRemoteDescription: {Result}", setResult);
                                    if (remoteIceReady && pendingIce.Count > 0)
                                    {
                                        foreach (var cand in pendingIce)
                                            pc.addIceCandidate(cand);
                                    }
                                    pendingIce.Clear();
                                }
                            }
                            break;

                        case "ice":
                            if (pc is not null)
                            {
                                var cand = BuildRemoteIce(doc.RootElement);
                                if (cand is not null)
                                {
                                    if (remoteIceReady)
                                        pc.addIceCandidate(cand);
                                    else
                                        pendingIce.Add(cand);
                                }
                            }
                            break;

                        case "error":
                            _logger.LogWarning("LiveStreamClient server error: {Json}", json);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "LiveStreamClient: bad signaling message (keeping socket)");
                }
            }
        }
        finally
        {
            await StopMediaAsync(pc, encoder, mediaCts, mediaPump);
            _capture.SetStreamActive(false);
            if (ws.State == WebSocketState.Open)
            {
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); }
                catch { /* ignored */ }
            }
        }
        }
        finally
        {
            lock (_sessionGate)
            {
                if (ReferenceEquals(_activeWs, ws))
                    _activeWs = null;
            }
        }
    }

    private async Task<(RTCPeerConnection pc, ScreenVp8Encoder encoder, CancellationTokenSource mediaCts, Task mediaPump)>
        StartPublisherAsync(ClientWebSocket ws, List<RTCIceServer> iceServers, CancellationToken ct)
    {
        // Probe soft-fails: a transient HTTP/auth/timeout must not refuse publish.
        // Only a successful measurement below the floor hard-skips (thin-link guard).
        var uplink = await _probe.MeasureUplinkKbpsAsync(ct);
        int uplinkKbps;
        if (uplink is null)
        {
            uplinkKbps = Math.Min(_config.StreamMaxBitrateKbps, Math.Max(1500, _config.StreamMinUplinkKbps));
            await WriteStatusAsync("stream_skip_reason", "uplink_probe_failed_using_fallback");
            _logger.LogWarning(
                "LiveStreamClient: uplink probe failed — publishing at conservative fallback uplink={Kbps}kbps",
                uplinkKbps);
        }
        else if (uplink.Value < _config.StreamMinUplinkKbps)
        {
            await WriteStatusAsync("stream_skip_reason",
                $"uplink_below_floor measured={uplink} min={_config.StreamMinUplinkKbps}");
            _logger.LogWarning(
                "LiveStreamClient: uplink {Measured} kbps < ALPHA_STREAM_MIN_UPLINK_KBPS={Min} — skip publish",
                uplink, _config.StreamMinUplinkKbps);
            throw new InvalidOperationException(
                $"Uplink {uplink} kbps below floor {_config.StreamMinUplinkKbps} kbps");
        }
        else
        {
            uplinkKbps = uplink.Value;
            await WriteStatusAsync("stream_skip_reason", "");
        }

        var kbps = NetProbeService.SelectBitrateKbps(uplinkKbps, _config.StreamMaxBitrateKbps);
        await WriteStatusAsync("stream_uplink_kbps", uplinkKbps.ToString());
        await WriteStatusAsync("stream_selected_bitrate_kbps", kbps.ToString());

        _capture.SetMaxWidthOverride(0);
        _capture.SetStreamActive(true);

        var config = new RTCConfiguration { iceServers = iceServers };
        var pc = new RTCPeerConnection(config);
        var keyframeEvery = Math.Max(1, _config.StreamFps * Math.Max(1, _config.StreamKeyframeIntervalSec));
        var encoder = new ScreenVp8Encoder
        {
            TargetKbps = kbps,
            Fps = (uint)Math.Clamp(_config.StreamFps, 1, 30),
            KeyframeMaxDistance = (uint)keyframeEvery,
            LagInFrames = (uint)_config.StreamVp8LagFrames,
            Threads = _config.StreamEncodeThreads,
        };
        encoder.ForceKeyFrame();
        if (OperatingSystem.IsWindows())
        {
            var vpxErr = VpxNativeBootstrap.ProbeWindowsLoadError();
            if (vpxErr is not null)
            {
                _logger.LogError("LiveStreamClient VP8 native probe failed: {Err}", vpxErr);
                await WriteStatusAsync("stream_encode_error", TruncateStatus(vpxErr));
            }
            else
                await WriteStatusAsync("stream_encode_error", "");
        }
        _logger.LogInformation(
            "LiveStreamClient VP8 encode bitrate={Kbps}kbps (uplink≈{Up}kbps) fps={Fps} maxWidth={MaxW} keyframeEvery={Kf} lag={Lag} [ScreenVp8Encoder]",
            kbps, uplinkKbps, _config.StreamFps, _config.StreamMaxWidth, keyframeEvery, _config.StreamVp8LagFrames);
        var mediaCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var videoTrack = new MediaStreamTrack(
            new VideoFormat(VideoCodecsEnum.VP8, 96, 90000),
            MediaStreamStatusEnum.SendOnly);
        pc.addTrack(videoTrack);

        pc.onconnectionstatechange += (state) =>
        {
            _logger.LogInformation("LiveStreamClient PC state → {State}", state);
            _ = WriteStatusAsync("stream_pc_state", state.ToString());
            if (state == RTCPeerConnectionState.connected)
                encoder.ForceKeyFrame();
        };

        pc.oniceconnectionstatechange += (state) =>
        {
            _logger.LogInformation("LiveStreamClient ICE state → {State}", state);
            _ = WriteStatusAsync("stream_ice_state", state.ToString());
        };

        var iceReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        pc.onicecandidate += async (cand) =>
        {
            if (cand is null || ws.State != WebSocketState.Open)
                return;
            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    type = "ice",
                    candidate = cand.candidate,
                    sdpMid = cand.sdpMid,
                    sdpMLineIndex = cand.sdpMLineIndex,
                }, JsonOpts);
                await iceReady.Task.WaitAsync(ct);
                if (ws.State != WebSocketState.Open)
                    return;
                await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, ct);
            }
            catch (OperationCanceledException) { /* session ended */ }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "LiveStreamClient ICE send failed");
            }
        };

        try
        {
            var offer = pc.createOffer(null);
            await pc.setLocalDescription(offer);

            var sdp = offer.sdp ?? pc.localDescription?.sdp?.ToString();
            if (string.IsNullOrWhiteSpace(sdp))
                throw new InvalidOperationException("WebRTC offer SDP is empty");

            var offerJson = JsonSerializer.Serialize(new { type = "offer", sdp }, JsonOpts);
            await ws.SendAsync(Encoding.UTF8.GetBytes(offerJson), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            iceReady.TrySetResult();
        }

        var mediaPump = Task.Run(() => MediaPumpAsync(pc, encoder, kbps, uplinkKbps, mediaCts.Token), mediaCts.Token);
        return (pc, encoder, mediaCts, mediaPump);
    }

    private async Task MediaPumpAsync(
        RTCPeerConnection pc,
        ScreenVp8Encoder encoder,
        uint initialKbps,
        int uplinkKbps,
        CancellationToken ct)
    {
        var fps = Math.Max(1, _config.StreamFps);
        var frameDurationRtp = 90000 / fps;
        var keyframeEvery = Math.Max(1, fps * Math.Max(1, _config.StreamKeyframeIntervalSec));
        var frameIndex = 0;
        long bytesWindow = 0;
        var windowStarted = Environment.TickCount64;
        long dropped = 0;
        long encodeMsAcc = 0;
        int encodeCount = 0;

        // Two independent controllers (2 s evaluation windows):
        //  * Network controller: bitrate (and, only when the network stays bad at the
        //    lowest bitrate, resolution). Signals: RTCP receiver reports from the SFU
        //    (packet loss) and slow sends that happen while the PC is NOT overloaded.
        //  * PC-performance controller: encoder speed → frame rate → resolution.
        //    Signal: frame preparation time (capture/composition and conversion+encode)
        //    against the frame budget.
        // A busy PC is no longer mistaken for a slow network, and each controller moves
        // one step at a time with hysteresis, so FPS does not see-saw.
        var currentKbps = initialKbps;
        var targetKbps = initialKbps;
        var currentFps = fps;
        var widthTier = new[] { _config.StreamMaxWidth, 1280, 960, 640 };
        var pcWidthIdx = 0;
        var netWidthIdx = 0;
        var appliedWidthIdx = 0;
        var speedLevel = 0;
        var winStart = Environment.TickCount64;
        long encWinSum = 0;
        var encWinCount = 0;
        var encWinMax = 0L;
        // 10 s telemetry window extremes
        var encTelMax = 0L;
        var capTelMax = 0;
        double capTelSum = 0;
        var capTelN = 0;
        var framesSentTel = 0;
        var bottleneck = "none";
        var cpuProbe = new SystemCpuProbe();
        var allocAtTel = GC.GetTotalAllocatedBytes();
        var lastSysCpu = -1;
        var sendCount = 0;
        var slowSends = 0;
        var pcHotWindows = 0;
        var pcCoolWindows = 0;
        var netBadWindows = 0;
        var netGoodWindows = 0;
        var lastPcChangeAt = 0L;
        var lastNetChangeAt = 0L;
        var limitReason = "none";
        var lastKeyframeAt = 0L;
        var lastSendAt = 0L;
        var keyframeIntervalMs = Math.Max(1, _config.StreamKeyframeIntervalSec) * 1000L;
        // Latest RTCP loss from the SFU (percent, -1 = none yet) and when it arrived.
        Volatile.Write(ref _netLossPct, -1.0);
        Volatile.Write(ref _netLossAt, 0L);
        void OnRtcp(System.Net.IPEndPoint _, SDPMediaTypesEnum media, RTCPCompoundPacket report)
        {
            if (media != SDPMediaTypesEnum.video) return;
            var samples = report.ReceiverReport?.ReceptionReports ?? report.SenderReport?.ReceptionReports;
            if (samples is null || samples.Count == 0) return;
            var worst = 0.0;
            foreach (var r in samples)
                worst = Math.Max(worst, r.FractionLost / 256.0 * 100.0);
            Volatile.Write(ref _netLossPct, worst);
            Volatile.Write(ref _netLossAt, Environment.TickCount64);
        }
        pc.OnReceiveReport += OnRtcp;
        _capture.SetTargetFps(fps);
        var lastTelemetryAt = Environment.TickCount64;
        // 0 ⇒ stall watchdog reports no_frames until the first real frame arrives
        // (Task.Delay(5s) + init-now falsely cleared stall forever on blank machines).
        var lastFrameAt = 0L;
        var waitingForIceLogged = false;
        var lastEncodeErrorAt = 0L;

        // Watchdog: if capture stops producing frames, log + sync status so we can see
        // blank-preview machines in Postgres (stream_capture_stall) without the client log.
        var stallWatch = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(5000, ct);
                    var frameAge = lastFrameAt == 0
                        ? long.MaxValue
                        : Environment.TickCount64 - lastFrameAt;
                    if (frameAge < 5000)
                    {
                        await WriteStatusAsync("stream_capture_stall", "");
                        await WriteStatusAsync("stream_capture_error", "");
                        continue;
                    }
                    var captureErr = _capture.LastCaptureError;
                    var detail = string.IsNullOrEmpty(captureErr)
                        ? $"no_frames_5s produced={_capture.FramesProduced} pc={pc.connectionState}"
                        : $"no_frames_5s produced={_capture.FramesProduced} capture={captureErr} pc={pc.connectionState}";
                    _logger.LogWarning(
                        "LiveStreamClient: no screen frames for ≥5s (available={Avail}) — {Detail}",
                        _capture.StreamAvailable, detail);
                    await WriteStatusAsync("stream_capture_stall", "no_frames_5s");
                    await WriteStatusAsync("stream_capture_error", TruncateStatus(detail));
                }
            }
            catch (OperationCanceledException) { /* normal */ }
        }, ct);

        try
        {
            await foreach (var frame in _capture.Frames.ReadAllAsync(ct))
            {
                lastFrameAt = Environment.TickCount64;
                if (pc.connectionState is RTCPeerConnectionState.closed or RTCPeerConnectionState.failed)
                    break;

                byte[]? encoded = null;
                try
                {
                    var nowKf = Environment.TickCount64;
                    if (lastKeyframeAt == 0 || nowKf - lastKeyframeAt >= keyframeIntervalMs)
                    {
                        encoder.ForceKeyFrame();
                        lastKeyframeAt = nowKf;
                    }
                    frameIndex++;

                    var encSw = Stopwatch.StartNew();
                    try
                    {
                        encoded = encoder.EncodeBgra(frame.Width, frame.Height, frame.Bgra);
                    }
                    finally
                    {
                        // The encoder has converted the pixels into its own buffer; the
                        // pooled screen buffer can be reused for the next capture.
                        frame.Release();
                    }
                    encSw.Stop();
                    encodeMsAcc += encSw.ElapsedMilliseconds;
                    encodeCount++;
                    encWinSum += encSw.ElapsedMilliseconds;
                    encWinCount++;
                    encWinMax = Math.Max(encWinMax, encSw.ElapsedMilliseconds);
                    encTelMax = Math.Max(encTelMax, encSw.ElapsedMilliseconds);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    dropped++;
                    if (Environment.TickCount64 - lastEncodeErrorAt >= 5000)
                    {
                        lastEncodeErrorAt = Environment.TickCount64;
                        _logger.LogWarning(ex, "LiveStreamClient encode failed ({W}x{H})", frame.Width, frame.Height);
                        await WriteStatusAsync("stream_encode_error", TruncateStatus($"{ex.GetType().Name}: {ex.Message}"));
                    }
                    continue;
                }

                try
                {
                    if (encoded is { Length: > 0 })
                    {
                        // SIPSorcery: media should flow after ICE+DTLS connected.
                        // Sending while checking/failed silently drops RTP → SFU withTrack=false.
                        if (pc.connectionState != RTCPeerConnectionState.connected)
                        {
                            if (!waitingForIceLogged)
                            {
                                waitingForIceLogged = true;
                                _logger.LogWarning(
                                    "LiveStreamClient: encoded frames waiting for WebRTC connected (state={State} ice={Ice})",
                                    pc.connectionState, pc.iceConnectionState);
                                await WriteStatusAsync("stream_send_error",
                                    TruncateStatus($"waiting_pc={pc.connectionState};ice={pc.iceConnectionState}"));
                            }
                        }
                        else
                        {
                            if (waitingForIceLogged)
                            {
                                waitingForIceLogged = false;
                                encoder.ForceKeyFrame();
                                await WriteStatusAsync("stream_send_error", "");
                                _logger.LogInformation("LiveStreamClient: WebRTC connected — sending video");
                            }

                            bytesWindow += encoded.Length;
                            framesSentTel++;
                            if (frameIndex <= 3 || frameIndex % keyframeEvery == 1)
                            {
                                _logger.LogInformation(
                                    "LiveStreamClient frame#{N} encoded {Bytes} bytes ({W}x{H})",
                                    frameIndex, encoded.Length, frame.Width, frame.Height);
                            }

                            // RTP clock follows real time between frames, so playback stays smooth
                            // whatever rate the PC controller picks.
                            var nowSend = Environment.TickCount64;
                            var durMs = lastSendAt == 0 ? 1000 / Math.Max(1, currentFps) : nowSend - lastSendAt;
                            lastSendAt = nowSend;
                            frameDurationRtp = (int)Math.Clamp(durMs * 90, 90000 / 30, 90000 / 2);

                            var sendSw = Stopwatch.StartNew();
                            pc.SendVideo((uint)frameDurationRtp, encoded);
                            // Dev/QA: inject backpressure so ABR can be proven without NIC tools.
                            if (_config.StreamDebugSendDelayMs > 0)
                                await Task.Delay(_config.StreamDebugSendDelayMs, ct);
                            sendSw.Stop();
                            sendCount++;
                            if (sendSw.ElapsedMilliseconds > 80)
                                slowSends++;

                            var nowCtl = Environment.TickCount64;
                            if (nowCtl - winStart >= 2000 && encWinCount > 0)
                            {
                                var budgetMs = 1000.0 / Math.Max(1, currentFps);
                                var encAvg = encWinSum / (double)encWinCount;
                                var cap = _capture.TakeCaptureStats();
                                capTelSum += cap.AvgMs * cap.Count;
                                capTelN += cap.Count;
                                capTelMax = Math.Max(capTelMax, cap.MaxMs);
                                lastSysCpu = cpuProbe.SamplePercent();

                                // Which stage is responsible? Capture and encode run on separate
                                // threads, so each must fit the frame budget on its own.
                                var encHot = encAvg > budgetMs * 0.75;
                                var capHot = cap.Count > 0 && cap.AvgMs > budgetMs * 0.85;
                                var cpuHot = lastSysCpu >= 92;
                                var pcHot = encHot || capHot || cpuHot;
                                var pcCool = encAvg < budgetMs * 0.5
                                             && (cap.Count == 0 || cap.AvgMs < budgetMs * 0.6)
                                             && (lastSysCpu < 0 || lastSysCpu < 80);
                                bottleneck = encHot ? "encode" : capHot ? "capture" : cpuHot ? "cpu" : "none";

                                // ---- PC-performance controller (stage-aware) ----
                                //  encode slow  → faster encoder setting (only lever that helps it)
                                //  capture slow → fewer frames (sharpness kept)
                                //  CPU busy     → fewer frames (sharpness kept)
                                //  at the frame floor → lower resolution (last resort)
                                // Image quality is never lowered unless encoding is the cause.
                                pcHotWindows = pcHot ? pcHotWindows + 1 : 0;
                                pcCoolWindows = pcCool ? pcCoolWindows + 1 : 0;
                                if (pcHotWindows >= 2 && nowCtl - lastPcChangeAt >= 4000)
                                {
                                    pcHotWindows = 0;
                                    lastPcChangeAt = nowCtl;
                                    if (encHot && speedLevel < ScreenVp8Encoder.MaxSpeedLevel)
                                    {
                                        speedLevel++;
                                        encoder.SpeedLevel = speedLevel;
                                        _logger.LogInformation("LiveStreamClient encode {Ms:F0}ms/{Budget:F0}ms → encoder speed {Level}", encAvg, budgetMs, speedLevel);
                                    }
                                    else if (currentFps > 6)
                                    {
                                        currentFps--;
                                        encoder.Fps = (uint)currentFps;
                                        _capture.SetTargetFps(currentFps);
                                        _logger.LogInformation("LiveStreamClient {Stage} (enc {Enc:F0}ms cap {Cap:F0}ms cpu {Cpu}%) → fps {Fps}", bottleneck, encAvg, cap.AvgMs, lastSysCpu, currentFps);
                                    }
                                    else if (pcWidthIdx < widthTier.Length - 1)
                                    {
                                        pcWidthIdx++;
                                        _logger.LogInformation("LiveStreamClient {Stage} at frame floor → maxWidth {W}", bottleneck, widthTier[pcWidthIdx]);
                                    }
                                }
                                else if (pcCoolWindows >= 3 && nowCtl - lastPcChangeAt >= 6000)
                                {
                                    // Controlled recovery, one step, reverse order: resolution, then
                                    // frame rate, then encoder setting.
                                    pcCoolWindows = 0;
                                    if (pcWidthIdx > 0) { pcWidthIdx--; lastPcChangeAt = nowCtl; }
                                    else if (currentFps < fps)
                                    {
                                        currentFps++;
                                        encoder.Fps = (uint)currentFps;
                                        _capture.SetTargetFps(currentFps);
                                        lastPcChangeAt = nowCtl;
                                    }
                                    else if (speedLevel > 0)
                                    {
                                        speedLevel--;
                                        encoder.SpeedLevel = speedLevel;
                                        lastPcChangeAt = nowCtl;
                                    }
                                }

                                // ---- Network controller ----
                                // Missing / stale reports = "unknown", never "congested".
                                var lossFresh = nowCtl - Volatile.Read(ref _netLossAt) < 6000;
                                var loss = lossFresh ? Volatile.Read(ref _netLossPct) : -1;
                                // A slow send only counts as a network sign when the PC is not
                                // the bottleneck (a starved CPU also makes sends slow).
                                var sendBad = !pcHot && sendCount > 0 && slowSends >= Math.Max(3, sendCount * 3 / 10);
                                var netBad = loss > 5.0 || sendBad;
                                var netGood = !sendBad && (loss < 0 || loss < 1.0);
                                netBadWindows = netBad ? netBadWindows + 1 : 0;
                                netGoodWindows = netGood ? netGoodWindows + 1 : 0;
                                if (netBad)
                                {
                                    lastNetChangeAt = nowCtl;
                                    if (currentKbps > 600)
                                    {
                                        currentKbps = (uint)Math.Max(500, currentKbps * 3 / 4);
                                        encoder.TargetKbps = currentKbps;
                                        _logger.LogInformation("LiveStreamClient network (loss={Loss:F1}% slowSends={Slow}/{N}) → bitrate {Kbps}kbps", loss, slowSends, sendCount, currentKbps);
                                    }
                                    else if (netBadWindows >= 3 && netWidthIdx < widthTier.Length - 1)
                                    {
                                        netBadWindows = 0;
                                        netWidthIdx++;
                                        _logger.LogInformation("LiveStreamClient network still congested → maxWidth {W}", widthTier[netWidthIdx]);
                                    }
                                }
                                else if (netGoodWindows >= 3 && nowCtl - lastNetChangeAt >= 6000)
                                {
                                    netGoodWindows = 0;
                                    lastNetChangeAt = nowCtl;
                                    if (netWidthIdx > 0) netWidthIdx--;
                                    else if (currentKbps < targetKbps)
                                    {
                                        currentKbps = Math.Min(targetKbps, currentKbps + (uint)Math.Max(250, currentKbps / 5));
                                        encoder.TargetKbps = currentKbps;
                                    }
                                }

                                // Resolution = the stricter of the two controllers.
                                var wantIdx = Math.Max(pcWidthIdx, netWidthIdx);
                                if (wantIdx != appliedWidthIdx)
                                {
                                    appliedWidthIdx = wantIdx;
                                    _capture.SetMaxWidthOverride(wantIdx == 0 ? 0 : widthTier[wantIdx]);
                                }
                                limitReason = speedLevel > 0 || currentFps < fps || pcWidthIdx > 0
                                    ? (currentKbps < targetKbps || netWidthIdx > 0 ? "pc+network" : "pc")
                                    : (currentKbps < targetKbps || netWidthIdx > 0 ? "network" : "none");

                                if (loss > 5.0 || sendBad)
                                    bottleneck = bottleneck == "none" ? "network" : bottleneck + "+network";

                                winStart = nowCtl;
                                encWinSum = 0;
                                encWinCount = 0;
                                encWinMax = 0;
                                sendCount = 0;
                                slowSends = 0;
                            }
                        }
                    }
                    else
                    {
                        dropped++;
                    }

                    var elapsed = Environment.TickCount64 - windowStarted;
                    if (elapsed >= 5000)
                    {
                        var kbpsOut = bytesWindow * 8.0 / elapsed;
                        _logger.LogInformation(
                            "LiveStreamClient encode stats: ~{Kbps:F0}kbps out, target={Target}kbps, frame={W}x{H}, frames={N}, drops={D}, encodeAvgMs={Enc:F1}, pc={Pc}",
                            kbpsOut, currentKbps, frame.Width, frame.Height, frameIndex, dropped,
                            encodeCount > 0 ? encodeMsAcc / (double)encodeCount : 0,
                            pc.connectionState);
                        bytesWindow = 0;
                        windowStarted = Environment.TickCount64;
                    }

                    if (Environment.TickCount64 - lastTelemetryAt >= 10_000)
                    {
                        lastTelemetryAt = Environment.TickCount64;
                        var sendKbps = bytesWindow > 0 && elapsed > 0
                            ? (int)(bytesWindow * 8.0 / Math.Max(1, Environment.TickCount64 - windowStarted + elapsed))
                            : (int)(pc.connectionState == RTCPeerConnectionState.connected ? currentKbps : 0);
                        await WriteStatusAsync("stream_selected_bitrate_kbps", currentKbps.ToString());
                        await WriteStatusAsync("stream_send_kbps", sendKbps.ToString());
                        await WriteStatusAsync("stream_encode_ms",
                            encodeCount > 0 ? ((int)(encodeMsAcc / encodeCount)).ToString() : "0");
                        await WriteStatusAsync("stream_dropped_frames", dropped.ToString());
                        await WriteStatusAsync("stream_capture_ms", capTelN > 0 ? ((int)(capTelSum / capTelN)).ToString() : _capture.LastCaptureMs.ToString());
                        await WriteStatusAsync("stream_capture_ms_max", capTelMax.ToString());
                        await WriteStatusAsync("stream_encode_ms_max", encTelMax.ToString());
                        await WriteStatusAsync("stream_fps_actual", (framesSentTel / 10.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
                        await WriteStatusAsync("stream_bottleneck", bottleneck);
                        await WriteStatusAsync("stream_cpu_pct", lastSysCpu < 0 ? "" : lastSysCpu.ToString());
                        var allocNow = GC.GetTotalAllocatedBytes();
                        await WriteStatusAsync("stream_alloc_mb_s", ((allocNow - allocAtTel) / 1048576.0 / 10.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
                        allocAtTel = allocNow;
                        using (var self = Process.GetCurrentProcess())
                            await WriteStatusAsync("stream_mem_mb", (self.PrivateMemorySize64 / 1048576).ToString());
                        capTelSum = 0;
                        capTelN = 0;
                        capTelMax = 0;
                        encTelMax = 0;
                        framesSentTel = 0;
                        await WriteStatusAsync("stream_fps_target", currentFps.ToString());
                        await WriteStatusAsync("stream_encode_speed", speedLevel.ToString());
                        await WriteStatusAsync("stream_max_width", widthTier[appliedWidthIdx].ToString());
                        await WriteStatusAsync("stream_limit_reason", limitReason);
                        var lossNow = Environment.TickCount64 - Volatile.Read(ref _netLossAt) < 15000 ? Volatile.Read(ref _netLossPct) : -1;
                        await WriteStatusAsync("stream_rtcp_loss_pct", lossNow < 0 ? "" : lossNow.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
                        await WriteStatusAsync("stream_pc_state", pc.connectionState.ToString());
                        await WriteStatusAsync("stream_ice_state", pc.iceConnectionState.ToString());
                        encodeMsAcc = 0;
                        encodeCount = 0;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    dropped++;
                    if (Environment.TickCount64 - lastEncodeErrorAt >= 5000)
                    {
                        lastEncodeErrorAt = Environment.TickCount64;
                        _logger.LogWarning(ex, "LiveStreamClient send failed");
                        await WriteStatusAsync("stream_send_error", TruncateStatus($"{ex.GetType().Name}: {ex.Message}"));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            pc.OnReceiveReport -= OnRtcp;
            _capture.SetTargetFps(fps);
            try { await stallWatch; } catch { /* cancelled */ }
        }
    }

    // Latest network loss for the network controller: server net_stats or RTCP (-1 = unknown).
    private double _netLossPct = -1;
    private long _netLossAt;

    /// <summary>Whole-PC CPU % between two calls (Windows GetSystemTimes); -1 elsewhere.</summary>
    private sealed class SystemCpuProbe
    {
        private long _idle, _kernel, _user;
        private bool _primed;

        public int SamplePercent()
        {
            if (!OperatingSystem.IsWindows() || !GetSystemTimes(out var idle, out var kernel, out var user))
                return -1;
            if (!_primed)
            {
                (_idle, _kernel, _user, _primed) = (idle, kernel, user, true);
                return -1;
            }
            var dIdle = idle - _idle;
            var dTotal = (kernel - _kernel) + (user - _user); // kernel time includes idle
            (_idle, _kernel, _user) = (idle, kernel, user);
            return dTotal <= 0 ? -1 : (int)Math.Clamp(100.0 * (dTotal - dIdle) / dTotal, 0, 100);
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    }

    private static string TruncateStatus(string value) =>
        value.Length <= 180 ? value : value[..177] + "...";

    private async Task WriteStatusAsync(string key, string value)
    {
        try { await _store.SetStatusAsync(key, value, CancellationToken.None); }
        catch (Exception ex) { _logger.LogDebug(ex, "LiveStreamClient status write {Key} failed", key); }
    }

    private async Task StopMediaAsync(
        RTCPeerConnection? pc,
        ScreenVp8Encoder? encoder,
        CancellationTokenSource? mediaCts,
        Task? mediaPump)
    {
        try { mediaCts?.Cancel(); } catch { /* ignored */ }
        if (mediaPump is not null)
        {
            try { await mediaPump; } catch { /* ignored */ }
        }
        try { mediaCts?.Dispose(); } catch { /* ignored */ }
        try { encoder?.Dispose(); } catch { /* ignored */ }
        try { pc?.close(); } catch { /* ignored */ }
        try { pc?.Dispose(); } catch { /* ignored */ }
        _capture.SetMaxWidthOverride(0);
    }

    private async Task SendHelloAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var monitors = _capture.GetMonitors();
        var hello = JsonSerializer.Serialize(new
        {
            type = "hello",
            platform = OperatingSystem.IsWindows() ? "windows"
                : OperatingSystem.IsLinux() ? "linux" : "macos",
            streamAvailable = _capture.StreamAvailable,
            version = AppInfo.Version,
            selectedMonitor = _capture.SelectedMonitorIndex,
            monitors = monitors.Select(m => new
            {
                index = m.Index,
                name = m.Name,
                width = m.Width,
                height = m.Height,
                isPrimary = m.IsPrimary,
            }).ToArray(),
        }, JsonOpts);
        await ws.SendAsync(Encoding.UTF8.GetBytes(hello), WebSocketMessageType.Text, true, ct);
    }

    private static List<RTCIceServer> ParseIceServers(JsonElement root)
    {
        var list = new List<RTCIceServer>();
        if (!root.TryGetProperty("iceServers", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            list.Add(new RTCIceServer { urls = "stun:stun.l.google.com:19302" });
            return list;
        }

        foreach (var el in arr.EnumerateArray())
        {
            var urls = new List<string>();
            if (el.TryGetProperty("urls", out var urlsEl))
            {
                if (urlsEl.ValueKind == JsonValueKind.String)
                    urls.Add(urlsEl.GetString()!);
                else if (urlsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var u in urlsEl.EnumerateArray())
                    {
                        var s = u.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                            urls.Add(s);
                    }
                }
            }
            if (urls.Count == 0)
                continue;

            var server = new RTCIceServer { urls = string.Join(",", urls) };
            if (el.TryGetProperty("username", out var user) && user.ValueKind == JsonValueKind.String)
                server.username = user.GetString();
            if (el.TryGetProperty("credential", out var cred) && cred.ValueKind == JsonValueKind.String)
                server.credential = cred.GetString();
            list.Add(server);
        }

        if (list.Count == 0)
            list.Add(new RTCIceServer { urls = "stun:stun.l.google.com:19302" });
        return list;
    }

    private static RTCIceCandidateInit? BuildRemoteIce(JsonElement root)
    {
        if (!root.TryGetProperty("candidate", out var candProp))
            return null;
        var candidate = candProp.GetString();
        if (string.IsNullOrWhiteSpace(candidate))
            return null;

        var init = new RTCIceCandidateInit { candidate = candidate };
        if (root.TryGetProperty("sdpMid", out var mid) && mid.ValueKind == JsonValueKind.String)
            init.sdpMid = mid.GetString();
        if (root.TryGetProperty("sdpMLineIndex", out var mline) && mline.ValueKind == JsonValueKind.Number)
            init.sdpMLineIndex = (ushort)mline.GetInt32();

        return init;
    }

    private static string? BuildWsUrl(string? serverUrl)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
            return null;
        if (!Uri.TryCreate(serverUrl.TrimEnd('/'), UriKind.Absolute, out var uri))
            return null;
        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
            Path = "/api/v1/live-stream/push",
            Query = string.Empty,
        };
        return builder.Uri.ToString();
    }
}
