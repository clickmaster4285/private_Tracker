'use client';

// User Logs: everything ONE employee did, newest first, in one list — sign-in / sign-out, lock /
// unlock, power on / off, every program opened, every web page, files and folders, every security
// alert and every face check. One row per event. Filters (employee, kinds, dates, search) live in
// the URL; the list loads more as you scroll (cursor paging, GET /user-logs).

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { useInfiniteQuery } from '@tanstack/react-query';
import {
  AppWindow,
  FolderOpen,
  Globe,
  Loader2,
  type LucideIcon,
  MonitorCheck,
  ScanFace,
  ScrollText,
  Search,
  ShieldAlert,
} from 'lucide-react';
import { userLogsApi, type UserLogEntry, type UserLogKind } from '@/lib/api';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { ALERT_TYPE_LABELS, titleize } from '@/lib/dlp-labels';
import { formatDateTimeSeconds, formatDuration } from '@/lib/format';
import EmployeeSelector from '@/components/EmployeeSelector';
import { Input } from '@/components/ui/input';

const PAGE_SIZE = 50;

const KINDS: { key: UserLogKind; label: string; icon: LucideIcon; tone: string }[] = [
  { key: 'session', label: 'Sign-in & power', icon: MonitorCheck, tone: 'bg-sky-500/15 text-sky-700 dark:text-sky-300' },
  { key: 'app', label: 'Programs', icon: AppWindow, tone: 'bg-violet-500/15 text-violet-700 dark:text-violet-300' },
  { key: 'web', label: 'Web pages', icon: Globe, tone: 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-300' },
  { key: 'file', label: 'Files & folders', icon: FolderOpen, tone: 'bg-amber-500/15 text-amber-700 dark:text-amber-300' },
  { key: 'alert', label: 'Alerts', icon: ShieldAlert, tone: 'bg-red-500/15 text-red-700 dark:text-red-300' },
  { key: 'face', label: 'Face checks', icon: ScanFace, tone: 'bg-slate-500/15 text-slate-700 dark:text-slate-300' },
];
const KIND_BY_KEY = Object.fromEntries(KINDS.map((k) => [k.key, k])) as Record<UserLogKind, (typeof KINDS)[number]>;

/** Plain words for the event types the PCs send. Anything not listed is shown title-cased. */
const TYPE_LABELS: Record<string, string> = {
  power_on: 'PC switched on',
  power_off: 'PC switched off',
  resume: 'PC woke from sleep',
  os_login: 'Signed in to Windows',
  os_logout: 'Signed out of Windows',
  screen_lock: 'Screen locked',
  screen_unlock: 'Screen unlocked',
  tracker_login: 'Tracker signed in',
  login: 'Tracker signed in',
  ui_hidden: 'Tracker window hidden',
  idle_start: 'Went idle (no keyboard or mouse)',
  idle_end: 'Back from idle',
  old_data_dropped: 'Old events dropped on the PC',
  app_opened: 'Opened a program',
  web_page: 'Opened a web page',
  download: 'Downloaded a file',
  folder: 'Opened a folder',
  file: 'Opened a file',
  file_manager_tab: 'Opened a folder',
  face_verified: 'Face check passed',
  face_failed: 'Face check failed',
};

const SEVERITY_STYLE: Record<string, string> = {
  critical: 'bg-red-600 text-white',
  high: 'bg-orange-500 text-white',
  medium: 'bg-amber-400/90 text-black',
  low: 'bg-slate-400/80 text-white',
};

function whatHappened(e: UserLogEntry): string {
  if (e.kind === 'alert') return ALERT_TYPE_LABELS[e.type] ?? titleize(e.type);
  return TYPE_LABELS[e.type] ?? titleize(e.type);
}

/** from = start of the range in the browser's time zone; nothing = all time. */
function presetRange(preset: string): { from?: string } {
  const d = new Date();
  if (preset === 'today') {
    d.setHours(0, 0, 0, 0);
    return { from: d.toISOString() };
  }
  if (preset === '7d') {
    d.setDate(d.getDate() - 7);
    return { from: d.toISOString() };
  }
  if (preset === '30d') {
    d.setDate(d.getDate() - 30);
    return { from: d.toISOString() };
  }
  return {};
}

/** "app,web" ↔ the set of switched-on kinds. Empty = every kind. */
function parseKinds(raw: string): Set<UserLogKind> {
  const known = new Set(KINDS.map((k) => k.key));
  return new Set(raw.split(',').filter((k): k is UserLogKind => known.has(k as UserLogKind)));
}

function UserLogsInner() {
  const [filters, setFilters] = useUrlQueryState(
    { employee: {}, kinds: {}, preset: {}, q: {} },
    { employee: '', kinds: '', preset: 'today', q: '' },
  );
  const [searchInput, setSearchInput] = useState(filters.q);
  useEffect(() => {
    const t = setTimeout(() => {
      if (searchInput !== filters.q) setFilters({ q: searchInput });
    }, 400);
    return () => clearTimeout(t);
  }, [searchInput, filters.q, setFilters]);

  const chosen = useMemo(() => parseKinds(filters.kinds), [filters.kinds]);
  function toggleKind(k: UserLogKind) {
    const next = new Set(chosen);
    if (next.has(k)) next.delete(k);
    else next.add(k);
    // Every kind switched on is the same as none: keep the URL short.
    setFilters({ kinds: next.size === KINDS.length ? '' : KINDS.filter((x) => next.has(x.key)).map((x) => x.key).join(',') });
  }

  const range = useMemo(() => presetRange(filters.preset), [filters.preset]);
  const query = useInfiniteQuery({
    queryKey: ['user-logs', filters.employee, filters.kinds, filters.preset, filters.q],
    enabled: !!filters.employee,
    initialPageParam: '',
    queryFn: ({ pageParam }) =>
      userLogsApi.list({
        employeeId: filters.employee,
        kinds: filters.kinds || undefined,
        from: range.from,
        q: filters.q || undefined,
        cursor: pageParam || undefined,
        limit: PAGE_SIZE,
      }),
    getNextPageParam: (last) => last.nextCursor || undefined,
  });
  const rows = useMemo(() => query.data?.pages.flatMap((p) => p.data ?? []) ?? [], [query.data]);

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

  return (
    <div className="space-y-5">
      <div>
        <h2 className="flex items-center gap-2 text-xl font-bold">
          <ScrollText className="h-5 w-5 text-primary" /> User Logs
        </h2>
        <p className="mt-1 max-w-3xl text-sm text-muted-foreground">
          Everything one employee did, newest first: sign-in and sign-out, lock and unlock, power on and off,
          every program and web page opened, files and folders, security alerts and face checks.
        </p>
      </div>

      <div className="flex flex-wrap items-center gap-2">
        <EmployeeSelector
          value={filters.employee}
          className="max-w-none sm:w-64"
          onChange={(emp) => setFilters({ employee: emp?.employeeId ?? '' })}
        />
        <div className="relative w-full sm:w-72">
          <Search className="absolute left-2.5 top-2.5 h-4 w-4 text-muted-foreground" />
          <Input
            value={searchInput}
            onChange={(e) => setSearchInput(e.target.value)}
            placeholder="Search program, page, address, details…"
            className="pl-8"
          />
        </div>
        <div className="flex rounded-md border border-input p-0.5">
          {[
            ['today', 'Today'],
            ['7d', 'Last 7 days'],
            ['30d', 'Last 30 days'],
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
      </div>

      <div className="flex flex-wrap items-center gap-2">
        <span className="text-sm text-muted-foreground">Show:</span>
        {KINDS.map((k) => {
          const on = chosen.size === 0 || chosen.has(k.key);
          const Icon = k.icon;
          return (
            <button
              key={k.key}
              onClick={() => toggleKind(k.key)}
              aria-pressed={on}
              className={`flex items-center gap-1.5 rounded-full border px-3 py-1 text-sm transition ${
                on ? `border-transparent ${k.tone}` : 'border-input text-muted-foreground opacity-60 hover:opacity-100'
              }`}
            >
              <Icon className="h-3.5 w-3.5" />
              {k.label}
            </button>
          );
        })}
      </div>

      {!filters.employee ? (
        <div className="rounded-lg border border-dashed p-10 text-center text-sm text-muted-foreground">
          Choose an employee to see their logs.
        </div>
      ) : query.isLoading ? (
        <div className="flex justify-center py-16">
          <Loader2 className="h-6 w-6 animate-spin text-primary" />
        </div>
      ) : query.isError ? (
        <div className="rounded-lg border border-destructive/40 bg-destructive/5 p-6 text-sm text-destructive">
          {query.error instanceof Error ? query.error.message : 'Could not load the logs.'}
        </div>
      ) : rows.length === 0 ? (
        <div className="rounded-lg border border-dashed p-10 text-center text-sm text-muted-foreground">
          Nothing recorded for this employee with these filters.
        </div>
      ) : (
        <div className="overflow-x-auto rounded-lg border">
          <table className="w-full table-fixed text-sm">
            <thead className="bg-muted/50 text-left text-xs uppercase text-muted-foreground">
              <tr>
                <th className="w-44 px-3 py-2">Time</th>
                <th className="w-40 px-3 py-2">Kind</th>
                <th className="w-64 px-3 py-2">What happened</th>
                <th className="px-3 py-2">Details</th>
              </tr>
            </thead>
            <tbody className="divide-y">
              {rows.map((e) => {
                const k = KIND_BY_KEY[e.kind];
                const Icon = k?.icon ?? ScrollText;
                return (
                  <tr key={e.kind + ':' + e.id} className="align-top hover:bg-muted/30">
                    <td className="whitespace-nowrap px-3 py-2 text-muted-foreground">
                      {formatDateTimeSeconds(e.at)}
                      {e.endedAt && <div className="text-xs">for {formatDuration(e.at, e.endedAt)}</div>}
                    </td>
                    <td className="px-3 py-2">
                      <span className={`inline-flex items-center gap-1.5 rounded-full px-2 py-0.5 text-xs ${k?.tone ?? ''}`}>
                        <Icon className="h-3.5 w-3.5" />
                        {k?.label ?? e.kind}
                      </span>
                    </td>
                    <td className="px-3 py-2">
                      <span className="font-medium">{whatHappened(e)}</span>
                      {e.severity && (
                        <span className={`ml-2 rounded px-1.5 py-0.5 text-[10px] uppercase ${SEVERITY_STYLE[e.severity] ?? ''}`}>
                          {e.severity}
                        </span>
                      )}
                    </td>
                    <td className="px-3 py-2">
                      {e.title && <div className="break-words">{e.title}</div>}
                      {e.detail && <div className="break-all text-xs text-muted-foreground">{e.detail}</div>}
                      {!e.title && !e.detail && <span className="text-muted-foreground">—</span>}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      )}

      <div ref={sentinel} />
      {query.isFetchingNextPage && (
        <div className="flex items-center justify-center gap-2 py-3 text-sm text-muted-foreground">
          <Loader2 className="h-4 w-4 animate-spin" /> Loading more…
        </div>
      )}
      {!!filters.employee && rows.length > 0 && !query.hasNextPage && !query.isFetchingNextPage && (
        <p className="py-2 text-center text-xs text-muted-foreground">Showing all {rows.length} event{rows.length === 1 ? '' : 's'}</p>
      )}
    </div>
  );
}

export default function UserLogsPage() {
  return (
    <Suspense
      fallback={
        <div className="flex min-h-[400px] items-center justify-center">
          <Loader2 className="h-8 w-8 animate-spin text-primary" />
        </div>
      }
    >
      <UserLogsInner />
    </Suspense>
  );
}
