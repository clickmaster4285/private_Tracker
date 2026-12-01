'use client';

import { useEffect, useRef, useState } from 'react';
import { machinesApi } from '@/lib/api';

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
 * Real-time PC changes over WebSocket (GET /api/v1/machines/events). Calls `onChange`
 * (debounced) whenever the server says a PC changed. Reconnects with back-off.
 * Returns whether the live connection is up.
 */
export function useMachineEvents(onChange: () => void): boolean {
  const [live, setLive] = useState(false);
  const cb = useRef(onChange);
  cb.current = onChange;

  useEffect(() => {
    let ws: WebSocket | null = null;
    let cancelled = false;
    let retry = 0;
    let reconnect: ReturnType<typeof setTimeout> | null = null;
    let debounce: ReturnType<typeof setTimeout> | null = null;

    const fire = () => {
      if (debounce) clearTimeout(debounce);
      debounce = setTimeout(() => cb.current(), 250);
    };

    const schedule = () => {
      if (cancelled) return;
      const delay = Math.min(30_000, 1_000 * 2 ** retry++);
      reconnect = setTimeout(connect, delay);
    };

    async function connect() {
      if (cancelled) return;
      try {
        const { ticket } = await machinesApi.eventsTicket();
        if (cancelled) return;
        ws = new WebSocket(`${resolveWsBase()}/api/v1/machines/events?ticket=${encodeURIComponent(ticket)}`);
        ws.onopen = () => {
          retry = 0;
          setLive(true);
          fire(); // catch up on anything missed while disconnected
        };
        ws.onmessage = (e) => {
          try {
            const msg = JSON.parse(String(e.data));
            if (msg?.type === 'machine_changed') fire();
          } catch {
            /* ignore */
          }
        };
        ws.onclose = () => {
          setLive(false);
          schedule();
        };
        ws.onerror = () => ws?.close();
      } catch {
        setLive(false);
        schedule();
      }
    }

    connect();
    return () => {
      cancelled = true;
      if (reconnect) clearTimeout(reconnect);
      if (debounce) clearTimeout(debounce);
      ws?.close();
    };
  }, []);

  return live;
}
