'use client';

// All Alerts: every alert from every PC in one list (USB plug in / out, blocked apps and downloads,
// phone at the screen, more than one person, unknown person, camera stopped / covered, screen
// locked, malware, antivirus tampering, DLP rule hits …). One row per event — nothing is merged.
// New alerts appear on their own (live feed); filters live in the URL.
// Two views: "By system" (default) — one card per PC with its alert counts and, inside it, one
// row per employee; a click opens that system's / that employee's alerts — and "All alerts", the
// flat list.

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { useSearchParams } from 'next/navigation';
import { AlertTriangle, ArrowLeft, ChevronDown, ChevronRight, Loader2, Monitor, Search, Siren, User, X } from 'lucide-react';
import { dlpApi, screenGuardApi, type AlertGroupCounts, type AlertPcGroup, type DlpAlert } from '@/lib/api';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { ACTION_LABELS, ALERT_TYPE_LABELS, titleize } from '@/lib/dlp-labels';
import { useAlertFeed } from '@/components/alerts/AlertFeed';
import { Input } from '@/components/ui/input';
import { Dialog, DialogContent, DialogHeader, DialogTitle } from '@/components/ui/dialog';

const PER_PAGE = 40;

const SEVERITY_STYLE: Record<string, string> = {
  critical: 'bg-red-600 text-white',
  high: 'bg-orange-500 text-white',
  medium: 'bg-amber-400/90 text-black',
  low: 'bg-slate-400/80 text-white',
};

const TYPE_OPTIONS = Object.keys(ALERT_TYPE_LABELS);

const label = (t: string) => ALERT_TYPE_LABELS[t] ?? titleize(t);

function presetRange(preset: string): { dateFrom?: string } {
  const d = new Date();
  if (preset === 'today') {
    d.setHours(0, 0, 0, 0);
    return { dateFrom: d.toISOString() };
  }
  if (preset === '7d') {
    d.setDate(d.getDate() - 7);
    return { dateFrom: d.toISOString() };
  }
  return {};
}

function describe(a: DlpAlert): string {
  if (a.notes) return a.notes;
  const ev = Object.entries(a.evidence ?? {});
  return ev.length ? ev.map(([k, v]) => `${titleize(k)}: ${v}`).join(' · ') : '—';
}

/** URL value for "the alert has no PC" / "nobody was signed in" (a real name is never this). */
const NONE = '(none)';

const SEVERITIES = ['critical', 'high', 'medium', 'low'] as const;

/** "2 critical · 5 high" chips; levels with no alerts are left out. */
function SeverityCounts({ c }: { c: AlertGroupCounts }) {
  return (
    <span className="flex flex-wrap items-center gap-1">
      {SEVERITIES.filter((s) => c[s] > 0).map((s) => (
        <span key={s} className={`rounded px-1.5 py-0.5 text-[10px] font-bold uppercase ${SEVERITY_STYLE[s]}`}>
          {c[s]} {s}
        </span>
      ))}
    </span>
  );
}

/** One card per system; inside it one row per employee. */
function SystemGroups({
  systems,
  onOpen,
}: {
  systems: AlertPcGroup[];
  onOpen: (pc: string, employeeId?: string) => void;
}) {
  // Everything starts open (the per-employee split is the point of this view); a click folds one.
  const [folded, setFolded] = useState<Set<string>>(new Set());
  const toggle = (pc: string) =>
    setFolded((prev) => {
      const next = new Set(prev);
      if (next.has(pc)) next.delete(pc);
      else next.add(pc);
      return next;
    });

  return (
    <div className="space-y-3">
      {systems.map((s) => {
        const open = !folded.has(s.pc);
        return (
          <div key={s.pc || NONE} className="overflow-hidden rounded-xl border border-border bg-card">
            <div className="flex flex-wrap items-center gap-3 px-3 py-2.5">
              <button
                onClick={() => toggle(s.pc)}
                aria-expanded={open}
                className="flex min-w-0 flex-1 items-center gap-2 text-left"
              >
                {open ? <ChevronDown className="h-4 w-4 shrink-0" /> : <ChevronRight className="h-4 w-4 shrink-0" />}
                <Monitor className="h-4 w-4 shrink-0 text-primary" />
                <span className="truncate font-semibold">{s.pc || 'No PC recorded'}</span>
                <span className="shrink-0 text-xs text-muted-foreground">
                  {s.users.length} user{s.users.length === 1 ? '' : 's'} · last alert {new Date(s.lastAt).toLocaleString()}
                </span>
              </button>
              <SeverityCounts c={s} />
              <span className="text-sm">
                <span className="font-semibold">{s.total}</span> alert{s.total === 1 ? '' : 's'}
                {s.open > 0 && <span className="text-destructive"> · {s.open} open</span>}
              </span>
              <button
                onClick={() => onOpen(s.pc || NONE)}
                className="rounded-md border border-input px-2.5 py-1 text-xs hover:bg-muted"
              >
                View all
              </button>
            </div>
            {open && (
              <table className="w-full border-t border-border text-sm">
                <thead className="bg-muted/40 text-left text-xs uppercase tracking-wide text-muted-foreground">
                  <tr>
                    <th className="px-3 py-2 pl-10">User</th>
                    <th className="px-3 py-2">Alerts</th>
                    <th className="px-3 py-2">Open</th>
                    <th className="px-3 py-2">Levels</th>
                    <th className="px-3 py-2">Last alert</th>
                  </tr>
                </thead>
                <tbody>
                  {s.users.map((u) => (
                    <tr
                      key={u.employeeId || NONE}
                      onClick={() => onOpen(s.pc || NONE, u.employeeId || NONE)}
                      className="cursor-pointer border-t border-border hover:bg-muted/40"
                    >
                      <td className="px-3 py-2 pl-10">
                        <span className="flex items-center gap-2">
                          <User className="h-3.5 w-3.5 shrink-0 text-muted-foreground" />
                          {u.employeeId ? (
                            <>
                              <span className="font-medium">{u.employeeName || u.employeeId}</span>
                              {u.employeeName && <span className="text-xs text-muted-foreground">{u.employeeId}</span>}
                            </>
                          ) : (
                            <span className="text-muted-foreground">Nobody signed in</span>
                          )}
                        </span>
                      </td>
                      <td className="px-3 py-2 font-semibold">{u.total}</td>
                      <td className={`px-3 py-2 ${u.open > 0 ? 'text-destructive' : 'text-muted-foreground'}`}>{u.open}</td>
                      <td className="px-3 py-2">
                        <SeverityCounts c={u} />
                      </td>
                      <td className="whitespace-nowrap px-3 py-2 text-muted-foreground">{new Date(u.lastAt).toLocaleString()}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            )}
          </div>
        );
      })}
    </div>
  );
}

function AlertsInner() {
  const feed = useAlertFeed();
  const params = useSearchParams();
  const [filters, setFilters] = useUrlQueryState(
    { q: {}, type: {}, severity: {}, preset: {}, open: {}, group: {}, pc: {}, emp: {} },
    { q: '', type: '', severity: '', preset: 'today', open: '', group: 'pc', pc: '', emp: '' },
  );
  // A link to one alert (bell, toast: ?open=<id>) or a chosen system / user always shows the list.
  const deepLinked = !!(filters.open || params.get('open'));
  const view: 'pc' | 'list' = filters.group === 'list' || filters.pc || filters.emp || deepLinked ? 'list' : 'pc';
  const [searchInput, setSearchInput] = useState(filters.q);
  useEffect(() => {
    const t = setTimeout(() => {
      if (searchInput !== filters.q) setFilters({ q: searchInput });
    }, 400);
    return () => clearTimeout(t);
  }, [searchInput, filters.q, setFilters]);

  const range = useMemo(() => presetRange(filters.preset), [filters.preset]);
  const query = useInfiniteQuery({
    queryKey: ['all-alerts', filters.q, filters.type, filters.severity, filters.preset, filters.pc, filters.emp],
    enabled: view === 'list',
    initialPageParam: 1,
    queryFn: ({ pageParam }) =>
      dlpApi.alerts.list({
        q: filters.q || undefined,
        type: filters.type || undefined,
        severity: filters.severity || undefined,
        pc: filters.pc && filters.pc !== NONE ? filters.pc : undefined,
        noPc: filters.pc === NONE ? '1' : undefined,
        employeeId: filters.emp && filters.emp !== NONE ? filters.emp : undefined,
        noEmployee: filters.emp === NONE ? '1' : undefined,
        dateFrom: range.dateFrom,
        page: pageParam,
        perPage: PER_PAGE,
      }),
    getNextPageParam: (last) => (last.page * last.perPage < last.total ? last.page + 1 : undefined),
  });
  const alerts = useMemo(() => query.data?.pages.flatMap((p) => p.alerts ?? []) ?? [], [query.data]);

  // "By system": every PC with its counts and the per-employee split, for the same filters.
  // Refreshed when a new alert arrives (feed.unread changes) and every 30 s.
  const groups = useQuery({
    queryKey: ['all-alerts-by-pc', filters.q, filters.type, filters.severity, filters.preset, feed?.unread ?? 0],
    enabled: view === 'pc',
    refetchInterval: 30_000,
    placeholderData: (prev) => prev,
    queryFn: () =>
      dlpApi.alerts.byPc({
        q: filters.q || undefined,
        type: filters.type || undefined,
        severity: filters.severity || undefined,
        dateFrom: range.dateFrom,
      }),
  });
  const systems = groups.data?.systems ?? [];
  const total = view === 'pc' ? (groups.data?.total ?? 0) : (query.data?.pages[0]?.total ?? 0);

  // Infinite scroll sentinel.
  const sentinel = useRef<HTMLDivElement | null>(null);
  useEffect(() => {
    const el = sentinel.current;
    if (!el) return;
    const io = new IntersectionObserver(
      (entries) => {
        if (entries[0]?.isIntersecting && query.hasNextPage && !query.isFetchingNextPage) query.fetchNextPage();
      },
      { rootMargin: '300px' },
    );
    io.observe(el);
    return () => io.disconnect();
  }, [query]);

  // Opening this page counts as reading the alerts.
  const markSeen = feed?.markSeen;
  useEffect(() => {
    markSeen?.();
  }, [markSeen]);

  const openId = filters.open || params.get('open') || '';
  const open = alerts.find((a) => a.id === openId) ?? null;

  return (
    <div className="space-y-5">
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h2 className="flex items-center gap-2 text-xl font-bold">
            <Siren className="h-5 w-5 text-destructive" /> All Alerts
          </h2>
          <p className="mt-1 max-w-3xl text-sm text-muted-foreground">
            Every unwanted moment on every PC, one row per event: USB plugged in / unplugged, blocked apps and
            downloads, phone at the screen, more than one person, unknown person, camera stopped, screen locked,
            malware and more. New alerts appear here on their own.
          </p>
        </div>
        <span className={`text-xs ${feed?.live ? 'text-success' : 'text-muted-foreground'}`}>
          {feed?.live ? '● Live — new alerts appear instantly' : '○ Reconnecting to live alerts…'}
        </span>
      </div>

      <div className="flex flex-wrap items-center gap-2">
        <div className="relative w-full sm:w-72">
          <Search className="absolute left-2.5 top-2.5 h-4 w-4 text-muted-foreground" />
          <Input
            value={searchInput}
            onChange={(e) => setSearchInput(e.target.value)}
            placeholder="Search employee, PC, details…"
            className="pl-8"
          />
        </div>
        <select
          value={filters.type}
          onChange={(e) => setFilters({ type: e.target.value })}
          className="h-9 rounded-md border border-input bg-background px-2 text-sm"
        >
          <option value="">All alert types</option>
          {TYPE_OPTIONS.map((t) => (
            <option key={t} value={t}>
              {label(t)}
            </option>
          ))}
        </select>
        <select
          value={filters.severity}
          onChange={(e) => setFilters({ severity: e.target.value })}
          className="h-9 rounded-md border border-input bg-background px-2 text-sm"
        >
          <option value="">All levels</option>
          <option value="critical">Critical</option>
          <option value="high">High</option>
          <option value="medium">Medium</option>
          <option value="low">Low</option>
        </select>
        <div className="flex rounded-md border border-input p-0.5">
          {[
            ['today', 'Today'],
            ['7d', 'Last 7 days'],
            ['all', 'All time'],
          ].map(([k, l]) => (
            <button
              key={k}
              onClick={() => setFilters({ preset: k })}
              className={`rounded px-2.5 py-1 text-sm ${filters.preset === k ? 'bg-primary text-primary-foreground' : 'hover:bg-muted'}`}
            >
              {l}
            </button>
          ))}
        </div>
        <div className="flex rounded-md border border-input p-0.5">
          {[
            ['pc', 'By system'],
            ['list', 'All alerts'],
          ].map(([k, l]) => (
            <button
              key={k}
              onClick={() => setFilters({ group: k, pc: '', emp: '', open: '' })}
              className={`rounded px-2.5 py-1 text-sm ${view === k && !filters.pc && !filters.emp ? 'bg-primary text-primary-foreground' : 'hover:bg-muted'}`}
            >
              {l}
            </button>
          ))}
        </div>
        <span className="ml-auto text-sm text-muted-foreground">
          {total} alert{total === 1 ? '' : 's'}
          {view === 'pc' && ` on ${systems.length} system${systems.length === 1 ? '' : 's'}`}
        </span>
      </div>

      {(filters.pc || filters.emp) && (
        <div className="flex flex-wrap items-center gap-2 text-sm">
          <span className="text-muted-foreground">Showing:</span>
          {filters.pc && (
            <span className="flex items-center gap-1.5 rounded-full bg-primary/10 px-3 py-1">
              <Monitor className="h-3.5 w-3.5" />
              {filters.pc === NONE ? 'No PC recorded' : filters.pc}
              <button aria-label="Show every system" onClick={() => setFilters({ pc: '', open: '' })}>
                <X className="h-3.5 w-3.5" />
              </button>
            </span>
          )}
          {filters.emp && (
            <span className="flex items-center gap-1.5 rounded-full bg-primary/10 px-3 py-1">
              <User className="h-3.5 w-3.5" />
              {filters.emp === NONE ? 'Nobody signed in' : (alerts[0]?.employeeName ? `${alerts[0].employeeName} (${filters.emp})` : filters.emp)}
              <button aria-label="Show every user" onClick={() => setFilters({ emp: '', open: '' })}>
                <X className="h-3.5 w-3.5" />
              </button>
            </span>
          )}
          <button
            type="button"
            onClick={() => setFilters({ group: 'pc', pc: '', emp: '', open: '' })}
            className="inline-flex items-center gap-1.5 rounded-lg border border-border bg-card px-3 py-1.5 text-sm font-medium text-foreground shadow-sm transition-colors hover:border-primary/40 hover:bg-primary/5 hover:text-primary focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-primary/40"
          >
            <ArrowLeft className="h-4 w-4" />
            Back to all systems
          </button>
        </div>
      )}

      {view === 'pc' &&
        (groups.isLoading ? (
          <div className="flex justify-center rounded-xl border border-border bg-card py-16">
            <Loader2 className="h-6 w-6 animate-spin text-primary" />
          </div>
        ) : groups.isError ? (
          <div className="rounded-xl border border-destructive/40 bg-destructive/5 p-6 text-sm text-destructive">
            {groups.error instanceof Error ? groups.error.message : 'Could not load the alerts.'}
          </div>
        ) : systems.length === 0 ? (
          <div className="rounded-xl border border-border bg-card py-16 text-center text-sm text-muted-foreground">
            <AlertTriangle className="mx-auto mb-2 h-6 w-6 opacity-50" />
            No alerts for these filters.
          </div>
        ) : (
          <>
            <SystemGroups systems={systems} onOpen={(pc, emp) => setFilters({ group: 'list', pc, emp: emp ?? '', open: '' })} />
            {groups.data?.truncated && (
              <p className="text-center text-xs text-muted-foreground">
                Showing the busiest systems and users only — narrow the dates or filters to see the rest.
              </p>
            )}
          </>
        ))}

      <div className={`overflow-hidden rounded-xl border border-border bg-card ${view === 'pc' ? 'hidden' : ''}`}>
        {query.isLoading ? (
          <div className="flex justify-center py-16">
            <Loader2 className="h-6 w-6 animate-spin text-primary" />
          </div>
        ) : alerts.length === 0 ? (
          <div className="py-16 text-center text-sm text-muted-foreground">
            <AlertTriangle className="mx-auto mb-2 h-6 w-6 opacity-50" />
            No alerts for these filters.
          </div>
        ) : (
          <table className="w-full text-sm">
            <thead className="bg-muted/40 text-left text-xs uppercase tracking-wide text-muted-foreground">
              <tr>
                <th className="px-3 py-2">Time</th>
                <th className="px-3 py-2">Alert</th>
                <th className="px-3 py-2">Employee · PC</th>
                <th className="px-3 py-2">What happened</th>
                <th className="px-3 py-2">Result</th>
              </tr>
            </thead>
            <tbody>
              {alerts.map((a) => (
                <tr
                  key={a.id}
                  onClick={() => setFilters({ open: a.id })}
                  className="cursor-pointer border-t border-border align-top hover:bg-muted/40"
                >
                  <td className="whitespace-nowrap px-3 py-2.5 text-muted-foreground">
                    {new Date(a.occurredAt).toLocaleString()}
                  </td>
                  <td className="px-3 py-2.5">
                    <div className="flex items-center gap-2">
                      <span className={`rounded px-1.5 py-0.5 text-[10px] font-bold uppercase ${SEVERITY_STYLE[a.severity] ?? ''}`}>
                        {a.severity}
                      </span>
                      <span className="font-medium">{label(a.type)}</span>
                    </div>
                  </td>
                  <td className="px-3 py-2.5">
                    <p className="font-medium">{a.employeeName || a.employeeId || '—'}</p>
                    <p className="text-xs text-muted-foreground">{a.pcName || a.machineId || '—'}</p>
                  </td>
                  <td className="max-w-[520px] px-3 py-2.5 text-muted-foreground">
                    <p className="line-clamp-2">{describe(a)}</p>
                    {(a.hasSnapshot || a.hasScreen) && <p className="mt-0.5 text-xs text-primary">📷 photo attached</p>}
                  </td>
                  <td className="whitespace-nowrap px-3 py-2.5">{ACTION_LABELS[a.actionTaken] ?? titleize(a.actionTaken)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
        <div ref={sentinel} />
        {query.isFetchingNextPage && (
          <p className="py-3 text-center text-xs text-muted-foreground">Loading more…</p>
        )}
        {!query.hasNextPage && alerts.length > 0 && (
          <p className="py-3 text-center text-xs text-muted-foreground">Showing all {alerts.length}</p>
        )}
      </div>

      <Dialog open={!!open} onOpenChange={(o) => !o && setFilters({ open: '' })}>
        <DialogContent className="max-w-[min(96vw,1600px)] max-h-[94vh] overflow-y-auto">
          {open && (
            <>
              <DialogHeader>
                <DialogTitle className="flex items-center gap-2">
                  <span className={`rounded px-1.5 py-0.5 text-[10px] font-bold uppercase ${SEVERITY_STYLE[open.severity] ?? ''}`}>
                    {open.severity}
                  </span>
                  {label(open.type)}
                </DialogTitle>
              </DialogHeader>
              <dl className="grid grid-cols-[140px_1fr] gap-x-4 gap-y-2 text-sm">
                <dt className="text-muted-foreground">When</dt>
                <dd>{new Date(open.occurredAt).toLocaleString()}</dd>
                <dt className="text-muted-foreground">Employee</dt>
                <dd>{open.employeeName || open.employeeId || '—'}</dd>
                <dt className="text-muted-foreground">PC</dt>
                <dd>{open.pcName || open.machineId || '—'}</dd>
                <dt className="text-muted-foreground">What happened</dt>
                <dd className="whitespace-pre-wrap break-words">{describe(open)}</dd>
                <dt className="text-muted-foreground">Result</dt>
                <dd>{ACTION_LABELS[open.actionTaken] ?? titleize(open.actionTaken)}</dd>
              </dl>
              {(open.hasSnapshot || open.hasScreen) && (
                <div className="mt-2 grid gap-3 sm:grid-cols-2">
                  {open.hasSnapshot && (
                    <figure>
                      <figcaption className="mb-1 text-xs text-muted-foreground">Camera at the moment of the alert</figcaption>
                      {/* eslint-disable-next-line @next/next/no-img-element */}
                      <a href={screenGuardApi.snapshotSrc(open.id)} target="_blank" rel="noreferrer" title="Open full size">
                        <img src={screenGuardApi.snapshotSrc(open.id)} alt="Camera" className="w-full rounded-md bg-muted" />
                      </a>
                    </figure>
                  )}
                  {open.hasScreen && (
                    <figure>
                      <figcaption className="mb-1 text-xs text-muted-foreground">Screen at the moment of the alert</figcaption>
                      {/* eslint-disable-next-line @next/next/no-img-element */}
                      <a href={screenGuardApi.screenSrc(open.id)} target="_blank" rel="noreferrer" title="Open full size">
                        <img src={screenGuardApi.screenSrc(open.id)} alt="Screen" className="w-full rounded-md bg-muted" />
                      </a>
                    </figure>
                  )}
                </div>
              )}
            </>
          )}
        </DialogContent>
      </Dialog>
    </div>
  );
}

export default function AllAlertsPage() {
  return (
    <Suspense
      fallback={
        <div className="flex justify-center py-16">
          <Loader2 className="h-6 w-6 animate-spin text-primary" />
        </div>
      }
    >
      <AlertsInner />
    </Suspense>
  );
}
