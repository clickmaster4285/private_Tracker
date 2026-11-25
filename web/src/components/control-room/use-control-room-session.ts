'use client';

import { useCallback, useEffect, useRef, useState } from 'react';
import {
  controlRoomApi,
  ControlRoomFullError,
  ControlRoomKickedError,
  type ControlRoomViewer,
  type IceServerConfig,
} from '@/lib/api';

export type SeatStatus = 'joining' | 'in' | 'full' | 'kicked' | 'forbidden' | 'error';

const HEARTBEAT_MS = 5_000;

/**
 * Holds one control room seat: join on mount, heartbeat every 5 s, free the seat on unmount /
 * tab close. The server limits the room (2 by default); an admin can take a user's seat,
 * which this hook reports as status "kicked" (reason "admin_priority").
 */
export function useControlRoomSession() {
  const [status, setStatus] = useState<SeatStatus>('joining');
  const [viewers, setViewers] = useState<ControlRoomViewer[]>([]);
  const [maxViewers, setMaxViewers] = useState(2);
  const [kickReason, setKickReason] = useState('');
  const [error, setError] = useState('');
  const [iceServers, setIceServers] = useState<IceServerConfig[]>([]);
  const [attempt, setAttempt] = useState(0);
  const sessionRef = useRef('');

  useEffect(() => {
    let cancelled = false;
    let timer: ReturnType<typeof setInterval> | undefined;

    const leave = () => {
      if (sessionRef.current) {
        controlRoomApi.leave(sessionRef.current);
        sessionRef.current = '';
      }
    };

    (async () => {
      setStatus('joining');
      try {
        const res = await controlRoomApi.join();
        if (cancelled) {
          controlRoomApi.leave(res.sessionId);
          return;
        }
        sessionRef.current = res.sessionId;
        setViewers(res.viewers);
        setMaxViewers(res.maxViewers);
        setIceServers(res.iceServers ?? []);
        setStatus('in');
        timer = setInterval(async () => {
          try {
            const hb = await controlRoomApi.heartbeat(res.sessionId);
            if (!cancelled) {
              setViewers(hb.viewers);
              setMaxViewers(hb.maxViewers);
            }
          } catch (e) {
            if (cancelled) return;
            if (e instanceof ControlRoomKickedError) {
              if (timer) clearInterval(timer);
              sessionRef.current = '';
              if (e.reason === 'expired') {
                setAttempt((a) => a + 1); // e.g. API restarted: take the seat again
              } else {
                setKickReason(e.reason);
                setStatus('kicked');
              }
            }
            // network blips: keep trying; the seat survives 30 s without a heartbeat
          }
        }, HEARTBEAT_MS);
      } catch (e) {
        if (cancelled) return;
        if (e instanceof ControlRoomFullError) {
          setViewers(e.state.viewers ?? []);
          setMaxViewers(e.state.maxViewers ?? 2);
          setStatus('full');
        } else if ((e as { status?: number }).status === 403) {
          setStatus('forbidden');
        } else {
          setError(e instanceof Error ? e.message : String(e));
          setStatus('error');
        }
      }
    })();

    window.addEventListener('pagehide', leave);
    return () => {
      cancelled = true;
      if (timer) clearInterval(timer);
      window.removeEventListener('pagehide', leave);
      leave();
    };
  }, [attempt]);

  const retry = useCallback(() => setAttempt((a) => a + 1), []);
  return { status, viewers, maxViewers, kickReason, error, iceServers, retry };
}
