'use client';

import { useEffect, useRef } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { RefreshCw, AlertTriangle, CheckCircle2 } from 'lucide-react';
import { ciisSyncApi } from '@/lib/api';
import { formatRelative } from '@/lib/format';

/** Small label on employees that come from CIIS. */
export function CiisBadge() {
  return (
    <span
      title="Synced from CIIS. Name, email and department are managed in CIIS."
      className="inline-flex items-center rounded border border-primary/30 bg-primary/10 px-1.5 py-0.5 text-[10px] font-semibold uppercase tracking-wide text-primary"
    >
      CIIS
    </span>
  );
}

// Changes arrive by server push (/integration/ciis/events, below), within a second of the
// save in CIIS. This slow poll is only a safety net for when the push stream is down.
const CIIS_STATUS_POLL_MS = 30_000;
const EMPLOYEE_QUERY_KEYS = ['employees', 'employee-detail', 'dashboard', 'ciis-sync-status'];

function useCiisSyncStatus() {
  return useQuery({
    queryKey: ['ciis-sync-status'],
    queryFn: () => ciisSyncApi.status(),
    refetchInterval: CIIS_STATUS_POLL_MS,
    retry: false,
  });
}

/**
 * Mounted once in the signed-in app layout. The Alpha server pushes "employees-changed"
 * over Server-Sent Events the moment a CIIS sync adds, updates or removes someone; the
 * watcher then refreshes every employee-related query on whatever page is open, so CIIS
 * changes appear instantly without a page reload. Renders nothing.
 */
export function CiisSyncWatcher() {
  const queryClient = useQueryClient();
  const { data } = useCiisSyncStatus();

  // Instant path: server push. EventSource reconnects by itself after a drop.
  useEffect(() => {
    if (typeof window === 'undefined' || typeof EventSource === 'undefined') return;
    const es = new EventSource('/api/v1/integration/ciis/events');
    const refresh = () => {
      for (const key of EMPLOYEE_QUERY_KEYS) {
        queryClient.invalidateQueries({ queryKey: [key] });
      }
    };
    es.addEventListener('employees-changed', refresh);
    return () => {
      es.removeEventListener('employees-changed', refresh);
      es.close();
    };
  }, [queryClient]);

  // Safety net: if a push was missed, the slow status poll notices the new sync run.
  const lastRun = useRef<string | null | undefined>(undefined);
  useEffect(() => {
    if (!data) return;
    if (lastRun.current !== undefined && lastRun.current !== data.lastRunAt) {
      for (const key of EMPLOYEE_QUERY_KEYS) {
        if (key !== 'ciis-sync-status') queryClient.invalidateQueries({ queryKey: [key] });
      }
    }
    lastRun.current = data.lastRunAt;
  }, [data, queryClient]);
  return null;
}

/** One-line status of the CIIS → Alpha employee sync above the Employees table. */
export function CiisSyncBanner() {
  const { data, isError } = useCiisSyncStatus();

  if (isError || !data) return null;
  if (!data.enabled && data.ciisEmployees === 0) return null;

  const failed = data.lastStatus === 'failed';
  const partial = data.lastStatus === 'partial';
  const Icon = failed || partial ? AlertTriangle : data.lastRunAt ? CheckCircle2 : RefreshCw;
  const tone = failed
    ? 'border-destructive/40 bg-destructive/10 text-destructive'
    : partial
      ? 'border-amber-500/40 bg-amber-500/10 text-amber-700 dark:text-amber-400'
      : 'border-border bg-card text-muted-foreground';

  let message: string;
  if (!data.enabled) {
    message = 'CIIS sync is turned off on the server. Employees from CIIS are no longer updated.';
  } else if (!data.lastRunAt) {
    message = 'Waiting for the first sync from CIIS…';
  } else if (failed) {
    const ok = data.lastSuccessfulAt ? ` Last successful sync ${formatRelative(data.lastSuccessfulAt)}.` : '';
    message = `Last sync from CIIS failed: ${data.lastError}.${ok}`;
  } else {
    const changes = [
      data.lastCreated && `${data.lastCreated} added`,
      data.lastUpdated && `${data.lastUpdated} updated`,
      data.lastDeactivated && `${data.lastDeactivated} removed`,
      data.lastSkipped && `${data.lastSkipped} skipped`,
    ].filter(Boolean);
    message = `Synced from CIIS ${formatRelative(data.lastRunAt)}${changes.length ? ` (${changes.join(', ')})` : ''}.`;
  }

  return (
    <div className={`flex flex-wrap items-center gap-x-3 gap-y-1 rounded-lg border px-3 py-2 text-sm ${tone}`}>
      <Icon className="h-4 w-4 shrink-0" />
      <span className="font-medium text-foreground">{data.ciisEmployees} employees from CIIS</span>
      <span className="min-w-0">{message}</span>
      {partial && data.lastSkippedDetail.length > 0 && (
        <span className="w-full text-xs">
          {data.lastSkippedDetail.map(s => `${s.name || 'CIIS #' + s.sourceId}: ${s.reason}`).join(' · ')}
        </span>
      )}
    </div>
  );
}
