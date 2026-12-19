'use client'

import { Suspense, useState, useMemo, useEffect } from 'react';
import { Search, ChevronDown, ChevronRight, Loader2, Monitor, Globe, ExternalLink, Terminal, FileText } from 'lucide-react';
import { useQuery, keepPreviousData } from '@tanstack/react-query';
import { appSessionsApi, appItemsApi, employeesApi, type AppItem, type AppSession } from '@/lib/api';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import SessionStatusBadge, { sessionStatus } from '@/components/sessions/SessionStatusBadge';
import { formatRelative } from '@/lib/format';
import EmployeeSelector from '@/components/EmployeeSelector';
import { useLiveRefresh, LiveRefreshBar } from '@/components/logs/LiveRefresh';

const PER_PAGE = 50;

export default function ComprehensiveLogs() {
  return (
    <Suspense fallback={<div className="flex items-center justify-center min-h-[400px]"><Loader2 className="w-8 h-8 animate-spin text-primary" /></div>}>
      <ComprehensiveLogsBody />
    </Suspense>
  );
}

function isoDay(d: Date) {
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
}

/** Local-day bounds as RFC3339, so the server filters by the viewer's calendar day. */
function dayStart(day: string) {
  return day ? new Date(`${day}T00:00:00`).toISOString() : undefined;
}
function dayEnd(day: string) {
  return day ? new Date(`${day}T23:59:59.999`).toISOString() : undefined;
}

function ComprehensiveLogsBody() {
  // URL-synced filters so a deep link (?employee=…&q=…&from=…&to=…&page=2) lands on the same list.
  const [urlFilters, setUrlFilters] = useUrlQueryState(
    { employee: {}, q: {}, page: {}, from: {}, to: {} },
    { employee: '', q: '', page: '1', from: '', to: '' },
  );
  const selectedEmployee = urlFilters.employee;
  const setSelectedEmployee = (next: string) => setUrlFilters({ employee: next, page: '1' });
  const searchQuery = urlFilters.q;
  const from = urlFilters.from;
  const to = urlFilters.to;

  // Debounced mirror of the search box.
  const [searchInput, setSearchInput] = useState(searchQuery);
  useEffect(() => { setSearchInput(searchQuery); }, [searchQuery]);
  useEffect(() => {
    const t = setTimeout(() => {
      if (searchInput !== searchQuery) setUrlFilters({ q: searchInput, page: '1' });
    }, 400);
    return () => clearTimeout(t);
  }, [searchInput, searchQuery, setUrlFilters]);
  const page = Number(urlFilters.page) || 1;
  const setPage = (next: number) => setUrlFilters({ page: String(next) });

  const [expandedSession, setExpandedSession] = useState<string | null>(null);
  const { live, setLive, refetchInterval } = useLiveRefresh();

  const range = { dateFrom: dayStart(from), dateTo: dayEnd(to) };

  const sessionsQuery = useQuery({
    queryKey: ['app-sessions', { employeeId: selectedEmployee, search: searchQuery, page, ...range }],
    queryFn: () => appSessionsApi.list({
      employeeId: selectedEmployee || undefined,
      search: searchQuery || undefined,
      page,
      perPage: PER_PAGE,
      ...range,
    }),
    placeholderData: keepPreviousData,
    refetchInterval,
  });
  const sessions = sessionsQuery.data?.data || [];
  const totalPages = sessionsQuery.data?.totalPages || 1;
  const total = sessionsQuery.data?.total ?? 0;

  // Recent tabs / pages / terminals in the same window, grouped under their app session.
  // (All item types: the tracker reports browser_tab, tab, terminal, file …)
  const itemsQuery = useQuery({
    queryKey: ['app-items', { employeeId: selectedEmployee, ...range }],
    queryFn: () => appItemsApi.list({
      employeeId: selectedEmployee || undefined,
      perPage: 100,
      ...range,
    }),
    placeholderData: keepPreviousData,
    refetchInterval,
  });
  const urlsBySession = useMemo(() => {
    const map = new Map<string, AppItem[]>();
    for (const item of (itemsQuery.data?.data || []) as AppItem[]) {
      if (!item.appSessionId) continue;
      if (!map.has(item.appSessionId)) map.set(item.appSessionId, []);
      map.get(item.appSessionId)!.push(item);
    }
    return map;
  }, [itemsQuery.data]);

  // Employee codes → names for the Employee column.
  const employeesQuery = useQuery({
    queryKey: ['employees', 'names'],
    queryFn: () => employeesApi.list({ page: 1, perPage: 100 }),
    staleTime: 5 * 60 * 1000,
  });
  const nameByCode = useMemo(() => {
    const m = new Map<string, string>();
    for (const e of employeesQuery.data?.data || []) m.set(e.employeeId, e.name);
    return m;
  }, [employeesQuery.data]);

  const fieldCls = 'bg-card border border-border rounded-lg px-3 py-2 text-sm text-foreground';
  const { isLoading, error } = sessionsQuery;

  return (
    <div className="space-y-4 animate-fade-in">
      {/* Filters */}
      <div className="flex flex-col xl:flex-row gap-3 xl:items-center">
        <div className="flex flex-col sm:flex-row flex-wrap gap-3 flex-1">
          <EmployeeSelector
            value={selectedEmployee}
            allowAll
            className="max-w-none sm:w-64"
            onChange={(emp) => setSelectedEmployee(emp?.employeeId ?? '')}
          />
          <div className="flex items-center bg-card border border-border rounded-lg px-3 py-2 gap-2 flex-1 max-w-sm">
            <Search className="w-4 h-4 text-muted-foreground" />
            <input
              value={searchInput}
              onChange={e => setSearchInput(e.target.value)}
              placeholder="Search by process or window..."
              className="bg-transparent border-none outline-none text-sm flex-1 text-foreground placeholder:text-muted-foreground"
            />
          </div>
          <input type="date" value={from} max={to || isoDay(new Date())} onChange={(e) => setUrlFilters({ from: e.target.value, page: '1' })} className={fieldCls} aria-label="From date" />
          <input type="date" value={to} min={from || undefined} onChange={(e) => setUrlFilters({ to: e.target.value, page: '1' })} className={fieldCls} aria-label="To date" />
        </div>
        <div className="flex items-center gap-3">
          <div className="text-sm text-muted-foreground bg-card border border-border rounded-lg px-3 py-2 whitespace-nowrap">
            {total.toLocaleString()} app sessions
          </div>
          <LiveRefreshBar
            live={live}
            setLive={setLive}
            updatedAt={sessionsQuery.dataUpdatedAt}
            fetching={sessionsQuery.isFetching}
            onRefresh={() => { sessionsQuery.refetch(); itemsQuery.refetch(); }}
          />
        </div>
      </div>

      {isLoading && (
        <div className="flex items-center justify-center py-12">
          <Loader2 className="w-6 h-6 animate-spin text-primary" />
        </div>
      )}

      {error && (
        <div className="text-center py-12">
          <p className="text-destructive">Failed to load app sessions: {(error as Error).message}</p>
        </div>
      )}

      {!isLoading && !error && (
        <div className="bg-card rounded-xl border border-border overflow-x-auto">
          {sessions.length === 0 ? (
            <div className="text-center py-12 text-muted-foreground text-sm">
              No app sessions found{from || to ? ' in this date range' : ''}
            </div>
          ) : (
            <table className="w-full min-w-[760px]">
              <thead>
                <tr className="border-b border-border">
                  <th className="w-8" />
                  <th className="text-left px-4 py-3 text-sm font-semibold text-muted-foreground">Application</th>
                  <th className="text-left px-4 py-3 text-sm font-semibold text-muted-foreground">Employee</th>
                  <th className="text-left px-4 py-3 text-sm font-semibold text-muted-foreground">Platform</th>
                  <th className="text-left px-4 py-3 text-sm font-semibold text-muted-foreground">When</th>
                  <th className="text-left px-4 py-3 text-sm font-semibold text-muted-foreground">Duration</th>
                </tr>
              </thead>
              <tbody>
                {sessions.map(session => (
                  <SessionRow
                    key={session.id}
                    session={session}
                    employeeName={nameByCode.get(session.employeeId)}
                    previewItems={urlsBySession.get(session.id) || []}
                    expanded={expandedSession === session.id}
                    onToggle={() => setExpandedSession(expandedSession === session.id ? null : session.id)}
                    refetchInterval={refetchInterval}
                  />
                ))}
              </tbody>
            </table>
          )}
          {totalPages > 1 && (
            <div className="flex items-center justify-between px-4 py-3 border-t border-border">
              <p className="text-sm text-muted-foreground">Page {page} of {totalPages}</p>
              <div className="flex gap-2">
                <button
                  onClick={() => setPage(Math.max(1, page - 1))}
                  disabled={page <= 1}
                  className="px-3 py-1 rounded border border-border text-sm disabled:opacity-50 hover:bg-muted"
                >
                  Previous
                </button>
                <button
                  onClick={() => setPage(Math.min(totalPages, page + 1))}
                  disabled={page >= totalPages}
                  className="px-3 py-1 rounded border border-border text-sm disabled:opacity-50 hover:bg-muted"
                >
                  Next
                </button>
              </div>
            </div>
          )}
        </div>
      )}
    </div>
  );
}

function SessionRow({
  session, employeeName, previewItems, expanded, onToggle, refetchInterval,
}: {
  session: AppSession;
  employeeName?: string;
  previewItems: AppItem[];
  expanded: boolean;
  onToggle: () => void;
  refetchInterval: number | false;
}) {
  // Expanded: load every item of this one session, not just the preview window.
  const detail = useQuery({
    queryKey: ['app-items', 'session', session.id],
    queryFn: () => appItemsApi.list({ appSessionId: session.id, perPage: 100 }),
    enabled: expanded,
    refetchInterval: expanded ? refetchInterval : false,
  });
  const items = expanded ? ((detail.data?.data || previewItems) as AppItem[]) : previewItems;
  const shown = expanded ? items : items.slice(0, 3);
  const status = sessionStatus(session);

  let end: string;
  if (session.endedAt) end = session.endedAt;
  else if ((status === 'STALE' || status === 'OFFLINE') && session.lastSyncAt) end = session.lastSyncAt;
  else end = new Date().toISOString();

  return (
    <tr className="border-b border-border last:border-0 align-top hover:bg-muted/20">
      <td className="pl-3 py-3">
        <button type="button" onClick={onToggle} className="text-muted-foreground hover:text-foreground" aria-label={expanded ? 'Collapse' : 'Expand'}>
          {expanded ? <ChevronDown className="w-4 h-4" /> : <ChevronRight className="w-4 h-4" />}
        </button>
      </td>
      <td className="px-4 py-3">
        <div className="flex items-center gap-2">
          <div className="w-6 h-6 rounded bg-accent flex items-center justify-center text-accent-foreground">
            <Monitor className="w-3.5 h-3.5" />
          </div>
          <span className="text-sm font-medium text-foreground">{session.processName}</span>
          {items.length > 0 && !expanded && (
            <span className="text-[10px] px-1.5 py-0.5 rounded bg-muted text-muted-foreground">{items.length}</span>
          )}
        </div>
        {session.appDisplayName && session.appDisplayName !== session.processName && (
          <p className="text-xs text-muted-foreground ml-8">{session.appDisplayName}</p>
        )}
        {shown.length > 0 && (
          <div className="mt-1 ml-8 space-y-0.5">
            {shown.map((item) => <ItemLine key={item.id} item={item} withTime={expanded} />)}
            {!expanded && items.length > 3 && (
              <button type="button" onClick={onToggle} className="text-xs text-primary hover:underline">
                +{items.length - 3} more
              </button>
            )}
          </div>
        )}
        {expanded && detail.isLoading && <Loader2 className="w-4 h-4 animate-spin text-primary ml-8 mt-1" />}
        {expanded && !detail.isLoading && items.length === 0 && (
          <p className="text-xs text-muted-foreground ml-8 mt-1">No tabs, pages or files recorded in this session.</p>
        )}
      </td>
      <td className="px-4 py-3 text-sm text-foreground">
        <div>{employeeName || session.employeeId}</div>
        {employeeName && <div className="text-xs text-muted-foreground">{session.employeeId}</div>}
      </td>
      <td className="px-4 py-3">
        <span className="px-2 py-0.5 rounded text-xs bg-primary/10 text-primary">
          {session.platform || 'unknown'}
        </span>
      </td>
      <td className="px-4 py-3 text-sm text-muted-foreground whitespace-nowrap">
        <div>{new Date(session.startedAt).toLocaleDateString()}</div>
        <div className="flex items-center gap-1 text-xs">
          {new Date(session.startedAt).toLocaleTimeString()}
          {session.endedAt ? (
            <span>→ {new Date(session.endedAt).toLocaleTimeString()}</span>
          ) : (
            <SessionStatusBadge
              status={status}
              staleSinceLabel={status === 'OFFLINE' || status === 'STALE' ? formatRelative(session.lastSyncAt) : undefined}
            />
          )}
        </div>
      </td>
      <td className="px-4 py-3 text-sm text-muted-foreground whitespace-nowrap">
        {formatDuration(session.startedAt, end)}
      </td>
    </tr>
  );
}

function ItemLine({ item, withTime }: { item: AppItem; withTime: boolean }) {
  const href = item.url || item.identifier;
  const isUrl = /^https?:\/\//i.test(href || '');
  const text = item.title || item.domain || item.identifier;
  const Icon = item.itemType === 'terminal' ? Terminal : item.itemType?.includes('file') ? FileText : Globe;
  return (
    <span className="text-xs text-muted-foreground flex items-center gap-1 min-w-0">
      {withTime && <span className="font-mono shrink-0">{new Date(item.openedAt).toLocaleTimeString()}</span>}
      {isUrl ? (
        <a href={href} target="_blank" rel="noopener noreferrer" className="text-blue-400 hover:text-blue-300 flex items-center gap-1 min-w-0">
          <ExternalLink className="w-3 h-3 shrink-0" />
          <span className="truncate max-w-[420px]" title={href}>{text}</span>
        </a>
      ) : (
        <>
          <Icon className="w-3 h-3 shrink-0" />
          <span className="truncate max-w-[420px]" title={item.identifier}>{text}</span>
        </>
      )}
    </span>
  );
}

function formatDuration(start: string, end: string): string {
  const diff = new Date(end).getTime() - new Date(start).getTime();
  const mins = Math.floor(diff / 60000);
  if (mins < 1) return '<1m';
  if (mins < 60) return `${mins}m`;
  const hours = Math.floor(mins / 60);
  const remaining = mins % 60;
  return `${hours}h ${remaining}m`;
}
