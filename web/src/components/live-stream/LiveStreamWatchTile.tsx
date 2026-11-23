'use client';

import { useCallback, useEffect, useRef, useState } from 'react';
import {
  Loader2,
  Monitor,
  WifiOff,
  ShieldAlert,
  Circle,
  X,
  Maximize2,
  Minimize2,
  Camera,
  Columns2,
  ScanEye,
} from 'lucide-react';
import type { LiveStreamEmployee } from '@/lib/api';
import { useLiveStreamSocket } from '@/lib/useLiveStreamSocket';
import { useVideoFps } from '@/hooks/use-video-fps';

function isSplitMonitor(name: string): boolean {
  const n = name.toLowerCase();
  return n.includes('screen + webcam') || n.includes('screen+webcam') || n.includes('split');
}

/** Webcam with the live ScreenGuard detection drawn on it (phone / P01 boxes, alert banner). */
function isGuardMonitor(name: string): boolean {
  return name.toLowerCase().includes('screenguard');
}

function isWebcamOnlyMonitor(name: string): boolean {
  if (isSplitMonitor(name)) return false;
  const n = name.toLowerCase();
  return n.includes('webcam') || n.includes('camera');
}

export function LiveStreamWatchTile({
  emp,
  employeeId,
  onClose,
}: {
  emp: LiveStreamEmployee | null;
  employeeId: string;
  onClose: () => void;
}) {
  const videoRef = useRef<HTMLVideoElement | null>(null);
  const tileRef = useRef<HTMLDivElement | null>(null);
  const [isFullscreen, setIsFullscreen] = useState(false);
  const socket = useLiveStreamSocket(employeeId, videoRef);
  const fps = useVideoFps(videoRef, socket.status === 'live');

  const splitMonitor = socket.monitors.find((m) => isSplitMonitor(m.name));
  const webcamMonitor = socket.monitors.find((m) => isWebcamOnlyMonitor(m.name));
  const guardMonitor = socket.monitors.find((m) => isGuardMonitor(m.name));
  const screenMonitors = socket.monitors.filter(
    (m) => !isSplitMonitor(m.name) && !isWebcamOnlyMonitor(m.name) && !isGuardMonitor(m.name)
  );
  const isSplitSelected =
    splitMonitor != null && socket.selectedMonitor === splitMonitor.index;
  const isWebcamSelected =
    webcamMonitor != null && socket.selectedMonitor === webcamMonitor.index;
  const isGuardSelected =
    guardMonitor != null && socket.selectedMonitor === guardMonitor.index;
  const isScreenSelected = !isSplitSelected && !isWebcamSelected && !isGuardSelected;

  // ontrack alone is not enough (SFU empty track → black + — FPS). LIVE only
  // when decoded FPS is measured.
  const isReallyLive =
    socket.status === 'live' && socket.clientConnected && fps != null;
  const isOffline =
    socket.status === 'offline' ||
    (!!emp && !emp.online && !socket.clientConnected);

  useEffect(() => {
    const onFs = () => {
      setIsFullscreen(document.fullscreenElement === tileRef.current);
    };
    document.addEventListener('fullscreenchange', onFs);
    return () => document.removeEventListener('fullscreenchange', onFs);
  }, []);

  const toggleFullscreen = useCallback(async () => {
    const el = tileRef.current;
    if (!el) return;
    try {
      if (document.fullscreenElement === el) {
        await document.exitFullscreen();
      } else if (document.fullscreenElement) {
        await document.exitFullscreen();
        await el.requestFullscreen();
      } else {
        await el.requestFullscreen();
      }
    } catch {
      /* browser may deny fullscreen */
    }
  }, []);

  const liveBadge = isGuardSelected ? (
    <span
      className="inline-flex items-center gap-1 px-1.5 py-0.5 rounded bg-amber-600/90 text-white text-[10px] font-medium"
      title="Live ScreenGuard detection on the webcam"
    >
      <ScanEye className="w-2.5 h-2.5" />
      LIVE GUARD
    </span>
  ) : isSplitSelected ? (
    <span
      className="inline-flex items-center gap-1 px-1.5 py-0.5 rounded bg-violet-600/90 text-white text-[10px] font-medium"
      title="Watching screen with webcam inset"
    >
      <Columns2 className="w-2.5 h-2.5" />
      LIVE SPLIT
    </span>
  ) : isWebcamSelected ? (
    <span
      className="inline-flex items-center gap-1 px-1.5 py-0.5 rounded bg-emerald-600/90 text-white text-[10px] font-medium"
      title="Watching live webcam"
    >
      <Camera className="w-2.5 h-2.5" />
      LIVE CAM
    </span>
  ) : (
    <span
      className="inline-flex items-center gap-1 px-1.5 py-0.5 rounded bg-red-500/90 text-white text-[10px] font-medium"
      title="Watching live screen"
    >
      <Circle className="w-1.5 h-1.5 fill-current" />
      LIVE SCREEN
    </span>
  );

  return (
    <div
      ref={tileRef}
      className="group relative h-full w-full min-h-0 rounded-lg border border-border bg-black overflow-hidden flex flex-col [:fullscreen]:h-screen [:fullscreen]:w-screen [:fullscreen]:rounded-none [:fullscreen]:border-0"
    >
      <div className="absolute top-2 left-2 right-2 z-10 flex items-start justify-between gap-2 pointer-events-none">
        <div className="min-w-0 rounded-md bg-black/60 px-2 py-1 pointer-events-auto">
          <p className="text-xs font-medium text-white truncate">
            {emp?.name ?? employeeId}
          </p>
          <p className="text-[10px] text-white/70 truncate">{employeeId}</p>
        </div>
        <div className="flex items-center gap-1 pointer-events-auto">
          {isReallyLive && (
            <>
              {liveBadge}
              <span
                className="inline-flex items-center px-1.5 py-0.5 rounded bg-black/70 text-white text-[10px] font-medium tabular-nums"
                title="Decoded display frame rate"
              >
                {fps != null ? `${fps} FPS` : '— FPS'}
              </span>
            </>
          )}
          {isOffline && (
            <span className="inline-flex items-center gap-1 px-1.5 py-0.5 rounded bg-zinc-600/90 text-white text-[10px] font-medium">
              <WifiOff className="w-3 h-3" />
              Offline
            </span>
          )}
          <div
            className={`flex items-center gap-1 transition-opacity ${
              isFullscreen
                ? 'opacity-100'
                : 'opacity-0 pointer-events-none group-hover:opacity-100 group-hover:pointer-events-auto focus-within:opacity-100 focus-within:pointer-events-auto'
            }`}
          >
            {emp &&
              socket.clientConnected &&
              (splitMonitor != null || webcamMonitor != null || guardMonitor != null) && (
                <div
                  className="flex items-center rounded bg-black/70 border border-white/20 p-0.5"
                  role="group"
                  aria-label="Stream source"
                >
                  {splitMonitor != null && (
                    <button
                      type="button"
                      onClick={() => socket.selectMonitor(splitMonitor.index)}
                      className={`inline-flex items-center gap-1 px-1.5 py-0.5 rounded text-[10px] font-medium transition-colors ${
                        isSplitSelected
                          ? 'bg-violet-600 text-white font-semibold shadow-sm'
                          : 'text-white/70 hover:text-white hover:bg-white/10'
                      }`}
                      title="Big screen with a small webcam in the corner"
                      aria-pressed={isSplitSelected}
                    >
                      <Columns2 className="w-3 h-3" />
                      <span>Split</span>
                    </button>
                  )}
                  {webcamMonitor != null && (
                    <button
                      type="button"
                      onClick={() => socket.selectMonitor(webcamMonitor.index)}
                      className={`inline-flex items-center gap-1 px-1.5 py-0.5 rounded text-[10px] font-medium transition-colors ${
                        isWebcamSelected
                          ? 'bg-emerald-600 text-white font-semibold shadow-sm'
                          : 'text-white/70 hover:text-white hover:bg-white/10'
                      }`}
                      title="Switch to employee live webcam"
                      aria-pressed={isWebcamSelected}
                    >
                      <Camera className="w-3 h-3" />
                      <span>Cam</span>
                    </button>
                  )}
                  {guardMonitor != null && (
                    <button
                      type="button"
                      onClick={() => socket.selectMonitor(guardMonitor.index)}
                      className={`inline-flex items-center gap-1 px-1.5 py-0.5 rounded text-[10px] font-medium transition-colors ${
                        isGuardSelected
                          ? 'bg-amber-600 text-white font-semibold shadow-sm'
                          : 'text-white/70 hover:text-white hover:bg-white/10'
                      }`}
                      title="Live ScreenGuard detection: phone boxes, P01 face, alert banner on the webcam"
                      aria-pressed={isGuardSelected}
                    >
                      <ScanEye className="w-3 h-3" />
                      <span>Guard</span>
                    </button>
                  )}
                  <button
                    type="button"
                    onClick={() => {
                      const target = screenMonitors[0]?.index ?? 0;
                      socket.selectMonitor(target);
                    }}
                    className={`inline-flex items-center gap-1 px-1.5 py-0.5 rounded text-[10px] font-medium transition-colors ${
                      isScreenSelected
                        ? 'bg-blue-600 text-white font-semibold shadow-sm'
                        : 'text-white/70 hover:text-white hover:bg-white/10'
                    }`}
                    title="Switch to employee desktop screen"
                    aria-pressed={isScreenSelected}
                  >
                    <Monitor className="w-3 h-3" />
                    <span>Screen</span>
                  </button>
                </div>
              )}
            {emp &&
              socket.clientConnected &&
              isScreenSelected &&
              screenMonitors.length > 1 && (
                <select
                  value={socket.selectedMonitor}
                  onChange={(e) => socket.selectMonitor(Number(e.target.value))}
                  className="h-6 max-w-[7rem] rounded border border-white/20 bg-black/70 px-1 text-[10px] text-white"
                  title="Select display screen"
                >
                  {screenMonitors.map((m) => (
                    <option key={m.index} value={m.index}>
                      {m.name || `Display ${m.index + 1}`}
                    </option>
                  ))}
                </select>
              )}
            {emp &&
              socket.clientConnected &&
              splitMonitor == null &&
              webcamMonitor == null &&
              guardMonitor == null &&
              socket.monitors.length > 1 && (
                <select
                  value={socket.selectedMonitor}
                  onChange={(e) => socket.selectMonitor(Number(e.target.value))}
                  className="h-6 max-w-[9rem] rounded border border-white/20 bg-black/70 px-1 text-[10px] text-white"
                >
                  {socket.monitors.map((m) => (
                    <option key={m.index} value={m.index}>
                      {m.name || `Display ${m.index + 1}`}
                    </option>
                  ))}
                </select>
              )}
            {!isFullscreen && (
              <button
                type="button"
                onClick={onClose}
                className="h-6 w-6 inline-flex items-center justify-center rounded bg-black/60 text-white hover:bg-black/80"
                title="Remove"
              >
                <X className="w-3.5 h-3.5" />
              </button>
            )}
          </div>
          {/* Always visible (not hover-only) so the big view is easy to find. */}
          <button
            type="button"
            onClick={toggleFullscreen}
            className="h-7 px-2 inline-flex items-center gap-1 justify-center rounded bg-black/70 text-white text-[11px] font-medium hover:bg-black/90 border border-white/20"
            title={isFullscreen ? 'Exit full screen (Esc)' : 'Full screen (or double-click the screen)'}
            aria-label={isFullscreen ? 'Exit fullscreen' : 'Fullscreen'}
          >
            {isFullscreen ? <Minimize2 className="w-3.5 h-3.5" /> : <Maximize2 className="w-3.5 h-3.5" />}
            <span className="hidden sm:inline">{isFullscreen ? 'Exit' : 'Full screen'}</span>
          </button>
        </div>
      </div>

      <div className="flex-1 relative min-h-0 bg-black" onDoubleClick={toggleFullscreen}>
        {/*
          Always fill the tile (inset-0 + w/h full). object-contain keeps the whole
          desktop visible with letterboxing — without this, intrinsic video size
          made some employees look "fullscreen" and others tiny/partial.
        */}
        <video
          ref={videoRef}
          autoPlay
          playsInline
          muted
          className={`absolute inset-0 h-full w-full object-contain ${
            socket.status === 'live' && socket.clientConnected ? 'block' : 'hidden'
          }`}
        />
        <WatchOverlay emp={emp} socket={socket} hasFrames={fps != null} />
      </div>
    </div>
  );
}

function WatchOverlay({
  emp,
  socket,
  hasFrames,
}: {
  emp: LiveStreamEmployee | null;
  socket: ReturnType<typeof useLiveStreamSocket>;
  hasFrames: boolean;
}) {
  if (!emp) {
    return (
      <EmptyPane
        icon={Monitor}
        title="Unknown employee"
        body="This employee is no longer in the list."
      />
    );
  }
  // Presence / publisher gone beats a sticky SFU ontrack (was showing LIVE on black tiles).
  if (
    socket.status === 'offline' ||
    (!emp.online && !socket.clientConnected)
  ) {
    return (
      <EmptyPane
        icon={WifiOff}
        title="Employee offline"
        body="WS connection is down. Preview starts automatically when the desktop client reconnects."
      />
    );
  }
  if (
    socket.status === 'unavailable' ||
    (socket.clientConnected && !socket.streamAvailable && socket.status !== 'live')
  ) {
    return (
      <EmptyPane
        icon={Monitor}
        title="Stream unavailable"
        body="Screen capture is not available on this OS (Windows-only for WebRTC publish)."
      />
    );
  }
  if (socket.status === 'error') {
    return (
      <EmptyPane
        icon={ShieldAlert}
        title="Connection error"
        body={socket.error || 'Could not open the WebRTC watch session.'}
      />
    );
  }
  if (socket.status === 'live' && hasFrames) return null;
  if (socket.status === 'live' && !hasFrames) {
    return (
      <div className="absolute inset-0 flex flex-col items-center justify-center gap-2 text-muted-foreground px-4 text-center">
        <Loader2 className="w-5 h-5 animate-spin" />
        <p className="text-xs font-medium text-foreground">Waiting for video frames…</p>
      </div>
    );
  }
  return (
    <div className="absolute inset-0 flex flex-col items-center justify-center gap-2 text-muted-foreground px-4 text-center">
      <Loader2 className="w-5 h-5 animate-spin" />
      <p className="text-xs font-medium text-foreground">
        {socket.clientConnected
          ? 'Starting WebRTC stream…'
          : emp.wsConnected
            ? 'Waiting for stream client…'
            : 'Waiting for desktop client…'}
      </p>
    </div>
  );
}

export function LiveStreamEmptyPane({
  icon: Icon,
  title,
  body,
}: {
  icon: typeof Monitor;
  title: string;
  body: string;
}) {
  return (
    <div className="absolute inset-0 flex flex-col items-center justify-center gap-2 px-6 text-center">
      <Icon className="w-8 h-8 text-muted-foreground/60" />
      <p className="text-sm font-medium text-foreground">{title}</p>
      <p className="text-xs text-muted-foreground max-w-sm">{body}</p>
    </div>
  );
}

function EmptyPane(props: {
  icon: typeof Monitor;
  title: string;
  body: string;
}) {
  return <LiveStreamEmptyPane {...props} />;
}
