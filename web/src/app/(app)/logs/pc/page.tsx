'use client';

// PC Journey: what happened on ONE PC on one day, in order, split into sign-in sessions —
// who signed in, then every program, web page, file, idle spell, lock, alert and face check
// until they signed out or the PC switched off. Data: GET /user-logs?machineIds=… (all the
// ids the PC is known under, from GET /user-logs/pcs). Filters (pc, day, kinds) live in the URL.

import { Suspense, useMemo, useState } from 'react';
import { useQuery, keepPreviousData } from '@tanstack/react-query';
import {
  AppWindow, ChevronDown, ChevronRight, Clock, FolderOpen, Globe, Loader2, Lock, type LucideIcon,
  Monitor, MonitorCheck, MoonStar, ScanFace, ScrollText, ShieldAlert, User,
} from 'lucide-react';
import { employeesApi, userLogsApi, type UserLogEntry, type UserLogKind, type UserLogPC } from '@/lib/api';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { ALERT_TYPE_LABELS, titleize } from '@/lib/dlp-labels';
import { TYPE_LABELS } from '@/lib/user-log-labels';
import { useLiveRefresh, LiveRefreshBar } from '@/components/logs/LiveRefresh';

/** Hard cap on events loaded for one PC-day (10 pages of 200). */
const MAX_PAGES = 10;
const PAGE_LIMIT = 200;

const KIND_STYLE: Record<UserLogKind, { label: string; icon: LucideIcon; tone: string }> = {
  session: { label: 'Sign-in & power', icon: MonitorCheck, tone: 'bg-sky-500/15 text-sky-700 dark:text-sky-300' },
  app: { label: 'Program', icon: AppWindow, tone: 'bg-violet-500/15 text-violet-700 dark:text-violet-300' },
  web: { label: 'Web page', icon: Globe, tone: 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-300' },
  file: { label: 'File / folder', icon: FolderOpen, tone: 'bg-amber-500/15 text-amber-700 dark:text-amber-300' },
  alert: { label: 'Alert', icon: ShieldAlert, tone: 'bg-red-500/15 text-red-700 dark:text-red-300' },
  face: { label: 'Face check', icon: ScanFace, tone: 'bg-slate-500/15 text-slate-700 dark:text-slate-300' },
  lock: { label: 'Screen lock', icon: Lock, tone: 'bg-rose-500/15 text-rose-700 dark:text-rose-300' },
};
const FILTER_KINDS: UserLogKind[] = ['session', 'app', 'web', 'file', 'alert', 'lock', 'face'];

const SEVERITY_STYLE: Record<string, string> = {
  critical: 'bg-red-600 text-white',
  high: 'bg-orange-500 text-white',
  medium: 'bg-amber-400/90 text-black',
  low: 'bg-slate-400/80 text-white',
};

/** Session events that begin a new sign-in session / end one. */
const SESSION_START = new Set(['power_on', 'tracker_login', 'os_login', 'login', 'resume']);
const SESSION_END = new Set(['os_logout', 'power_off']);

interface Journey {
  key: string;
  employeeId: string;
  start: string;
  end: string;
  /** True when the session closed with a sign-out / power-off (not just "last event"). */
  closed: boolean;
  events: UserLogEntry[];
  counts: Record<UserLogKind, number>;
  idleMs: number;
  topApps: { name: string; ms: number }[];
}

function isoDay(d: Date) {
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
}

function fmtTime(iso: string) {
  return new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
}

function fmtMs(ms: number) {
  const m = Math.round(ms / 60000);
  if (m < 1) return '<1m';
  if (m < 60) return `${m}m`;
  return `${Math.floor(m / 60)}h ${m % 60}m`;
}

function whatHappened(e: UserLogEntry): string {
  if (e.kind === 'alert') return ALERT_TYPE_LABELS[e.type] ?? titleize(e.type);
  return TYPE_LABELS[e.type] ?? titleize(e.type);
}

function emptyCounts(): Record<UserLogKind, number> {
  return { session: 0, app: 0, web: 0, file: 0, alert: 0, face: 0, lock: 0 };
}

/** Oldest-first events → sign-in sessions. */
function buildJourneys(events: UserLogEntry[], now: number): Journey[] {
  const out: Journey[] = [];
  let cur: Journey | null = null;
  const open = (e: UserLogEntry): Journey => ({
    key: `${e.at}-${e.id}`, employeeId: e.employeeId || '', start: e.at, end: e.at, closed: false,
    events: [], counts: emptyCounts(), idleMs: 0, topApps: [],
  });

  for (const e of events) {
    const isStart = e.kind === 'session' && SESSION_START.has(e.type);
    const otherPerson = !!cur && !!e.employeeId && !!cur.employeeId && e.employeeId !== cur.employeeId;
    // power_on and tracker_login usually arrive back to back: only split when the current
    // session already holds real activity, or a different person shows up.
    const curHasActivity = !!cur && cur.events.some((x) => x.kind !== 'session' || !SESSION_START.has(x.type));
    if (!cur || cur.closed || otherPerson || (isStart && curHasActivity)) {
      cur = open(e);
      out.push(cur);
    }
    if (!cur.employeeId && e.employeeId) cur.employeeId = e.employeeId;
    cur.events.push(e);
    cur.counts[e.kind] = (cur.counts[e.kind] ?? 0) + 1;
    const last = e.endedAt && e.endedAt > e.at ? e.endedAt : e.at;
    if (last > cur.end) cur.end = last;
    if (e.kind === 'session' && SESSION_END.has(e.type)) cur.closed = true;
  }

  for (const j of out) {
    // Idle spells: idle_start … idle_end (an open spell runs to the session end / now).
    let idleFrom: number | null = null;
    const apps = new Map<string, number>();
    for (const e of j.events) {
      if (e.kind === 'session' && e.type === 'idle_start') idleFrom = new Date(e.at).getTime();
      if (e.kind === 'session' && e.type === 'idle_end' && idleFrom !== null) {
        j.idleMs += new Date(e.at).getTime() - idleFrom;
        idleFrom = null;
      }
      if (e.kind === 'app' && e.title) {
        const endMs = e.endedAt ? new Date(e.endedAt).getTime() : Math.min(now, new Date(j.end).getTime());
        apps.set(e.title, (apps.get(e.title) ?? 0) + Math.max(0, endMs - new Date(e.at).getTime()));
      }
    }
    if (idleFrom !== null) j.idleMs += Math.max(0, new Date(j.end).getTime() - idleFrom);
    j.topApps = [...apps.entries()].sort((a, b) => b[1] - a[1]).slice(0, 5).map(([name, ms]) => ({ name, ms }));
  }
  return out;
}

export default function PCJourneyPage() {
  return (
    <Suspense fallback={<div className="flex items-center justify-center min-h-[400px]"><Loader2 className="w-8 h-8 animate-spin text-primary" /></div>}>
      <PCJourneyBody />
    </Suspense>
  );
}

function PCJourneyBody() {
  const [filters, setFilters] = useUrlQueryState(
    { pc: {}, day: {}, kinds: {} },
    { pc: '', day: '', kinds: '' },
  );
  const day = filters.day || isoDay(new Date());
  const isToday = day === isoDay(new Date());
  const activeKinds = useMemo(
    () => new Set<UserLogKind>(filters.kinds ? (filters.kinds.split(',') as UserLogKind[]) : FILTER_KINDS),
    [filters.kinds],
  );
  const [pcSearch, setPcSearch] = useState('');
  const { live, setLive, refetchInterval } = useLiveRefresh();

  const pcsQuery = useQuery({ queryKey: ['user-logs', 'pcs'], queryFn: () => userLogsApi.pcs(), staleTime: 60_000 });
  const pcs = pcsQuery.data?.data ?? [];
  const pc: UserLogPC | undefined = pcs.find((p) => p.hostname === filters.pc);
  const pcOptions = useMemo(() => {
    const q = pcSearch.trim().toLowerCase();
    return q ? pcs.filter((p) => [p.hostname, p.ip, p.room, p.seat].some((v) => v?.toLowerCase().includes(q))) : pcs;
  }, [pcs, pcSearch]);

  const employeesQuery = useQuery({
    queryKey: ['employees', 'names'],
    queryFn: () => employeesApi.list({ page: 1, perPage: 100 }),
    staleTime: 5 * 60 * 1000,
  });
  const nameByCode = useMemo(() => {
    const m = new Map<string, string>();
    for (const e of employeesQuery.data?.data ?? []) m.set(e.employeeId, e.name);
    return m;
  }, [employeesQuery.data]);

  const from = new Date(`${day}T00:00:00`).toISOString();
  const to = new Date(`${day}T23:59:59.999`).toISOString();
  const kindsParam = activeKinds.size === FILTER_KINDS.length ? '' : [...activeKinds].join(',');

  const journeyQuery = useQuery({
    queryKey: ['pc-journey', pc?.machineIds.join(','), day, kindsParam],
    enabled: !!pc && pc.machineIds.length > 0,
    placeholderData: keepPreviousData,
    refetchInterval: isToday ? refetchInterval : false,
    queryFn: async () => {
      const all: UserLogEntry[] = [];
      let cursor = '';
      let truncated = false;
      for (let i = 0; i < MAX_PAGES; i++) {
        const page = await userLogsApi.list({
          machineIds: pc!.machineIds.join(','), from, to, kinds: kindsParam || undefined,
          cursor: cursor || undefined, limit: PAGE_LIMIT,
        });
        all.push(...(page.data ?? []));
        cursor = page.nextCursor;
        if (!cursor) break;
        if (i === MAX_PAGES - 1) truncated = true;
      }
      all.reverse(); // the API is newest-first; a journey reads oldest-first
      return { events: all, truncated };
    },
  });

  const journeys = useMemo(
    () => buildJourneys(journeyQuery.data?.events ?? [], Date.now()),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [journeyQuery.data],
  );
  const [collapsed, setCollapsed] = useState<Record<string, boolean>>({});

  function toggleKind(k: UserLogKind) {
    const next = new Set(activeKinds);
    if (next.has(k)) next.delete(k); else next.add(k);
    if (next.size === 0) return;
    setFilters({ kinds: next.size === FILTER_KINDS.length ? '' : FILTER_KINDS.filter((x) => next.has(x)).join(',') });
  }

  const fieldCls = 'bg-card border border-border rounded-lg px-3 py-2 text-sm text-foreground';

  return (
    <div className="space-y-4 animate-fade-in">
      <div>
        <h2 className="flex items-center gap-2 text-xl font-bold"><Monitor className="h-5 w-5" /> PC Journey</h2>
        <p className="text-sm text-muted-foreground">
          Pick a PC and a day: every sign-in on it, and everything done after it, in order.
        </p>
      </div>

      <div className="flex flex-wrap items-center gap-3">
        <input
          value={pcSearch}
          onChange={(e) => setPcSearch(e.target.value)}
          placeholder="Find PC (name, IP, room)…"
          className={`${fieldCls} w-52`}
          aria-label="Find PC"
        />
        <select
          value={filters.pc}
          onChange={(e) => setFilters({ pc: e.target.value })}
          className={`${fieldCls} min-w-64`}
          aria-label="PC"
        >
          <option value="">{pcsQuery.isLoading ? 'Loading PCs…' : `Choose a PC (${pcOptions.length})`}</option>
          {pcOptions.map((p) => (
            <option key={p.hostname} value={p.hostname}>
              {p.hostname}{p.ip ? ` — ${p.ip.split(',')[0]}` : ''}{p.room ? ` · ${p.room}` : ''}{p.seat ? ` / ${p.seat}` : ''}
            </option>
          ))}
        </select>
        <input
          type="date"
          value={day}
          max={isoDay(new Date())}
          onChange={(e) => setFilters({ day: e.target.value })}
          className={fieldCls}
          aria-label="Day"
        />
        {pc && (
          <LiveRefreshBar
            live={live && isToday}
            setLive={setLive}
            updatedAt={journeyQuery.dataUpdatedAt}
            fetching={journeyQuery.isFetching}
            onRefresh={() => journeyQuery.refetch()}
          />
        )}
      </div>

      <div className="flex flex-wrap gap-2">
        {FILTER_KINDS.map((k) => {
          const s = KIND_STYLE[k];
          const on = activeKinds.has(k);
          return (
            <button
              key={k}
              type="button"
              onClick={() => toggleKind(k)}
              className={`inline-flex items-center gap-1.5 rounded-full border px-3 py-1 text-xs ${on ? s.tone + ' border-transparent' : 'text-muted-foreground'}`}
            >
              <s.icon className="h-3.5 w-3.5" /> {s.label}
            </button>
          );
        })}
      </div>

      {!pc ? (
        <div className="rounded-lg border border-dashed p-10 text-center text-sm text-muted-foreground">
          Choose a PC to see its journey.
        </div>
      ) : journeyQuery.isLoading ? (
        <div className="flex justify-center py-16"><Loader2 className="h-6 w-6 animate-spin text-primary" /></div>
      ) : journeyQuery.isError ? (
        <div className="rounded-lg border border-destructive/40 bg-destructive/5 p-6 text-sm text-destructive">
          {journeyQuery.error instanceof Error ? journeyQuery.error.message : 'Could not load the journey.'}
        </div>
      ) : journeys.length === 0 ? (
        <div className="rounded-lg border border-dashed p-10 text-center text-sm text-muted-foreground">
          Nothing recorded on {pc.hostname} on {new Date(`${day}T00:00:00`).toLocaleDateString()}.
          {pc.lastSeenAt && <> Last seen {new Date(pc.lastSeenAt).toLocaleString()}.</>}
        </div>
      ) : (
        <div className="space-y-4">
          {journeyQuery.data?.truncated && (
            <p className="text-xs text-amber-600">
              Very busy day: only the latest {MAX_PAGES * PAGE_LIMIT} events are shown. Narrow the kinds to see more.
            </p>
          )}
          {journeys.map((j, idx) => {
            const isLast = idx === journeys.length - 1;
            const isCollapsed = collapsed[j.key] ?? !isLast;
            const who = j.employeeId ? (nameByCode.get(j.employeeId) ?? j.employeeId) : 'No employee signed in';
            const running = isLast && !j.closed && isToday;
            const endMs = running ? Date.now() : new Date(j.end).getTime();
            return (
              <div key={j.key} className="rounded-xl border border-border bg-card">
                <button
                  type="button"
                  onClick={() => setCollapsed({ ...collapsed, [j.key]: !isCollapsed })}
                  className="flex w-full flex-wrap items-center gap-x-4 gap-y-2 px-4 py-3 text-left"
                >
                  {isCollapsed ? <ChevronRight className="h-4 w-4" /> : <ChevronDown className="h-4 w-4" />}
                  <span className="flex items-center gap-1.5 font-semibold">
                    <User className="h-4 w-4 text-muted-foreground" /> {who}
                    {j.employeeId && nameByCode.has(j.employeeId) && (
                      <span className="text-xs font-normal text-muted-foreground">({j.employeeId})</span>
                    )}
                  </span>
                  <span className="flex items-center gap-1 text-sm text-muted-foreground">
                    <Clock className="h-3.5 w-3.5" />
                    {fmtTime(j.start)} → {running ? 'now' : fmtTime(j.end)}
                    <span className="ml-1">({fmtMs(endMs - new Date(j.start).getTime())})</span>
                  </span>
                  {running && <span className="rounded-full bg-success/15 px-2 py-0.5 text-xs text-success">In progress</span>}
                  {j.closed && <span className="rounded-full bg-muted px-2 py-0.5 text-xs text-muted-foreground">Ended</span>}
                  <span className="ml-auto flex flex-wrap gap-2 text-xs text-muted-foreground">
                    {j.counts.app > 0 && <span>{j.counts.app} programs</span>}
                    {j.counts.web > 0 && <span>· {j.counts.web} web pages</span>}
                    {j.counts.file > 0 && <span>· {j.counts.file} files</span>}
                    {j.idleMs > 0 && <span>· idle {fmtMs(j.idleMs)}</span>}
                    {j.counts.lock > 0 && <span className="text-rose-600">· {j.counts.lock} locks</span>}
                    {j.counts.alert > 0 && <span className="text-red-600">· {j.counts.alert} alerts</span>}
                  </span>
                </button>

                {!isCollapsed && (
                  <div className="border-t border-border px-4 py-3">
                    {j.topApps.length > 0 && (
                      <div className="mb-3 flex flex-wrap gap-2 text-xs">
                        <span className="text-muted-foreground">Most used:</span>
                        {j.topApps.map((a) => (
                          <span key={a.name} className="rounded bg-violet-500/10 px-2 py-0.5 text-violet-700 dark:text-violet-300">
                            {a.name} · {fmtMs(a.ms)}
                          </span>
                        ))}
                      </div>
                    )}
                    <ol className="relative ml-2 border-l border-border">
                      {j.events.map((e) => {
                        const s = KIND_STYLE[e.kind] ?? { label: e.kind, icon: ScrollText, tone: '' };
                        const Icon = e.kind === 'session' && e.type.startsWith('idle') ? MoonStar : s.icon;
                        const isUrl = e.kind === 'web' && /^https?:\/\//i.test(e.detail);
                        return (
                          <li key={e.kind + ':' + e.id} className="mb-2 ml-4">
                            <span className={`absolute -left-[9px] flex h-[18px] w-[18px] items-center justify-center rounded-full ${s.tone || 'bg-muted'}`}>
                              <Icon className="h-3 w-3" />
                            </span>
                            <div className="flex flex-wrap items-baseline gap-x-3">
                              <span className="w-20 shrink-0 font-mono text-xs text-muted-foreground">{fmtTime(e.at)}</span>
                              <span className="text-sm font-medium">{whatHappened(e)}</span>
                              {e.severity && (
                                <span className={`rounded px-1.5 py-0.5 text-[10px] uppercase ${SEVERITY_STYLE[e.severity] ?? ''}`}>{e.severity}</span>
                              )}
                              {e.endedAt && (
                                <span className="text-xs text-muted-foreground">
                                  for {fmtMs(new Date(e.endedAt).getTime() - new Date(e.at).getTime())}
                                </span>
                              )}
                            </div>
                            {(e.title || e.detail) && (
                              <div className="ml-[92px] text-xs text-muted-foreground break-all">
                                {e.title && <span className="text-foreground">{e.title}</span>}
                                {e.title && e.detail && ' — '}
                                {isUrl ? (
                                  <a href={e.detail} target="_blank" rel="noopener noreferrer" className="text-blue-500 hover:underline">{e.detail}</a>
                                ) : e.detail}
                              </div>
                            )}
                          </li>
                        );
                      })}
                    </ol>
                  </div>
                )}
              </div>
            );
          })}
        </div>
      )}
    </div>
  );
}
