'use client';

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { keepPreviousData, useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { Camera, CameraOff, Cctv, Loader2, ScanFace, ShieldAlert, UserCheck, UserX, Wifi, WifiOff } from 'lucide-react';
import ActivityFilters from '@/components/journey/ActivityFilters';
import EmptyState from '@/components/employees/EmptyState';
import { Dialog, DialogContent, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { useUrlActivityFilter } from '@/hooks/use-url-activity-filter';
import {
  cameraAttendanceApi,
  type CameraAttendanceRow,
  type CameraAttendanceStatus,
} from '@/lib/api';

const STATUS: Record<CameraAttendanceStatus, { label: string; className: string }> = {
  present: { label: 'Present (camera)', className: 'bg-success/15 text-success' },
  not_seen: { label: 'Not seen', className: 'bg-destructive/15 text-destructive' },
  no_face: { label: 'No face enrolled', className: 'bg-warning/15 text-warning' },
  no_shift: { label: 'No shift', className: 'bg-muted text-muted-foreground' },
};

function isoToYmd(iso: string | undefined): string {
  if (!iso) return '';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '';
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
}

function fmtTime(iso: string | null | undefined): string {
  if (!iso) return '—';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', second: '2-digit' });
}

function fmtDateTime(iso: string | null | undefined): string {
  if (!iso) return '—';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString();
}

export default function CameraAttendancePage() {
  return (
    <Suspense fallback={<div className="flex items-center justify-center min-h-[400px]"><Loader2 className="w-8 h-8 animate-spin text-primary" /></div>}>
      <CameraAttendanceInner />
    </Suspense>
  );
}

function CameraAttendanceInner() {
  const { filter, setFilter, extra, setExtra } = useUrlActivityFilter(
    { status: {}, employee: {} },
    { status: 'all', employee: '' },
  );
  const date = useMemo(() => isoToYmd(filter.dateFrom), [filter.dateFrom]);
  const status = extra.status || 'all';
  const openEmployee = extra.employee || '';

  const summary = useQuery({
    queryKey: ['camera-attendance', 'summary', date],
    queryFn: () => cameraAttendanceApi.summary(date),
    refetchInterval: 15_000,
    placeholderData: keepPreviousData,
  });

  const day = useInfiniteQuery({
    queryKey: ['camera-attendance', 'day', date, filter.search, status],
    initialPageParam: 1,
    queryFn: ({ pageParam }) =>
      cameraAttendanceApi.day({
        date,
        search: filter.search || undefined,
        status: status === 'all' ? undefined : status,
        page: pageParam,
        perPage: 30,
      }),
    getNextPageParam: (last) => (last.page < last.totalPages ? last.page + 1 : undefined),
    refetchInterval: 30_000,
    placeholderData: keepPreviousData,
  });

  const rows = useMemo(() => day.data?.pages.flatMap((p) => p.data) ?? [], [day.data]);
  const total = day.data?.pages[0]?.total ?? 0;

  const sentinel = useRef<HTMLDivElement | null>(null);
  const { hasNextPage, isFetchingNextPage, fetchNextPage } = day;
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
  }, [hasNextPage, isFetchingNextPage, fetchNextPage, rows.length]);

  const s = summary.data;
  const worker = s?.worker;
  const openRow = rows.find((r) => r.employeeId === openEmployee) ?? null;

  return (
    <div className="space-y-4 animate-fade-in">
      <div className="flex flex-col sm:flex-row gap-3 sm:items-center sm:justify-between">
        <ActivityFilters
          value={filter}
          onChange={setFilter}
          availablePresets={['today', 'yesterday']}
          singleDay
        />
        <select
          value={status}
          onChange={(e) => setExtra({ status: e.target.value })}
          className="bg-card border border-border rounded-lg px-3 py-2 text-sm text-foreground"
        >
          <option value="all">All employees</option>
          <option value="present">Present (camera)</option>
          <option value="not_seen">Not seen</option>
        </select>
      </div>

      <div className="grid grid-cols-2 lg:grid-cols-5 gap-4">
        <Tile icon={UserCheck} label="Seen by camera" value={s?.present} color="text-success" />
        <Tile icon={UserX} label="Not seen" value={s?.notSeen} color="text-destructive" />
        <Tile icon={ScanFace} label="No face enrolled" value={s?.noFace} color="text-warning" />
        <Tile icon={Camera} label="Detections" value={s?.detections} color="text-foreground" />
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-sm font-medium">
            {worker?.online ? <Wifi className="w-4 h-4 text-success" /> : <WifiOff className="w-4 h-4 text-destructive" />}
            Camera worker {worker?.online ? 'online' : 'offline'}
          </div>
          <p className="text-xs text-muted-foreground mt-1">
            {worker?.online
              ? `${worker.streaming}/${worker.cameras.length} cameras streaming · ${worker.templates} faces · ${worker.device.includes('CUDA') ? 'GPU' : 'CPU'}`
              : worker?.lastHeartbeatAt
                ? `Last seen ${fmtDateTime(worker.lastHeartbeatAt)}`
                : 'Start server/camera_worker/worker.py'}
          </p>
        </div>
      </div>

      {s && (
        <div className={`flex items-start gap-2 rounded-lg border px-3 py-2 text-xs ${s.gateEnabled ? 'border-warning/40 bg-warning/5 text-foreground' : 'border-border text-muted-foreground'}`}>
          <ShieldAlert className="w-4 h-4 mt-0.5 shrink-0 text-warning" />
          {s.gateEnabled
            ? 'Internet gate is ON: an employee PC can reach only this server until a camera sees the employee in the current shift. Employees without an enrolled face or a shift stay blocked.'
            : 'Internet gate is OFF (CAMERA_ATTENDANCE_GATE_ENABLED=false) — attendance is recorded, PCs are not blocked.'}
        </div>
      )}

      {worker && worker.cameras.length > 0 && <CameraStrip cameras={worker.cameras} />}

      {day.isLoading ? (
        <div className="flex items-center justify-center py-16"><Loader2 className="w-6 h-6 animate-spin text-primary" /></div>
      ) : day.error ? (
        <div className="text-center py-12">
          <p className="text-destructive font-medium">Failed to load camera attendance</p>
          <p className="text-sm text-muted-foreground mt-1">{(day.error as Error).message}</p>
        </div>
      ) : rows.length === 0 ? (
        <EmptyState icon={Cctv} text="No employees match the current filters." />
      ) : (
        <div className="bg-card rounded-xl border border-border overflow-x-auto">
          <table className="w-full min-w-[960px]">
            <thead>
              <tr className="border-b border-border">
                {['', 'Employee', 'Status', 'First seen', 'Last seen', 'Camera', 'Detections', 'Best match'].map((h) => (
                  <th key={h} className="text-left px-4 py-3 text-sm font-semibold text-muted-foreground">{h}</th>
                ))}
              </tr>
            </thead>
            <tbody>
              {rows.map((r) => (
                <tr
                  key={r.employeeId}
                  onClick={() => r.detections > 0 && setExtra({ employee: r.employeeId })}
                  className={`border-b border-border last:border-0 hover:bg-muted/30 ${r.detections > 0 ? 'cursor-pointer' : ''}`}
                >
                  <td className="px-4 py-2 w-16">
                    {r.hasSnapshot ? (
                      // eslint-disable-next-line @next/next/no-img-element
                      <img
                        src={cameraAttendanceApi.snapshotSrc(r.firstEventId)}
                        alt=""
                        loading="lazy"
                        className="w-12 h-12 rounded-md object-cover border border-border"
                      />
                    ) : (
                      <div className="w-12 h-12 rounded-md bg-muted flex items-center justify-center">
                        <CameraOff className="w-4 h-4 text-muted-foreground" />
                      </div>
                    )}
                  </td>
                  <td className="px-4 py-3 text-sm font-medium text-foreground">
                    {r.employeeName}
                    <span className="block text-xs text-muted-foreground font-mono">{r.employeeId}{r.department ? ` · ${r.department}` : ''}</span>
                  </td>
                  <td className="px-4 py-3">
                    <span className={`px-2.5 py-1 rounded-full text-xs font-medium ${STATUS[r.status].className}`}>
                      {STATUS[r.status].label}
                    </span>
                  </td>
                  <td className="px-4 py-3 text-sm text-foreground">{fmtTime(r.firstSeenAt)}</td>
                  <td className="px-4 py-3 text-sm text-foreground">{fmtTime(r.lastSeenAt)}</td>
                  <td className="px-4 py-3 text-sm text-muted-foreground">{r.firstCameraName || '—'}</td>
                  <td className="px-4 py-3 text-sm text-foreground">{r.detections}</td>
                  <td className="px-4 py-3 text-sm text-muted-foreground">{r.detections > 0 ? `${Math.round(r.bestScore * 100)}%` : '—'}</td>
                </tr>
              ))}
            </tbody>
          </table>
          <div ref={sentinel} />
          <div className="px-4 py-3 text-xs text-muted-foreground text-center">
            {day.isFetchingNextPage ? 'Loading more…' : !day.hasNextPage ? `Showing all ${total}` : ''}
          </div>
        </div>
      )}

      <DetectionsDialog
        row={openRow}
        employeeId={openEmployee}
        date={date}
        onClose={() => setExtra({ employee: '' })}
      />
    </div>
  );
}

function Tile({ icon: Icon, label, value, color }: { icon: typeof Camera; label: string; value?: number; color: string }) {
  return (
    <div className="bg-card rounded-xl border border-border p-4 text-center">
      <Icon className={`w-4 h-4 mx-auto mb-1 ${color}`} />
      <p className={`text-2xl font-display font-bold ${color}`}>{value ?? '—'}</p>
      <p className="text-xs text-muted-foreground mt-1">{label}</p>
    </div>
  );
}

function CameraStrip({ cameras }: { cameras: { id: number; name: string; state: string; fps: number; faces: number; lastError?: string }[] }) {
  return (
    <div className="flex flex-wrap gap-2">
      {cameras.map((c) => (
        <span
          key={c.id}
          title={c.lastError || `${c.fps} fps · ${c.faces} face(s) in last frame`}
          className={`inline-flex items-center gap-1.5 rounded-full border px-2.5 py-1 text-xs ${
            c.state === 'streaming' ? 'border-success/40 text-foreground' : 'border-destructive/40 text-destructive'
          }`}
        >
          <span className={`w-1.5 h-1.5 rounded-full ${c.state === 'streaming' ? 'bg-success' : 'bg-destructive'}`} />
          {c.name}
          {c.state === 'streaming' && <span className="text-muted-foreground">{c.fps.toFixed(0)} fps</span>}
        </span>
      ))}
    </div>
  );
}

function DetectionsDialog({
  row,
  employeeId,
  date,
  onClose,
}: {
  row: CameraAttendanceRow | null;
  employeeId: string;
  date: string;
  onClose: () => void;
}) {
  const [zoom, setZoom] = useState<string | null>(null);
  const events = useInfiniteQuery({
    queryKey: ['camera-attendance', 'events', employeeId, date],
    enabled: !!employeeId,
    initialPageParam: 1,
    queryFn: ({ pageParam }) => cameraAttendanceApi.events({ employeeId, date, page: pageParam, perPage: 24 }),
    getNextPageParam: (last) => (last.page < last.totalPages ? last.page + 1 : undefined),
  });
  const list = events.data?.pages.flatMap((p) => p.data) ?? [];
  const sentinel = useRef<HTMLDivElement | null>(null);
  const { hasNextPage, isFetchingNextPage, fetchNextPage } = events;
  useEffect(() => {
    const el = sentinel.current;
    if (!el) return;
    const io = new IntersectionObserver(
      (entries) => {
        if (entries[0]?.isIntersecting && hasNextPage && !isFetchingNextPage) void fetchNextPage();
      },
      { rootMargin: '200px' },
    );
    io.observe(el);
    return () => io.disconnect();
  }, [hasNextPage, isFetchingNextPage, fetchNextPage, list.length]);

  return (
    <Dialog open={!!employeeId} onOpenChange={(o) => !o && onClose()}>
      <DialogContent className="max-w-4xl max-h-[85vh] overflow-y-auto">
        <DialogHeader>
          <DialogTitle>
            {row?.employeeName ?? employeeId} — camera detections {date}
          </DialogTitle>
        </DialogHeader>
        {events.isLoading ? (
          <div className="flex justify-center py-10"><Loader2 className="w-6 h-6 animate-spin text-primary" /></div>
        ) : list.length === 0 ? (
          <EmptyState icon={Cctv} text="No detections for this day." />
        ) : (
          <div className="grid grid-cols-2 sm:grid-cols-3 md:grid-cols-4 gap-3">
            {list.map((e) => (
              <button
                key={e.id}
                type="button"
                onClick={() => e.hasSnapshot && setZoom(e.id)}
                className="text-left bg-muted/30 rounded-lg border border-border overflow-hidden hover:border-primary"
              >
                {e.hasSnapshot ? (
                  // eslint-disable-next-line @next/next/no-img-element
                  <img src={cameraAttendanceApi.snapshotSrc(e.id)} alt="" loading="lazy" className="w-full aspect-square object-cover" />
                ) : (
                  <div className="w-full aspect-square flex items-center justify-center"><CameraOff className="w-6 h-6 text-muted-foreground" /></div>
                )}
                <div className="p-2 text-xs">
                  <p className="font-medium text-foreground">{fmtTime(e.detectedAt)} · {Math.round(e.score * 100)}%</p>
                  <p className="text-muted-foreground truncate">{e.siteName ? `${e.siteName} · ` : ''}{e.cameraName}</p>
                </div>
              </button>
            ))}
          </div>
        )}
        <div ref={sentinel} />
        {events.isFetchingNextPage && <p className="text-center text-xs text-muted-foreground">Loading more…</p>}
        {zoom && (
          <div className="fixed inset-0 z-[60] bg-black/80 flex items-center justify-center p-6" onClick={() => setZoom(null)}>
            {/* eslint-disable-next-line @next/next/no-img-element */}
            <img src={cameraAttendanceApi.snapshotSrc(zoom)} alt="" className="max-w-full max-h-full rounded-lg" />
          </div>
        )}
      </DialogContent>
    </Dialog>
  );
}
