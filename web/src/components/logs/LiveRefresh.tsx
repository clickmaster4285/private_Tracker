'use client'

import { useEffect, useState } from 'react';
import { RefreshCw } from 'lucide-react';

/** How often the log pages re-read the server while Live is on. */
export const LIVE_REFRESH_MS = 15000;

const STORAGE_KEY = 'logs-live-refresh';

/**
 * Live on/off for the log pages, remembered across pages and reloads.
 * Returns the refetchInterval to hand to react-query (false when paused).
 * Polling also pauses while the browser tab is hidden (react-query default).
 */
export function useLiveRefresh() {
  const [live, setLiveState] = useState(true);
  useEffect(() => {
    if (typeof window !== 'undefined' && window.localStorage.getItem(STORAGE_KEY) === 'off') {
      setLiveState(false);
    }
  }, []);
  const setLive = (on: boolean) => {
    setLiveState(on);
    try { window.localStorage.setItem(STORAGE_KEY, on ? 'on' : 'off'); } catch { /* private mode */ }
  };
  return { live, setLive, refetchInterval: live ? LIVE_REFRESH_MS : (false as const) };
}

function ago(ts: number, now: number) {
  const s = Math.max(0, Math.round((now - ts) / 1000));
  if (s < 5) return 'just now';
  if (s < 60) return `${s}s ago`;
  const m = Math.round(s / 60);
  return m < 60 ? `${m}m ago` : `${Math.round(m / 60)}h ago`;
}

/** "● Live · updated 12s ago" pill with pause/resume and a manual refresh. */
export function LiveRefreshBar({
  live, setLive, updatedAt, fetching, onRefresh,
}: {
  live: boolean;
  setLive: (on: boolean) => void;
  updatedAt?: number;
  fetching?: boolean;
  onRefresh: () => void;
}) {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    const t = setInterval(() => setNow(Date.now()), 5000);
    return () => clearInterval(t);
  }, []);

  return (
    <div className="flex items-center gap-2 text-sm bg-card border border-border rounded-lg px-3 py-1.5">
      <button
        type="button"
        onClick={() => setLive(!live)}
        className="flex items-center gap-1.5 font-medium"
        title={live ? 'Pause automatic updates' : 'Resume automatic updates'}
      >
        <span className={`w-2 h-2 rounded-full ${live ? 'bg-success animate-pulse' : 'bg-muted-foreground'}`} />
        <span className={live ? 'text-success' : 'text-muted-foreground'}>{live ? 'Live' : 'Paused'}</span>
      </button>
      {updatedAt ? <span className="text-muted-foreground text-xs">· updated {ago(updatedAt, now)}</span> : null}
      <button
        type="button"
        onClick={onRefresh}
        className="ml-1 text-muted-foreground hover:text-foreground"
        title="Refresh now"
        aria-label="Refresh now"
      >
        <RefreshCw className={`w-3.5 h-3.5 ${fetching ? 'animate-spin' : ''}`} />
      </button>
    </div>
  );
}
