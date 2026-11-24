'use client';

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { useInfiniteQuery, useMutation, useQuery, useQueryClient, keepPreviousData } from '@tanstack/react-query';
import { toast } from 'sonner';
import Link from 'next/link';
import { AlertTriangle, Clock, Loader2, Lock, LockOpen, ScanEye, ScanFace, ShieldAlert, Smartphone, UserCheck, UserX } from 'lucide-react';
import ActivityFilters from '@/components/journey/ActivityFilters';
import { Dialog, DialogContent, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { useUrlActivityFilter } from '@/hooks/use-url-activity-filter';
import { employeesApi, screenGuardApi, type ScreenGuardEvent, type ScreenGuardLock } from '@/lib/api';

type View = 'alerts' | 'presence' | 'all';

const VIEW_TYPES: Record<View, string | undefined> = {
  alerts: 'CAPTURE_ALERT',
  presence: 'SESSION_START,PERSON_ENTER,PERSON_ABSENT,PERSON_RETURN,SESSION_END',
  all: undefined,
};

const EVENT_LABEL: Record<string, { label: string; className: string }> = {
  CAPTURE_ALERT: { label: 'Capture alert', className: 'bg-red-500/15 text-red-600 dark:text-red-400' },
  PERSON_ENTER: { label: 'P01 in front', className: 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-400' },
  PERSON_RETURN: { label: 'P01 returned', className: 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-400' },
  PERSON_ABSENT: { label: 'P01 away', className: 'bg-amber-500/15 text-amber-700 dark:text-amber-400' },
  SESSION_START: { label: 'Session start', className: 'bg-muted text-muted-foreground' },
  SESSION_END: { label: 'Session end', className: 'bg-muted text-muted-foreground' },
};

function hms(seconds: number | null | undefined): string {
  const s = Math.max(0, Math.round(seconds ?? 0));
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  const sec = s % 60;
  return h > 0 ? `${h}h ${m}m` : m > 0 ? `${m}m ${sec}s` : `${sec}s`;
}

function fmtTime(iso: string): string {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString();
}

function Tile({ icon: Icon, label, value, hint }: { icon: typeof Clock; label: string; value: string; hint?: string }) {
  return (
    <div className="rounded-lg border border-border bg-background p-3">
      <div className="flex items-center gap-2 text-xs text-muted-foreground">
        <Icon className="w-4 h-4" />
        {label}
      </div>
      <div className="mt-1 text-xl font-semibold text-foreground">{value}</div>
      {hint && <div className="text-[11px] text-muted-foreground">{hint}</div>}
    </div>
  );
}

/** PCs locked by a capture alert — only an admin can unlock them. */
function LockedPcs({ employeeId }: { employeeId?: string }) {
  const queryClient = useQueryClient();
  const [confirm, setConfirm] = useState<ScreenGuardLock | null>(null);
  const [note, setNote] = useState('');
  const locks = useQuery({
    queryKey: ['screen-guard', 'locks', employeeId ?? ''],
    queryFn: () => screenGuardApi.locks({ status: 'active', employeeId }),
    refetchInterval: 10_000,
  });
  const unlock = useMutation({
    mutationFn: (l: ScreenGuardLock) => screenGuardApi.unlock(l.id, note.trim() || undefined),
    onSuccess: (_, l) => {
      toast.success(`Unlock sent — ${l.employeeName || l.employeeId}'s PC unlocks within a few seconds`);
      setConfirm(null);
      setNote('');
      queryClient.invalidateQueries({ queryKey: ['screen-guard'] });
    },
    onError: (err: Error) => toast.error(err.message || 'Unlock failed'),
  });
  const rows = locks.data?.data ?? [];
  if (rows.length === 0) return null;

  return (
    <div className="rounded-lg border border-red-500/40 bg-red-500/5 p-3 space-y-2">
      <div className="flex items-center gap-2 text-sm font-semibold text-red-700 dark:text-red-400">
        <Lock className="w-4 h-4" />
        Locked PCs ({rows.length}) — screen capture detected; only an admin can unlock
      </div>
      <div className="space-y-2">
        {rows.map((l) => (
          <div key={l.id} className="flex flex-wrap items-center gap-3 rounded-md border border-border bg-background p-2">
            {l.hasSnapshot ? (
              // eslint-disable-next-line @next/next/no-img-element
              <img src={screenGuardApi.snapshotSrc(l.eventId)} alt="Capture snapshot" className="h-14 w-24 rounded object-cover bg-muted" />
            ) : (
              <div className="h-14 w-24 rounded bg-muted flex items-center justify-center text-[10px] text-muted-foreground">
                snapshot pending
              </div>
            )}
            <div className="min-w-0 flex-1 text-sm">
              <div className="font-medium truncate">
                {l.employeeName || l.employeeId} <span className="text-muted-foreground font-normal">({l.employeeId})</span>
              </div>
              <div className="text-xs text-muted-foreground">
                Locked {fmtTime(l.lockedAt)}
                {l.captureProb != null && ` · capture ${Math.round(l.captureProb * 100)}%`}
              </div>
            </div>
            <button
              type="button"
              onClick={() => setConfirm(l)}
              className="inline-flex h-8 items-center gap-1.5 rounded-md bg-emerald-600 px-3 text-sm font-medium text-white hover:bg-emerald-700"
            >
              <LockOpen className="w-4 h-4" />
              Unlock PC
            </button>
          </div>
        ))}
      </div>

      <Dialog open={!!confirm} onOpenChange={(o) => !o && setConfirm(null)}>
        <DialogContent className="max-w-md">
          <DialogHeader>
            <DialogTitle>Unlock {confirm?.employeeName || confirm?.employeeId}&apos;s PC?</DialogTitle>
          </DialogHeader>
          <p className="text-sm text-muted-foreground">
            The red lock screen on the PC turns into a green &ldquo;This PC has been unlocked&rdquo; screen within a few
            seconds. The unlock is recorded with your name.
          </p>
          <label htmlFor="sg-unlock-message" className="text-sm font-medium">
            Message to the employee <span className="font-normal text-muted-foreground">(optional)</span>
          </label>
          <textarea
            id="sg-unlock-message"
            value={note}
            onChange={(e) => setNote(e.target.value)}
            rows={4}
            maxLength={500}
            placeholder="e.g. Photographing the screen is not allowed. If you need a copy of a document, ask IT. Next time this is reported to HR."
            className="w-full rounded-md border border-border bg-background p-2 text-sm"
          />
          <p className="-mt-1 flex justify-between text-xs text-muted-foreground">
            <span>Shown in large text on the employee&apos;s screen until they press OK.</span>
            <span>{note.length}/500</span>
          </p>
          <div className="flex justify-end gap-2">
            <button type="button" onClick={() => setConfirm(null)} className="h-9 rounded-md border border-border px-3 text-sm">
              Cancel
            </button>
            <button
              type="button"
              disabled={unlock.isPending}
              onClick={() => confirm && unlock.mutate(confirm)}
              className="inline-flex h-9 items-center gap-1.5 rounded-md bg-emerald-600 px-3 text-sm font-medium text-white hover:bg-emerald-700 disabled:opacity-60"
            >
              {unlock.isPending && <Loader2 className="w-4 h-4 animate-spin" />}
              Unlock
            </button>
          </div>
        </DialogContent>
      </Dialog>
    </div>
  );
}

function ScreenGuardInner() {
  const { filter, setFilter, extra, setExtra } = useUrlActivityFilter<{ employeeId: string; view: string }>(
    { employeeId: {}, view: {} },
    { employeeId: '', view: 'alerts' },
    'today',
  );
  const view: View = extra.view === 'presence' || extra.view === 'all' ? extra.view : 'alerts';
  const [open, setOpen] = useState<ScreenGuardEvent | null>(null);

  const employeesQuery = useQuery({
    queryKey: ['employees', 'screen-guard-picker'],
    queryFn: () => employeesApi.list({ page: 1, perPage: 200 }),
  });

  const base = useMemo(
    () => ({
      employeeId: extra.employeeId || undefined,
      from: filter.preset === 'all' ? undefined : filter.dateFrom || undefined,
      to: filter.preset === 'all' ? undefined : filter.dateTo || undefined,
    }),
    [extra.employeeId, filter.preset, filter.dateFrom, filter.dateTo],
  );

  const summary = useQuery({
    queryKey: ['screen-guard', 'summary', base],
    queryFn: () => screenGuardApi.summary(base),
    placeholderData: keepPreviousData,
  });

  const events = useInfiniteQuery({
    queryKey: ['screen-guard', 'events', base, view],
    queryFn: ({ pageParam }) =>
      screenGuardApi.list({ ...base, type: VIEW_TYPES[view], cursor: pageParam || undefined, limit: 40 }),
    initialPageParam: '',
    getNextPageParam: (last) => (last.hasMore && last.nextCursor ? last.nextCursor : undefined),
    placeholderData: keepPreviousData,
  });
  const rows = events.data?.pages.flatMap((p) => p.data) ?? [];

  const sentinel = useRef<HTMLDivElement>(null);
  const { hasNextPage, isFetchingNextPage, fetchNextPage } = events;
  useEffect(() => {
    const el = sentinel.current;
    if (!el) return;
    const io = new IntersectionObserver(
      (entries) => {
        if (entries[0]?.isIntersecting && hasNextPage && !isFetchingNextPage) void fetchNextPage();
      },
      { rootMargin: '300px' },
    );
    io.observe(el);
    return () => io.disconnect();
  }, [hasNextPage, isFetchingNextPage, fetchNextPage]);

  const s = summary.data;
  const tracked = (s?.presentTotalS ?? 0) + (s?.absentTotalS ?? 0);

  return (
    <div className="space-y-4 animate-fade-in">
      <div className="bg-card rounded-xl border border-border p-5 space-y-4">
        <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
          <div className="flex items-center gap-2">
            <ShieldAlert className="w-5 h-5 text-primary" />
            <div>
              <h3 className="font-display font-semibold text-foreground">Screen Capture Guard</h3>
              <p className="text-xs text-muted-foreground">
                The shift webcam watches for a phone aimed at the screen and tracks whether the employee (P01) is in
                front of the PC. Analysed on each PC; alerts arrive here with a snapshot.
              </p>
            </div>
          </div>
          <div className="flex items-center gap-2">
          {extra.employeeId && (
            <Link
              href={`/live-stream?ids=${encodeURIComponent(extra.employeeId)}`}
              className="inline-flex h-9 items-center gap-1.5 rounded-md bg-amber-600 px-3 text-sm font-medium text-white hover:bg-amber-700"
              title="Open the live stream, then press Guard to see the detection boxes live"
            >
              <ScanEye className="w-4 h-4" />
              Watch live detection
            </Link>
          )}
          <select
            value={extra.employeeId}
            onChange={(e) => setExtra({ employeeId: e.target.value })}
            className="h-9 rounded-md border border-border bg-background px-2 text-sm min-w-[12rem]"
          >
            <option value="">All employees</option>
            {(employeesQuery.data?.data ?? []).map((e) => (
              <option key={e.employeeId} value={e.employeeId}>
                {e.name} ({e.employeeId})
              </option>
            ))}
          </select>
          </div>
        </div>

        <LockedPcs employeeId={extra.employeeId || undefined} />

        <ActivityFilters value={filter} onChange={setFilter} searchShow={false} />

        <div className="grid grid-cols-2 gap-3 md:grid-cols-4">
          <Tile
            icon={Smartphone}
            label="Capture alerts"
            value={String(s?.alerts ?? 0)}
            hint={s?.lastAlertAt ? `last ${fmtTime(s.lastAlertAt)}` : 'none in range'}
          />
          <Tile
            icon={UserCheck}
            label="In front of PC"
            value={hms(s?.presentTotalS)}
            hint={tracked > 0 ? `${Math.round(((s?.presentTotalS ?? 0) / tracked) * 100)}% of watched time` : undefined}
          />
          <Tile icon={UserX} label="Away" value={hms(s?.absentTotalS)} />
          <Tile icon={ScanFace} label="Sessions" value={String(s?.sessions ?? 0)} hint={`${s?.employees ?? 0} employee(s)`} />
        </div>

        <div className="flex gap-2">
          {(
            [
              ['alerts', 'Capture alerts'],
              ['presence', 'Presence timeline'],
              ['all', 'All events'],
            ] as const
          ).map(([v, label]) => (
            <button
              key={v}
              type="button"
              onClick={() => setExtra({ view: v })}
              className={`h-8 rounded-md px-3 text-sm border ${
                view === v ? 'bg-primary text-primary-foreground border-primary' : 'border-border hover:bg-muted'
              }`}
            >
              {label}
            </button>
          ))}
        </div>

        {events.isLoading ? (
          <div className="flex justify-center py-10">
            <Loader2 className="w-6 h-6 animate-spin text-primary" />
          </div>
        ) : events.isError ? (
          <div className="flex items-center gap-2 rounded-md border border-destructive/40 p-3 text-sm text-destructive">
            <AlertTriangle className="w-4 h-4" />
            {(events.error as Error)?.message || 'Failed to load events'}
          </div>
        ) : rows.length === 0 ? (
          <p className="py-10 text-center text-sm text-muted-foreground">
            {view === 'alerts' ? 'No capture alerts in this range.' : 'No events in this range.'}
          </p>
        ) : view === 'alerts' ? (
          <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-4">
            {rows.map((ev) => (
              <button
                key={ev.id}
                type="button"
                onClick={() => setOpen(ev)}
                className="text-left rounded-lg border border-border overflow-hidden hover:border-primary transition-colors"
              >
                {ev.hasSnapshot ? (
                  // eslint-disable-next-line @next/next/no-img-element
                  <img
                    src={screenGuardApi.snapshotSrc(ev.id)}
                    alt="Capture alert snapshot"
                    loading="lazy"
                    className="w-full aspect-video object-cover bg-muted"
                  />
                ) : (
                  <div className="w-full aspect-video bg-muted flex items-center justify-center text-xs text-muted-foreground">
                    No snapshot
                  </div>
                )}
                <div className="p-2 space-y-0.5">
                  <div className="flex items-center justify-between text-sm">
                    <span className="font-medium truncate">{ev.employeeName || ev.employeeId}</span>
                    <span className="text-red-600 dark:text-red-400 font-semibold">
                      {Math.round((ev.captureProb ?? 0) * 100)}%
                    </span>
                  </div>
                  <div className="text-xs text-muted-foreground">{fmtTime(ev.occurredAt)}</div>
                  <div className="text-xs text-muted-foreground">
                    {ev.personId || 'UNENROLLED'} · in front {hms(ev.frontS)}
                  </div>
                </div>
              </button>
            ))}
          </div>
        ) : (
          <div className="overflow-x-auto rounded-lg border border-border">
            <table className="w-full text-sm">
              <thead className="bg-muted/50 text-xs text-muted-foreground">
                <tr>
                  <th className="px-3 py-2 text-left">Time</th>
                  <th className="px-3 py-2 text-left">Employee</th>
                  <th className="px-3 py-2 text-left">Event</th>
                  <th className="px-3 py-2 text-left">P01 in front</th>
                  <th className="px-3 py-2 text-left">Session present / away</th>
                </tr>
              </thead>
              <tbody>
                {rows.map((ev) => {
                  const meta = EVENT_LABEL[ev.eventType] ?? { label: ev.eventType, className: 'bg-muted' };
                  return (
                    <tr
                      key={ev.id}
                      className={`border-t border-border ${ev.hasSnapshot ? 'cursor-pointer hover:bg-muted/40' : ''}`}
                      onClick={() => ev.hasSnapshot && setOpen(ev)}
                    >
                      <td className="px-3 py-2 whitespace-nowrap">{fmtTime(ev.occurredAt)}</td>
                      <td className="px-3 py-2">{ev.employeeName || ev.employeeId}</td>
                      <td className="px-3 py-2">
                        <span className={`rounded px-2 py-0.5 text-xs font-medium ${meta.className}`}>{meta.label}</span>
                        {ev.eventType === 'CAPTURE_ALERT' && ev.captureProb != null && (
                          <span className="ml-2 text-xs text-muted-foreground">{Math.round(ev.captureProb * 100)}%</span>
                        )}
                      </td>
                      <td className="px-3 py-2">{ev.frontS != null ? hms(ev.frontS) : '—'}</td>
                      <td className="px-3 py-2 text-muted-foreground">
                        {hms(ev.presentTotalS)} / {hms(ev.absentTotalS)}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )}

        <div ref={sentinel} />
        {isFetchingNextPage && (
          <div className="flex justify-center py-2 text-xs text-muted-foreground">
            <Loader2 className="w-4 h-4 mr-2 animate-spin" /> Loading more…
          </div>
        )}
        {!hasNextPage && rows.length > 0 && (
          <p className="text-center text-xs text-muted-foreground">Showing all {rows.length}</p>
        )}
      </div>

      <Dialog open={!!open} onOpenChange={(o) => !o && setOpen(null)}>
        <DialogContent className="max-w-4xl">
          <DialogHeader>
            <DialogTitle>
              Capture alert — {open?.employeeName || open?.employeeId} · {open ? fmtTime(open.occurredAt) : ''}
            </DialogTitle>
          </DialogHeader>
          {open?.hasSnapshot && (
            // eslint-disable-next-line @next/next/no-img-element
            <img src={screenGuardApi.snapshotSrc(open.id)} alt="Capture alert snapshot" className="w-full rounded-md" />
          )}
          {open && (
            <div className="grid grid-cols-2 gap-2 text-sm md:grid-cols-4">
              <div>
                <div className="text-xs text-muted-foreground">Capture probability</div>
                {Math.round((open.captureProb ?? 0) * 100)}%
              </div>
              <div>
                <div className="text-xs text-muted-foreground">Person</div>
                {open.personId || 'UNENROLLED'}
              </div>
              <div>
                <div className="text-xs text-muted-foreground">P01 in front</div>
                {hms(open.frontS)}
              </div>
              <div>
                <div className="text-xs text-muted-foreground">Away this session</div>
                {hms(open.absentTotalS)}
              </div>
            </div>
          )}
        </DialogContent>
      </Dialog>
    </div>
  );
}

export default function ScreenGuardPage() {
  return (
    <Suspense
      fallback={
        <div className="flex items-center justify-center min-h-[400px]">
          <Loader2 className="w-8 h-8 animate-spin text-primary" />
        </div>
      }
    >
      <ScreenGuardInner />
    </Suspense>
  );
}
