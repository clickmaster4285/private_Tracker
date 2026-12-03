'use client';

// All Alerts: every alert from every PC in one list (USB plug in / out, blocked apps and downloads,
// phone at the screen, more than one person, unknown person, camera stopped / covered, screen
// locked, malware, antivirus tampering, DLP rule hits …). One row per event — nothing is merged.
// New alerts appear on their own (live feed); filters live in the URL.

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { useInfiniteQuery } from '@tanstack/react-query';
import { useSearchParams } from 'next/navigation';
import { AlertTriangle, Loader2, Search, Siren } from 'lucide-react';
import { dlpApi, screenGuardApi, type DlpAlert } from '@/lib/api';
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

function AlertsInner() {
  const feed = useAlertFeed();
  const params = useSearchParams();
  const [filters, setFilters] = useUrlQueryState(
    { q: {}, type: {}, severity: {}, preset: {}, open: {} },
    { q: '', type: '', severity: '', preset: 'today', open: '' },
  );
  const [searchInput, setSearchInput] = useState(filters.q);
  useEffect(() => {
    const t = setTimeout(() => {
      if (searchInput !== filters.q) setFilters({ q: searchInput });
    }, 400);
    return () => clearTimeout(t);
  }, [searchInput, filters.q, setFilters]);

  const range = useMemo(() => presetRange(filters.preset), [filters.preset]);
  const query = useInfiniteQuery({
    queryKey: ['all-alerts', filters.q, filters.type, filters.severity, filters.preset],
    initialPageParam: 1,
    queryFn: ({ pageParam }) =>
      dlpApi.alerts.list({
        q: filters.q || undefined,
        type: filters.type || undefined,
        severity: filters.severity || undefined,
        dateFrom: range.dateFrom,
        page: pageParam,
        perPage: PER_PAGE,
      }),
    getNextPageParam: (last) => (last.page * last.perPage < last.total ? last.page + 1 : undefined),
  });
  const alerts = useMemo(() => query.data?.pages.flatMap((p) => p.alerts ?? []) ?? [], [query.data]);
  const total = query.data?.pages[0]?.total ?? 0;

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
        <span className="ml-auto text-sm text-muted-foreground">{total} alert{total === 1 ? '' : 's'}</span>
      </div>

      <div className="overflow-hidden rounded-xl border border-border bg-card">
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
        <DialogContent className="max-w-4xl">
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
                      <img src={screenGuardApi.snapshotSrc(open.id)} alt="Camera" className="w-full rounded-md bg-muted" />
                    </figure>
                  )}
                  {open.hasScreen && (
                    <figure>
                      <figcaption className="mb-1 text-xs text-muted-foreground">Screen at the moment of the alert</figcaption>
                      {/* eslint-disable-next-line @next/next/no-img-element */}
                      <img src={screenGuardApi.screenSrc(open.id)} alt="Screen" className="w-full rounded-md bg-muted" />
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
