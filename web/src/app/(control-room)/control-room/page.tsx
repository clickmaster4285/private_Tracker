'use client';

import { Suspense, useEffect, useMemo, useState } from 'react';
import { useRouter } from 'next/navigation';
import { useQuery } from '@tanstack/react-query';
import {
  Cctv, ChevronLeft, ChevronRight, Loader2, Monitor, PanelLeftClose, PanelLeftOpen, ShieldAlert, Users,
} from 'lucide-react';
import { cctvApi, liveStreamApi, type CctvCamera, type LiveStreamEmployee } from '@/lib/api';
import { useAuth } from '@/lib/auth';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { LiveStreamWatchTile } from '@/components/live-stream/LiveStreamWatchTile';
import { CctvLiveTile } from '@/components/control-room/CctvLiveTile';
import { ControlRoomToggle } from '@/components/control-room/ControlRoomToggle';
import { useControlRoomSession } from '@/components/control-room/use-control-room-session';
import { getLandingPath } from '@/components/layout/AppSidebar';

const PAGE_SIZES = [4, 9, 16, 25];

type Tile = { kind: 'emp'; key: string; emp: LiveStreamEmployee } | { kind: 'cam'; key: string; cam: CctvCamera };

const parseSet = (raw: string) => new Set(raw.split(',').map((s) => s.trim()).filter(Boolean));
const joinSet = (s: Set<string>) => [...s].join(',');

export default function ControlRoomPage() {
  return (
    <Suspense
      fallback={
        <div className="flex items-center justify-center h-screen bg-background">
          <Loader2 className="w-8 h-8 animate-spin text-primary" />
        </div>
      }
    >
      <ControlRoomInner />
    </Suspense>
  );
}

function ControlRoomInner() {
  const router = useRouter();
  const { user } = useAuth();
  const seat = useControlRoomSession();
  const exitTo = getLandingPath(user, null, { skipControlRoom: true });
  const exit = () => router.push(exitTo);

  // Everything is selected by default; the URL only records what was switched off.
  const [filters, setFilters] = useUrlQueryState(
    { off: {}, offcam: {}, per: {}, p: {}, panel: {} },
    { off: '', offcam: '', per: '9', p: '1', panel: '1' },
  );
  const offEmp = useMemo(() => parseSet(filters.off), [filters.off]);
  const offCam = useMemo(() => parseSet(filters.offcam), [filters.offcam]);
  const perPage = PAGE_SIZES.includes(Number(filters.per)) ? Number(filters.per) : 9;
  const panelOpen = filters.panel !== '0';

  const inRoom = seat.status === 'in';
  const employeesQ = useQuery({
    queryKey: ['control-room', 'employees'],
    queryFn: () => liveStreamApi.employees({ onlineOnly: true, limit: 500 }),
    enabled: inRoom,
    refetchInterval: 15_000,
  });
  const camerasQ = useQuery({
    queryKey: ['control-room', 'cameras'],
    queryFn: async () => {
      const all: CctvCamera[] = [];
      for (let page = 1; page <= 20; page++) {
        const res = await cctvApi.listCameras({ page, perPage: 200 });
        all.push(...res.data);
        if (page >= res.totalPages) break;
      }
      return all.filter((c) => c.enabled);
    },
    enabled: inRoom,
    refetchInterval: 60_000,
    retry: false, // a role without the CCTV page simply sees no cameras
  });

  const employees = useMemo(() => (employeesQ.data?.data ?? []).filter((e) => e.online), [employeesQ.data]);
  const cameras = camerasQ.data ?? [];

  const tiles: Tile[] = useMemo(
    () => [
      ...employees.filter((e) => !offEmp.has(e.employeeId)).map((emp) => ({ kind: 'emp' as const, key: `e:${emp.employeeId}`, emp })),
      ...cameras.filter((c) => !offCam.has(String(c.id))).map((cam) => ({ kind: 'cam' as const, key: `c:${cam.id}`, cam })),
    ],
    [employees, cameras, offEmp, offCam],
  );
  const pages = Math.max(1, Math.ceil(tiles.length / perPage));
  const page = Math.min(Math.max(1, Number(filters.p) || 1), pages);
  const shown = tiles.slice((page - 1) * perPage, page * perPage);
  const cols = Math.max(1, Math.ceil(Math.sqrt(shown.length)));
  const rows = Math.max(1, Math.ceil(shown.length / cols));

  const toggleEmp = (id: string) => {
    const s = new Set(offEmp);
    if (s.has(id)) s.delete(id);
    else s.add(id);
    setFilters({ off: joinSet(s), p: '1' });
  };
  const toggleCam = (id: number) => {
    const s = new Set(offCam);
    if (s.has(String(id))) s.delete(String(id));
    else s.add(String(id));
    setFilters({ offcam: joinSet(s), p: '1' });
  };

  const camerasBySite = useMemo(() => {
    const m = new Map<string, CctvCamera[]>();
    for (const c of cameras) m.set(c.siteName, [...(m.get(c.siteName) ?? []), c]);
    return [...m.entries()];
  }, [cameras]);

  return (
    <div className="h-full flex flex-col bg-zinc-950 text-white">
      {/* ── Navbar ── */}
      <header className="relative flex items-center justify-between gap-3 px-3 py-2 border-b border-white/10 bg-zinc-900">
        <div className="flex items-center gap-2 min-w-0">
          <button
            onClick={() => setFilters({ panel: panelOpen ? '0' : '1' })}
            className="p-1.5 rounded hover:bg-white/10"
            title={panelOpen ? 'Hide sources' : 'Show sources'}
          >
            {panelOpen ? <PanelLeftClose className="w-4 h-4" /> : <PanelLeftOpen className="w-4 h-4" />}
          </button>
          <span className="font-display font-bold">Control Room</span>
          {inRoom && (
            <span className="hidden md:inline text-xs text-white/60">
              {employees.length - [...offEmp].filter((id) => employees.some((e) => e.employeeId === id)).length} screens ·{' '}
              {cameras.length - [...offCam].filter((id) => cameras.some((c) => String(c.id) === id)).length} cameras
            </span>
          )}
        </div>

        <div className="absolute left-1/2 -translate-x-1/2">
          <ControlRoomToggle active onToggle={exit} />
        </div>

        <div className="flex items-center gap-2">
          {inRoom && (
            <span
              className="hidden lg:inline-flex items-center gap-1 text-xs text-white/70"
              title={seat.viewers.map((v) => `${v.name}${v.isAdmin ? ' (admin)' : ''}`).join(', ')}
            >
              <Users className="w-3.5 h-3.5" /> {seat.viewers.map((v) => v.name).join(', ')} ({seat.viewers.length}/{seat.maxViewers})
            </span>
          )}
          <select
            value={perPage}
            onChange={(e) => setFilters({ per: e.target.value, p: '1' })}
            className="bg-zinc-800 border border-white/10 rounded px-2 py-1 text-xs"
            title="Tiles per page"
          >
            {PAGE_SIZES.map((n) => (
              <option key={n} value={n}>{n} per page</option>
            ))}
          </select>
          <div className="flex items-center gap-1 text-xs">
            <button className="p-1 rounded hover:bg-white/10 disabled:opacity-30" disabled={page <= 1} onClick={() => setFilters({ p: String(page - 1) })}>
              <ChevronLeft className="w-4 h-4" />
            </button>
            <span className="tabular-nums text-white/70">{page}/{pages}</span>
            <button className="p-1 rounded hover:bg-white/10 disabled:opacity-30" disabled={page >= pages} onClick={() => setFilters({ p: String(page + 1) })}>
              <ChevronRight className="w-4 h-4" />
            </button>
          </div>
        </div>
      </header>

      <div className="flex-1 min-h-0 flex">
        {/* ── Sources ── */}
        {panelOpen && inRoom && (
          <aside className="w-64 shrink-0 border-r border-white/10 bg-zinc-900/60 overflow-y-auto p-2 space-y-4 text-sm">
            <SourceGroup
              title="Screens + webcam"
              icon={<Monitor className="w-3.5 h-3.5" />}
              allOn={employees.every((e) => !offEmp.has(e.employeeId))}
              onAll={(on) => setFilters({ off: on ? '' : employees.map((e) => e.employeeId).join(','), p: '1' })}
              empty={employeesQ.isLoading ? 'Loading…' : 'No employee PC is online'}
            >
              {employees.map((e) => (
                <SourceRow key={e.employeeId} checked={!offEmp.has(e.employeeId)} onChange={() => toggleEmp(e.employeeId)} label={e.name} sub={e.employeeId} />
              ))}
            </SourceGroup>
            <SourceGroup
              title="CCTV cameras"
              icon={<Cctv className="w-3.5 h-3.5" />}
              allOn={cameras.every((c) => !offCam.has(String(c.id)))}
              onAll={(on) => setFilters({ offcam: on ? '' : cameras.map((c) => c.id).join(','), p: '1' })}
              empty={camerasQ.isLoading ? 'Loading…' : camerasQ.isError ? 'No access to cameras' : 'No cameras configured'}
            >
              {camerasBySite.map(([site, cams]) => (
                <div key={site} className="space-y-0.5">
                  <p className="text-[10px] uppercase tracking-wide text-white/40 px-1 pt-1">{site}</p>
                  {cams.map((c) => (
                    <SourceRow key={c.id} checked={!offCam.has(String(c.id))} onChange={() => toggleCam(c.id)} label={c.name} sub={c.status === 'online' ? c.nvrName : `${c.nvrName} · ${c.status.replace('_', ' ')}`} />
                  ))}
                </div>
              ))}
            </SourceGroup>
          </aside>
        )}

        {/* ── Wall ── */}
        <main className="flex-1 min-w-0 p-2">
          {seat.status === 'joining' && <Centered><Loader2 className="w-8 h-8 animate-spin" /><p className="text-sm text-white/70">Entering the control room…</p></Centered>}
          {seat.status === 'full' && (
            <Notice
              title="Two people are already watching"
              body={`The control room allows ${seat.maxViewers} viewers at once. Now watching: ${seat.viewers.map((v) => v.name).join(', ')}.`}
              onRetry={seat.retry}
              onExit={exit}
            />
          )}
          {seat.status === 'kicked' && (
            <Notice
              title={seat.kickReason === 'admin_priority' ? 'An administrator took your seat' : 'The control room was opened in another tab'}
              body={
                seat.kickReason === 'admin_priority'
                  ? 'The room was full and an administrator entered, so you were signed out of it.'
                  : 'Your account is now watching from another window.'
              }
              onRetry={seat.retry}
              onExit={exit}
            />
          )}
          {seat.status === 'forbidden' && (
            <Notice title="No access" body="Your role does not include the Control Room. Ask an administrator to grant it." onExit={exit} />
          )}
          {seat.status === 'error' && <Notice title="Could not open the control room" body={seat.error} onRetry={seat.retry} onExit={exit} />}

          {inRoom && shown.length === 0 && (
            <Centered>
              <p className="text-sm text-white/60">
                {employeesQ.isLoading || camerasQ.isLoading ? 'Loading sources…' : 'Nothing selected — no PC is online and no camera is configured, or every source is switched off.'}
              </p>
            </Centered>
          )}
          {inRoom && shown.length > 0 && (
            <div className="grid h-full gap-2" style={{ gridTemplateColumns: `repeat(${cols}, minmax(0, 1fr))`, gridTemplateRows: `repeat(${rows}, minmax(0, 1fr))` }}>
              {shown.map((t) =>
                t.kind === 'emp' ? (
                  <LiveStreamWatchTile key={t.key} emp={t.emp} employeeId={t.emp.employeeId} onClose={() => toggleEmp(t.emp.employeeId)} />
                ) : (
                  <CctvLiveTile key={t.key} camera={t.cam} iceServers={seat.iceServers} />
                ),
              )}
            </div>
          )}
        </main>
      </div>
    </div>
  );
}

function Centered({ children }: { children: React.ReactNode }) {
  return <div className="h-full flex flex-col items-center justify-center gap-3 text-center px-4">{children}</div>;
}

function Notice({ title, body, onRetry, onExit }: { title: string; body: string; onRetry?: () => void; onExit: () => void }) {
  return (
    <Centered>
      <ShieldAlert className="w-10 h-10 text-amber-400" />
      <h2 className="font-display text-lg font-bold">{title}</h2>
      <p className="text-sm text-white/70 max-w-md">{body}</p>
      <div className="flex gap-2">
        {onRetry && (
          <button onClick={onRetry} className="px-3 py-1.5 rounded-lg bg-white/10 hover:bg-white/20 text-sm">Try again</button>
        )}
        <button onClick={onExit} className="px-3 py-1.5 rounded-lg gradient-primary text-primary-foreground text-sm">Leave control room</button>
      </div>
    </Centered>
  );
}

function SourceGroup({
  title, icon, allOn, onAll, empty, children,
}: { title: string; icon: React.ReactNode; allOn: boolean; onAll: (on: boolean) => void; empty: string; children: React.ReactNode }) {
  const list = Array.isArray(children) ? children : [children];
  return (
    <section>
      <div className="flex items-center justify-between px-1 mb-1">
        <p className="text-xs font-semibold text-white/80 flex items-center gap-1.5">{icon} {title}</p>
        <button onClick={() => onAll(!allOn)} className="text-[11px] text-sky-400 hover:underline">
          {allOn ? 'None' : 'All'}
        </button>
      </div>
      {list.length === 0 ? <p className="text-[11px] text-white/40 px-1">{empty}</p> : <div className="space-y-0.5">{children}</div>}
    </section>
  );
}

function SourceRow({ checked, onChange, label, sub }: { checked: boolean; onChange: () => void; label: string; sub?: string }) {
  return (
    <label className="flex items-start gap-2 px-1 py-1 rounded hover:bg-white/5 cursor-pointer">
      <input type="checkbox" checked={checked} onChange={onChange} className="mt-0.5" />
      <span className="min-w-0">
        <span className="block text-xs truncate">{label}</span>
        {sub && <span className="block text-[10px] text-white/40 truncate">{sub}</span>}
      </span>
    </label>
  );
}
