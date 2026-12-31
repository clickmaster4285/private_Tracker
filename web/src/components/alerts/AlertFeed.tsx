'use client';

// Live alerts for admins on every page:
//   • every new alert from any PC arrives over a WebSocket (GET /alerts/feed) within a second;
//   • Windows-style desktop pop-up (browser Notification) — also when the tab is in the background;
//   • the bell in the top bar: unread count + the latest alerts;
//   • high / critical alerts: the whole page flashes red with a sound for 2 seconds.
// Only users who may open the alert pages get the feed (server checks RBAC "alerts" / "dlp-alerts").

import { createContext, useCallback, useContext, useEffect, useRef, useState } from 'react';
import Link from 'next/link';
import { useRouter } from 'next/navigation';
import { useQueryClient } from '@tanstack/react-query';
import { AlertTriangle, Bell, BellRing, Volume2, VolumeX, X } from 'lucide-react';
import { toast } from 'sonner';
import { alertFeedApi, dlpApi, type FeedAlert } from '@/lib/api';
import { useAuth } from '@/lib/auth';
import { usePermissions } from '@/lib/permissions';
import { ALERT_TYPE_LABELS, titleize } from '@/lib/dlp-labels';
import { DropdownMenu, DropdownMenuContent, DropdownMenuTrigger } from '@/components/ui/dropdown-menu';

const SOUND_KEY = 'alpha-alert-sound';

export const alertLabel = (t: string) => ALERT_TYPE_LABELS[t] ?? titleize(t);
const isLoud = (sev: string) => sev === 'critical' || sev === 'high';

type Ctx = {
  enabled: boolean;
  live: boolean;
  unread: number;
  recent: FeedAlert[];
  flashing: FeedAlert | null;
  sound: boolean;
  setSound: (on: boolean) => void;
  markSeen: () => void;
  stopFlash: () => void;
  notifyPermission: NotificationPermission | 'unsupported';
  askNotifyPermission: () => void;
};

const AlertFeedContext = createContext<Ctx | null>(null);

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

/** Short two-tone alarm (Web Audio — no sound file to ship). */
function beep() {
  try {
    const AC = window.AudioContext || (window as unknown as { webkitAudioContext: typeof AudioContext }).webkitAudioContext;
    const ctx = new AC();
    [880, 660, 880].forEach((f, i) => {
      const o = ctx.createOscillator();
      const g = ctx.createGain();
      o.frequency.value = f;
      o.type = 'square';
      g.gain.value = 0.06;
      o.connect(g).connect(ctx.destination);
      o.start(ctx.currentTime + i * 0.18);
      o.stop(ctx.currentTime + i * 0.18 + 0.14);
    });
    setTimeout(() => ctx.close(), 1000);
  } catch {
    /* audio blocked until the admin clicks the page once */
  }
}

function who(a: FeedAlert) {
  return [a.employeeName || a.employeeId, a.pcName].filter(Boolean).join(' · ') || 'Unknown PC';
}

export function AlertFeedProvider({ children }: { children: React.ReactNode }) {
  const { user } = useAuth();
  const { canAccess } = usePermissions();
  const qc = useQueryClient();
  const router = useRouter();
  const enabled = !!user && (canAccess(user.role, 'alerts') || canAccess(user.role, 'dlp-alerts'));

  const [live, setLive] = useState(false);
  const [unread, setUnread] = useState(0);
  const [recent, setRecent] = useState<FeedAlert[]>([]);
  const [flashing, setFlashing] = useState<FeedAlert | null>(null);
  const [sound, setSoundState] = useState(true);
  const [perm, setPerm] = useState<NotificationPermission | 'unsupported'>('unsupported');
  const soundRef = useRef(true);
  const titleTimer = useRef<ReturnType<typeof setInterval> | null>(null);
  const baseTitle = useRef('');

  useEffect(() => {
    const s = localStorage.getItem(SOUND_KEY) !== 'off';
    setSoundState(s);
    soundRef.current = s;
    if (typeof Notification !== 'undefined') setPerm(Notification.permission);
  }, []);

  const setSound = (on: boolean) => {
    setSoundState(on);
    soundRef.current = on;
    localStorage.setItem(SOUND_KEY, on ? 'on' : 'off');
  };

  const askNotifyPermission = useCallback(() => {
    if (typeof Notification === 'undefined') return;
    Notification.requestPermission().then(setPerm).catch(() => undefined);
  }, []);

  const stopTitleBlink = () => {
    if (titleTimer.current) clearInterval(titleTimer.current);
    titleTimer.current = null;
    if (baseTitle.current) document.title = baseTitle.current;
  };

  const flashTimer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const stopFlash = useCallback(() => {
    if (flashTimer.current) { clearTimeout(flashTimer.current); flashTimer.current = null; }
    setFlashing(null);
    stopTitleBlink();
  }, []);

  // Initial bell state: unread count + latest alerts.
  useEffect(() => {
    if (!enabled) return;
    alertFeedApi.unreadCount().then((r) => setUnread(r.count)).catch(() => undefined);
    dlpApi.alerts
      .list({ page: 1, perPage: 15 })
      .then((r) =>
        setRecent(
          (r.alerts ?? []).map((a) => ({
            id: a.id, type: a.type, severity: a.severity, actionTaken: a.actionTaken, occurredAt: a.occurredAt,
            notes: a.notes || Object.entries(a.evidence ?? {}).map(([k, v]) => `${k}: ${v}`).join(' · '),
            employeeId: a.employeeId, employeeName: a.employeeName ?? '', pcName: a.pcName ?? '',
            hasSnapshot: !!a.hasSnapshot, hasScreen: !!a.hasScreen,
          })),
        ),
      )
      .catch(() => undefined);
    if (typeof Notification !== 'undefined' && Notification.permission === 'default') {
      Notification.requestPermission().then(setPerm).catch(() => undefined);
    }
  }, [enabled]);

  const onAlert = useCallback(
    (a: FeedAlert) => {
      setUnread((n) => n + 1);
      setRecent((r) => [a, ...r.filter((x) => x.id !== a.id)].slice(0, 30));
      qc.invalidateQueries({ queryKey: ['all-alerts'] });
      qc.invalidateQueries({ queryKey: ['dlp-alerts'] });

      const title = `${alertLabel(a.type)} — ${who(a)}`;
      // In-page toast (always).
      (isLoud(a.severity) ? toast.error : toast.warning)(title, {
        description: a.notes,
        action: { label: 'Open', onClick: () => router.push(`/alerts?open=${encodeURIComponent(a.id)}`) },
      });
      // Windows pop-up (desktop notification), also when this tab is in the background.
      if (typeof Notification !== 'undefined' && Notification.permission === 'granted') {
        try {
          const n = new Notification(`⚠ ${title}`, {
            body: a.notes || alertLabel(a.type),
            tag: a.id,
            requireInteraction: isLoud(a.severity),
          });
          n.onclick = () => {
            window.focus();
            router.push(`/alerts?open=${encodeURIComponent(a.id)}`);
            n.close();
          };
        } catch {
          /* some browsers only allow notifications from a service worker */
        }
      }
      // High / critical: flash the page + sound + blinking tab title for 2 seconds (or until clicked).
      if (isLoud(a.severity)) {
        setFlashing(a);
        if (flashTimer.current) clearTimeout(flashTimer.current);
        flashTimer.current = setTimeout(() => {
          flashTimer.current = null;
          setFlashing(null);
          stopTitleBlink();
        }, 2000);
        if (soundRef.current) beep();
        if (!titleTimer.current) {
          baseTitle.current = document.title;
          let on = false;
          titleTimer.current = setInterval(() => {
            on = !on;
            document.title = on ? `⚠ ${alertLabel(a.type).toUpperCase()}` : baseTitle.current;
          }, 900);
        }
      } else if (soundRef.current && document.hidden) {
        beep();
      }
    },
    [qc, router],
  );

  // WebSocket with reconnect.
  useEffect(() => {
    if (!enabled) return;
    let ws: WebSocket | null = null;
    let cancelled = false;
    let retry = 0;
    let timer: ReturnType<typeof setTimeout> | null = null;
    const schedule = () => {
      if (cancelled) return;
      timer = setTimeout(connect, Math.min(30_000, 1_000 * 2 ** retry++));
    };
    async function connect() {
      if (cancelled) return;
      try {
        const { ticket } = await alertFeedApi.ticket();
        if (cancelled) return;
        ws = new WebSocket(`${resolveWsBase()}/api/v1/alerts/feed?ticket=${encodeURIComponent(ticket)}`);
        ws.onopen = () => {
          retry = 0;
          setLive(true);
        };
        ws.onmessage = (e) => {
          try {
            const msg = JSON.parse(String(e.data));
            if (msg?.type === 'alert' && msg.alert) onAlert(msg.alert as FeedAlert);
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
      if (timer) clearTimeout(timer);
      ws?.close();
    };
  }, [enabled, onAlert]);

  useEffect(() => () => stopTitleBlink(), []);

  const markSeen = useCallback(() => {
    setUnread(0);
    alertFeedApi.markSeen().catch(() => undefined);
  }, []);

  return (
    <AlertFeedContext.Provider
      value={{
        enabled, live, unread, recent, flashing, sound, setSound, markSeen, stopFlash,
        notifyPermission: perm, askNotifyPermission,
      }}
    >
      {children}
      {flashing && <FlashOverlay alert={flashing} onDismiss={stopFlash} />}
    </AlertFeedContext.Provider>
  );
}

export function useAlertFeed() {
  return useContext(AlertFeedContext);
}

/** Red pulsing frame + banner over the whole page; click anywhere on the banner to stop. */
function FlashOverlay({ alert, onDismiss }: { alert: FeedAlert; onDismiss: () => void }) {
  const router = useRouter();
  return (
    <>
      <div className="pointer-events-none fixed inset-0 z-[90] animate-alert-flash border-[6px] border-red-600" />
      <div className="fixed left-1/2 top-20 z-[95] w-[min(640px,calc(100vw-2rem))] -translate-x-1/2 rounded-xl bg-red-600 text-white shadow-2xl ring-4 ring-red-600/30 animate-alert-flash-banner">
        <div className="flex items-start gap-3 p-4">
          <AlertTriangle className="mt-0.5 h-6 w-6 shrink-0" />
          <div className="min-w-0 flex-1">
            <p className="font-bold uppercase tracking-wide">{alertLabel(alert.type)}</p>
            <p className="text-sm opacity-95">{who(alert)} · {new Date(alert.occurredAt).toLocaleTimeString()}</p>
            {alert.notes && <p className="mt-1 text-sm opacity-90 line-clamp-2">{alert.notes}</p>}
            <div className="mt-3 flex gap-2">
              <button
                onClick={() => {
                  onDismiss();
                  router.push(`/alerts?open=${encodeURIComponent(alert.id)}`);
                }}
                className="rounded-md bg-white px-3 py-1.5 text-sm font-semibold text-red-700 hover:bg-red-50"
              >
                Open alert
              </button>
              <button onClick={onDismiss} className="rounded-md bg-red-700 px-3 py-1.5 text-sm font-semibold hover:bg-red-800">
                Dismiss
              </button>
            </div>
          </div>
          <button onClick={onDismiss} aria-label="Dismiss" className="rounded p-1 hover:bg-red-700">
            <X className="h-4 w-4" />
          </button>
        </div>
      </div>
    </>
  );
}

const SEV_DOT: Record<string, string> = {
  critical: 'bg-red-600',
  high: 'bg-orange-500',
  medium: 'bg-amber-400',
  low: 'bg-slate-400',
};

/** Bell in the top bar: unread count + latest alerts. */
export function AlertBell() {
  const feed = useAlertFeed();
  if (!feed?.enabled) return null;
  const { unread, recent, markSeen, live, sound, setSound, notifyPermission, askNotifyPermission } = feed;
  return (
    <DropdownMenu onOpenChange={(open) => open && markSeen()}>
      <DropdownMenuTrigger asChild>
        <button
          className="relative rounded-lg p-2 transition-colors hover:bg-muted"
          title={live ? 'Alerts (live)' : 'Alerts (reconnecting…)'}
          aria-label={`Alerts${unread ? `, ${unread} new` : ''}`}
        >
          {unread > 0 ? <BellRing className="h-5 w-5 text-destructive" /> : <Bell className="h-5 w-5 text-muted-foreground" />}
          {unread > 0 && (
            <span className="absolute -right-0.5 -top-0.5 min-w-[18px] rounded-full bg-destructive px-1 text-center text-[10px] font-bold leading-[18px] text-white">
              {unread > 99 ? '99+' : unread}
            </span>
          )}
          {!live && <span className="absolute bottom-1 right-1 h-1.5 w-1.5 rounded-full bg-muted-foreground" />}
        </button>
      </DropdownMenuTrigger>
      <DropdownMenuContent align="end" sideOffset={8} className="w-[380px] p-0">
        <div className="flex items-center justify-between border-b border-border px-3 py-2">
          <p className="text-sm font-semibold">Alerts</p>
          <div className="flex items-center gap-1">
            <span className={`mr-1 text-[11px] ${live ? 'text-success' : 'text-muted-foreground'}`}>{live ? '● Live' : '○ Reconnecting'}</span>
            <button
              onClick={() => setSound(!sound)}
              className="rounded p-1 text-muted-foreground hover:bg-muted"
              title={sound ? 'Sound on — click to mute' : 'Sound off — click to turn on'}
            >
              {sound ? <Volume2 className="h-4 w-4" /> : <VolumeX className="h-4 w-4" />}
            </button>
          </div>
        </div>
        {notifyPermission === 'default' && (
          <button
            onClick={askNotifyPermission}
            className="w-full border-b border-border bg-primary/5 px-3 py-2 text-left text-xs text-primary hover:bg-primary/10"
          >
            Turn on Windows pop-ups for new alerts →
          </button>
        )}
        {notifyPermission === 'denied' && (
          <p className="border-b border-border bg-muted/40 px-3 py-2 text-xs text-muted-foreground">
            Windows pop-ups are blocked for this site. Allow notifications in the browser&apos;s site settings.
          </p>
        )}
        <div className="max-h-[360px] overflow-y-auto">
          {recent.length === 0 ? (
            <p className="px-3 py-8 text-center text-sm text-muted-foreground">No alerts yet.</p>
          ) : (
            recent.map((a) => (
              <Link
                key={a.id}
                href={`/alerts?open=${encodeURIComponent(a.id)}`}
                className="flex gap-2.5 border-b border-border/60 px-3 py-2.5 last:border-0 hover:bg-muted/60"
              >
                <span className={`mt-1.5 h-2 w-2 shrink-0 rounded-full ${SEV_DOT[a.severity] ?? 'bg-slate-400'}`} />
                <div className="min-w-0 flex-1">
                  <div className="flex items-center justify-between gap-2">
                    <p className="truncate text-sm font-medium">{alertLabel(a.type)}</p>
                    <span className="shrink-0 text-[11px] text-muted-foreground">
                      {new Date(a.occurredAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}
                    </span>
                  </div>
                  <p className="truncate text-xs text-muted-foreground">{who(a)}</p>
                  {a.notes && <p className="line-clamp-1 text-xs text-muted-foreground/80">{a.notes}</p>}
                </div>
              </Link>
            ))
          )}
        </div>
        <Link href="/alerts" className="block border-t border-border px-3 py-2 text-center text-sm font-medium text-primary hover:bg-muted/60">
          View all alerts
        </Link>
      </DropdownMenuContent>
    </DropdownMenu>
  );
}
