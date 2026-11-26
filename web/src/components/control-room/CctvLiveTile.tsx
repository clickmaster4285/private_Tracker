'use client';

import { useCallback, useEffect, useRef, useState } from 'react';
import { Cctv, Loader2, Maximize2, Minimize2, RefreshCw, VideoOff } from 'lucide-react';
import { cctvLiveApi, type CctvCamera, type IceServerConfig } from '@/lib/api';
import { useVideoFps } from '@/hooks/use-video-fps';

type TileState = 'connecting' | 'live' | 'error';

/** Wait for ICE gathering so the offer carries every candidate (the server is non-trickle). */
function waitForIce(pc: RTCPeerConnection, ms: number) {
  if (pc.iceGatheringState === 'complete') return Promise.resolve();
  return new Promise<void>((resolve) => {
    const t = setTimeout(resolve, ms);
    pc.addEventListener('icegatheringstatechange', () => {
      if (pc.iceGatheringState === 'complete') {
        clearTimeout(t);
        resolve();
      }
    });
  });
}

/**
 * Live video of one CCTV camera. The server pulls the camera's RTSP stream and serves it
 * over WebRTC; this tile retries on its own when the stream drops.
 */
export function CctvLiveTile({ camera, iceServers }: { camera: CctvCamera; iceServers: IceServerConfig[] }) {
  const videoRef = useRef<HTMLVideoElement | null>(null);
  const tileRef = useRef<HTMLDivElement | null>(null);
  const [state, setState] = useState<TileState>('connecting');
  const [error, setError] = useState('');
  const [attempt, setAttempt] = useState(0);
  const [isFullscreen, setIsFullscreen] = useState(false);
  const fps = useVideoFps(videoRef, state === 'live');

  useEffect(() => {
    let cancelled = false;
    let sessionId = '';
    let retry: ReturnType<typeof setTimeout> | undefined;
    const pc = new RTCPeerConnection({ iceServers: iceServers as RTCIceServer[] });
    const fail = (msg: string, again = true, wait = 15_000) => {
      if (cancelled) return;
      setState('error');
      setError(msg);
      if (!again) return;
      if (retry) clearTimeout(retry);
      retry = setTimeout(() => setAttempt((a) => a + 1), wait);
    };

    pc.addTransceiver('video', { direction: 'recvonly' });
    pc.ontrack = (ev) => {
      const v = videoRef.current;
      if (!v) return;
      v.srcObject = ev.streams[0] ?? new MediaStream([ev.track]);
      void v.play().catch(() => {});
    };
    pc.onconnectionstatechange = () => {
      if (cancelled) return;
      if (pc.connectionState === 'connected') {
        if (retry) clearTimeout(retry);
        setState('live');
        return;
      }
      // The server closes the session when the NVR address or login changes. Reconnect
      // quickly so the next pull uses the saved host. A failed watch still waits 15s.
      if (pc.connectionState === 'failed' || pc.connectionState === 'disconnected' || pc.connectionState === 'closed') {
        fail('Connection lost — retrying…', true, 1000);
      }
    };

    (async () => {
      try {
        setState('connecting');
        setError('');
        await pc.setLocalDescription(await pc.createOffer());
        await waitForIce(pc, 2500);
        if (cancelled) return;
        const res = await cctvLiveApi.watch(camera.id, pc.localDescription?.sdp ?? '');
        sessionId = res.sessionId;
        if (cancelled) {
          cctvLiveApi.close(sessionId);
          return;
        }
        await pc.setRemoteDescription({ type: 'answer', sdp: res.sdp });
      } catch (e) {
        fail(e instanceof Error ? e.message : String(e));
      }
    })();

    return () => {
      cancelled = true;
      if (retry) clearTimeout(retry);
      if (sessionId) cctvLiveApi.close(sessionId);
      pc.close();
      if (videoRef.current) videoRef.current.srcObject = null;
    };
  }, [camera.id, iceServers, attempt]);

  useEffect(() => {
    const onFs = () => setIsFullscreen(document.fullscreenElement === tileRef.current);
    document.addEventListener('fullscreenchange', onFs);
    return () => document.removeEventListener('fullscreenchange', onFs);
  }, []);

  const toggleFullscreen = useCallback(async () => {
    const el = tileRef.current;
    if (!el) return;
    try {
      if (document.fullscreenElement) await document.exitFullscreen();
      else await el.requestFullscreen();
    } catch {
      /* browser may deny fullscreen */
    }
  }, []);

  const live = state === 'live' && fps != null;

  return (
    <div ref={tileRef} className="group relative h-full w-full min-h-0 rounded-lg border border-border bg-black overflow-hidden">
      <video ref={videoRef} autoPlay muted playsInline className="absolute inset-0 h-full w-full object-contain" />

      <div className="absolute top-2 left-2 right-2 z-10 flex items-start justify-between gap-2 pointer-events-none">
        <div className="min-w-0 rounded-md bg-black/60 px-2 py-1">
          <p className="text-xs font-medium text-white truncate flex items-center gap-1">
            <Cctv className="w-3 h-3 shrink-0" /> {camera.name}
          </p>
          <p className="text-[10px] text-white/70 truncate">
            {camera.siteName} · {camera.nvrName}
          </p>
        </div>
        <div className="flex items-center gap-1 pointer-events-auto">
          {live && (
            <>
              <span className="inline-flex items-center gap-1 px-1.5 py-0.5 rounded bg-sky-600/90 text-white text-[10px] font-medium">
                LIVE CCTV
              </span>
              <span className="inline-flex items-center px-1.5 py-0.5 rounded bg-black/70 text-white text-[10px] font-medium tabular-nums">
                {fps} FPS
              </span>
            </>
          )}
          <button
            type="button"
            onClick={toggleFullscreen}
            className={`p-1 rounded bg-black/70 text-white transition-opacity ${isFullscreen ? '' : 'opacity-0 group-hover:opacity-100'}`}
            title={isFullscreen ? 'Exit full screen' : 'Full screen'}
          >
            {isFullscreen ? <Minimize2 className="w-3.5 h-3.5" /> : <Maximize2 className="w-3.5 h-3.5" />}
          </button>
        </div>
      </div>

      {!live && (
        <div className="absolute inset-0 flex flex-col items-center justify-center gap-2 text-white/80 px-4 text-center">
          {state === 'error' ? (
            <>
              <VideoOff className="w-6 h-6" />
              <p className="text-xs max-w-xs">{error || 'Camera unavailable'}</p>
              <button
                type="button"
                onClick={() => setAttempt((a) => a + 1)}
                className="inline-flex items-center gap-1 text-[11px] px-2 py-1 rounded bg-white/10 hover:bg-white/20"
              >
                <RefreshCw className="w-3 h-3" /> Retry
              </button>
            </>
          ) : (
            <>
              <Loader2 className="w-6 h-6 animate-spin" />
              <p className="text-xs">Connecting to camera…</p>
            </>
          )}
        </div>
      )}
    </div>
  );
}
