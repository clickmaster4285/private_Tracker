'use client';

import { useEffect } from 'react';
import { sessionsApi } from '@/lib/api';

function resolveWsBase(): string {
  const fromEnv = process.env.NEXT_PUBLIC_WS_URL?.trim();
  if (fromEnv) return fromEnv.replace(/\/$/, '');
  if (typeof window !== 'undefined') {
    const proto = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
    if (window.location.port === '3000') return `${proto}//${window.location.hostname}:8080`;
    return `${proto}//${window.location.host}`;
  }
  return 'ws://localhost:8080';
}

/**
 * Keeps this browser tab connected to GET /api/v1/auth/session-events. When an admin logs
 * this session out (Settings → Active Sessions), the account is suspended / deleted, or the
 * user logs out in another tab, the server pushes {"type":"logged_out"} and the tab goes to
 * /login straight away. The open socket is also what marks the session "online".
 *
 * Even without the socket a revoked session is refused on its next API call (401).
 */
export function useSessionEvents(enabled: boolean) {
  useEffect(() => {
    if (!enabled) return;
    let ws: WebSocket | null = null;
    let cancelled = false;
    let retry = 0;
    let reconnect: ReturnType<typeof setTimeout> | null = null;

    const loggedOut = (reason?: string) => {
      cancelled = true;
      if (typeof window === 'undefined' || window.location.pathname.startsWith('/login')) return;
      const q = new URLSearchParams({ ended: reason || 'admin' });
      window.location.replace(`/login?${q.toString()}`);
    };

    const schedule = () => {
      if (cancelled) return;
      const delay = Math.min(30_000, 1_000 * 2 ** retry++);
      reconnect = setTimeout(connect, delay);
    };

    async function connect() {
      if (cancelled) return;
      try {
        // A 401 here goes through the normal refresh → /login path in request().
        const { ticket } = await sessionsApi.ticket();
        if (cancelled) return;
        ws = new WebSocket(`${resolveWsBase()}/api/v1/auth/session-events?ticket=${encodeURIComponent(ticket)}`);
        ws.onopen = () => {
          retry = 0;
        };
        ws.onmessage = (e) => {
          try {
            const msg = JSON.parse(String(e.data));
            if (msg?.type === 'logged_out') loggedOut(msg.reason);
          } catch {
            // ignore malformed frames
          }
        };
        ws.onclose = () => {
          ws = null;
          schedule();
        };
      } catch {
        schedule();
      }
    }

    connect();
    return () => {
      cancelled = true;
      if (reconnect) clearTimeout(reconnect);
      if (ws) {
        ws.onclose = null;
        ws.close();
      }
    };
  }, [enabled]);
}
