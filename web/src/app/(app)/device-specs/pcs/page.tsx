'use client';

import { Suspense, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import Link from 'next/link';
import {
  ChevronRight, Laptop, Loader2, RefreshCw, Search, Wifi, WifiOff, UserX, UserCheck, ShieldOff,
  Trash2, ScanFace, ShieldCheck, Clock, Monitor, Cpu, MemoryStick, HardDrive, Users, MapPin,
  Network, Pencil, Save, ExternalLink, User, Shield, VolumeX, type LucideIcon,
} from 'lucide-react';
import { useMutation } from '@tanstack/react-query';
import { toast } from 'sonner';
import { Button } from '@/components/ui/button';
import { Card, CardContent } from '@/components/ui/card';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@/components/ui/sheet';
import {
  AlertDialog, AlertDialogAction, AlertDialogCancel, AlertDialogContent, AlertDialogDescription,
  AlertDialogFooter, AlertDialogHeader, AlertDialogTitle,
} from '@/components/ui/alert-dialog';
import { machinesApi, ApiError, type Machine } from '@/lib/api';
import { formatDateTime } from '@/lib/format';
import { useMachineEvents } from '@/lib/useMachineEvents';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { LiveBadge, OnlineBadge, errMsg } from '@/components/pcs/PcParts';
import { RestrictionsChip } from '@/components/pcs/Restrictions';
import { BulkAssignDialog } from '@/components/pcs/BulkAssignDialog';

/** Header button: silence the offline tamper siren on every reachable PC at once. */
function SilenceAllButton() {
  const m = useMutation({
    mutationFn: () => machinesApi.stopSirenAll(),
    onSuccess: (r) =>
      toast.success(
        r.count > 0
          ? `Stop siren sent to ${r.count} PC${r.count === 1 ? '' : 's'}`
          : 'No reachable PCs to silence right now',
      ),
    onError: (e) => toast.error(errMsg(e)),
  });
  return (
    <Button variant="outline" size="sm" onClick={() => m.mutate()} disabled={m.isPending}
      title="Silence the tamper siren on every PC that can reach the server">
      {m.isPending ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <VolumeX className="mr-2 h-4 w-4" />}
      Silence sirens
    </Button>
  );
}

/** Per-PC button: silence the tamper siren on one PC (reaches it only while it can talk to the server). */
function StopSirenButton({ machineId }: { machineId: string }) {
  const mut = useMutation({
    mutationFn: () => machinesApi.stopSiren(machineId),
    onSuccess: () => toast.success('Stop siren sent to this PC'),
    onError: (e) => toast.error(errMsg(e)),
  });
  return (
    <Button variant="outline" className="w-full" onClick={() => mut.mutate()} disabled={mut.isPending}>
      {mut.isPending ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <VolumeX className="mr-2 h-4 w-4" />}
      Stop siren
    </Button>
  );
}

/** How many employees still use this PC (ignoring ones being removed). */
function liveAssignments(m: Machine) {
  return m.assignments.filter((a) => a.status !== 'removing');
}

/** Restrictions are off for someone on this PC right now (admin "Remove restrictions"). */
function hasRestrictionsOff(m: Machine): boolean {
  return (
    m.pcStatus?.restrictionsPaused === 'tracking_stopped' ||
    m.pcStatus?.restrictionsPaused === 'admin_console' ||
    m.assignments.some((a) => a.trackingStopped)
  );
}

/** A PC not seen for this many days (and offline) counts as inactive. */
const STALE_DAYS = 7;
function isStale(m: Machine): boolean {
  if (m.online) return false;
  const t = new Date(m.lastSeenAt).getTime();
  return Number.isFinite(t) && Date.now() - t > STALE_DAYS * 86_400_000;
}

/** Which filter buckets a PC falls into. */
function matchesStatus(m: Machine, status: string): boolean {
  switch (status) {
    case 'online': return m.online;
    // Updating PCs are counted on their own, not as "offline" — the agent is briefly
    // down to replace itself during an update, which is not a real outage.
    case 'offline': return !m.online && !m.updating;
    case 'updating': return !!m.updating;
    case 'assigned': return liveAssignments(m).length > 0;
    case 'unassigned': return liveAssignments(m).length === 0;
    case 'restrictions_off': return hasRestrictionsOff(m);
    case 'face_gate': return !!m.faceGate;
    case 'protected': return !!m.adminProtect;
    case 'stale': return isStale(m);
    case 'removed': return m.lastUninstall?.status === 'applied';
    default: return true; // '' = all
  }
}

/** One filter / stat definition. `card` ones also appear as a headline stat card. */
interface FilterDef {
  key: string; // '' = all
  label: string;
  icon: LucideIcon;
  tint: string; // icon badge classes (static so Tailwind keeps them)
  value: string; // number colour
  card?: boolean;
}

/** A bulk action applied to every selected PC. Destructive ones confirm first. */
interface BulkAction {
  key: string;
  label: string;
  icon: LucideIcon;
  run: (machineId: string) => Promise<unknown>;
  destructive?: boolean;
  confirmTitle?: string;
  confirmBody?: string;
}

const FILTERS: FilterDef[] = [
  { key: '', label: 'All PCs', icon: Laptop, tint: 'bg-muted text-foreground', value: 'text-foreground', card: true },
  { key: 'online', label: 'Online', icon: Wifi, tint: 'bg-emerald-500/10 text-emerald-600', value: 'text-emerald-600', card: true },
  { key: 'updating', label: 'Updating', icon: RefreshCw, tint: 'bg-amber-500/10 text-amber-600', value: 'text-amber-600', card: true },
  { key: 'offline', label: 'Offline', icon: WifiOff, tint: 'bg-muted text-muted-foreground', value: 'text-muted-foreground', card: true },
  { key: 'assigned', label: 'Assigned', icon: UserCheck, tint: 'bg-teal-500/10 text-teal-600', value: 'text-teal-600' },
  { key: 'unassigned', label: 'No employees', icon: UserX, tint: 'bg-sky-500/10 text-sky-600', value: 'text-sky-600', card: true },
  { key: 'face_gate', label: 'Face Gate on', icon: ScanFace, tint: 'bg-violet-500/10 text-violet-600', value: 'text-violet-600' },
  { key: 'protected', label: 'Protected admin', icon: ShieldCheck, tint: 'bg-indigo-500/10 text-indigo-600', value: 'text-indigo-600' },
  { key: 'restrictions_off', label: 'Restrictions off', icon: ShieldOff, tint: 'bg-amber-500/10 text-amber-600', value: 'text-amber-600', card: true },
  { key: 'stale', label: `Inactive ${STALE_DAYS}d+`, icon: Clock, tint: 'bg-orange-500/10 text-orange-600', value: 'text-orange-600' },
  { key: 'removed', label: 'Tracker removed', icon: Trash2, tint: 'bg-destructive/10 text-destructive', value: 'text-destructive', card: true },
];

function normalizeMac(s: string): string {
  return s.replace(/[^a-fA-F0-9]/g, '').toLowerCase();
}

/** The PC's lowest LAN IPv4 as a string (''=none). Shown pre-filled in the detail panel. */
function primaryIp(m: Machine): string {
  let best = '';
  let bestN = Number.POSITIVE_INFINITY;
  for (const raw of m.ipAddresses ?? []) {
    const ip = raw.trim();
    const p = ip.split('.');
    if (p.length !== 4) continue;
    let n = 0, ok = true;
    for (const part of p) {
      const v = Number(part);
      if (!Number.isInteger(v) || v < 0 || v > 255) { ok = false; break; }
      n = n * 256 + v;
    }
    if (ok && n < bestN) { bestN = n; best = ip; }
  }
  return best;
}

/** A PC's lowest IPv4 as one number, so 10.60.20.9 sorts before 10.60.20.18 (not lexically).
 *  PCs with no IPv4 sort to the end. */
function ipSortKey(m: Machine): number {
  let best = Number.POSITIVE_INFINITY;
  for (const ip of m.ipAddresses ?? []) {
    const p = ip.trim().split('.');
    if (p.length !== 4) continue;
    const n = p.reduce((acc, part) => {
      const v = Number(part);
      return acc !== null && Number.isInteger(v) && v >= 0 && v <= 255 ? acc * 256 + v : null;
    }, 0 as number | null);
    if (n !== null && n < best) best = n;
  }
  return best;
}

function matchesSearch(m: Machine, q: string): boolean {
  const needle = q.trim().toLowerCase();
  if (!needle) return true;
  const macNeedle = normalizeMac(needle);
  const hay = [
    m.hostname,
    m.machineId,
    m.osName,
    m.osVersion,
    m.clientVersion,
    m.hardware?.manufacturer,
    m.hardware?.model,
    m.pcStatus?.userAtScreen,
    ...(m.ipAddresses ?? []),
    ...(m.assignments ?? []).flatMap((a) => [a.employeeId, a.employeeName, a.windowsUser]),
  ]
    .filter(Boolean)
    .join(' ')
    .toLowerCase();
  if (hay.includes(needle)) return true;
  if (macNeedle.length >= 4 && normalizeMac(m.macAddress || '').includes(macNeedle)) return true;
  return false;
}

function PcsPageInner() {
  const [machines, setMachines] = useState<Machine[]>([]);
  const [loading, setLoading] = useState(true);
  const [filters, setFilters] = useUrlQueryState({ q: {}, status: {} }, { q: '', status: '' });
  const [searchInput, setSearchInput] = useState(filters.q);

  useEffect(() => {
    const t = setTimeout(() => {
      if (searchInput !== filters.q) setFilters({ q: searchInput });
    }, 300);
    return () => clearTimeout(t);
  }, [searchInput, filters.q, setFilters]);

  useEffect(() => {
    setSearchInput(filters.q);
  }, [filters.q]);

  const load = useCallback(async (quiet = false) => {
    if (!quiet) setLoading(true);
    try {
      const res = await machinesApi.list();
      setMachines(res.machines ?? []);
    } catch (e) {
      if (!quiet) toast.error(errMsg(e));
    } finally {
      if (!quiet) setLoading(false);
    }
  }, []);

  useEffect(() => {
    load();
    // Real-time updates arrive over the WebSocket; this slow refresh only keeps the
    // Online/Offline badges honest when a PC silently disappears.
    const t = setInterval(() => load(true), 30_000);
    return () => clearInterval(t);
  }, [load]);

  const live = useMachineEvents(() => load(true));

  const counts = useMemo(() => {
    const c: Record<string, number> = { '': machines.length };
    for (const f of FILTERS) {
      if (f.key) c[f.key] = machines.filter((m) => matchesStatus(m, f.key)).length;
    }
    return c;
  }, [machines]);

  const filtered = useMemo(
    () =>
      machines
        .filter((m) => matchesSearch(m, filters.q) && matchesStatus(m, filters.status))
        .sort((a, b) => {
          const ia = ipSortKey(a), ib = ipSortKey(b);
          if (ia !== ib) return ia - ib; // IP address ascending
          return (a.hostname || a.machineId).localeCompare(b.hostname || b.machineId);
        }),
    [machines, filters.q, filters.status],
  );

  // ─── detail panel ────────────────────────────────────────────────────────
  const [detailId, setDetailId] = useState<string | null>(null);
  // Read the live machine so the open panel refreshes with each poll.
  const detailPc = useMemo(() => machines.find((m) => m.id === detailId) ?? null, [machines, detailId]);

  // ─── bulk selection ──────────────────────────────────────────────────────
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [running, setRunning] = useState(false);
  const [pending, setPending] = useState<BulkAction | null>(null); // a destructive action awaiting confirm

  // Keep the selection to PCs still in the list (a filter change / refresh can drop some).
  useEffect(() => {
    setSelected((prev) => {
      if (prev.size === 0) return prev;
      const live = new Set(filtered.map((m) => m.id));
      const next = new Set([...prev].filter((id) => live.has(id)));
      return next.size === prev.size ? prev : next;
    });
  }, [filtered]);

  const selectedList = useMemo(() => filtered.filter((m) => selected.has(m.id)), [filtered, selected]);
  const allSelected = filtered.length > 0 && selectedList.length === filtered.length;
  const someSelected = selectedList.length > 0 && !allSelected;

  const toggleAll = () =>
    setSelected(allSelected ? new Set() : new Set(filtered.map((m) => m.id)));
  const toggleOne = (id: string) =>
    setSelected((prev) => {
      const next = new Set(prev);
      if (next.has(id)) next.delete(id); else next.add(id);
      return next;
    });

  const runBulk = useCallback(async (action: BulkAction) => {
    const targets = machines.filter((m) => selected.has(m.id));
    if (targets.length === 0) return;
    setRunning(true);
    try {
      const results = await Promise.allSettled(targets.map((m) => action.run(m.id)));
      const ok = results.filter((r) => r.status === 'fulfilled').length;
      const fail = results.length - ok;
      if (fail === 0) toast.success(`${action.label}: ${ok} PC(s)`);
      else if (ok === 0) toast.error(`${action.label} failed on all ${fail} PC(s)`);
      else toast.warning(`${action.label}: ${ok} done, ${fail} failed`);
      setSelected(new Set());
      await load(true);
    } finally {
      setRunning(false);
    }
  }, [machines, selected, load]);

  // Face Gate toggles run straight away; Remove tracker / Forget PCs ask first.
  const BULK_ACTIONS: BulkAction[] = [
    { key: 'facegate_on', label: 'Face Gate on', icon: ScanFace, run: (id) => machinesApi.setFaceGate(id, true) },
    { key: 'facegate_off', label: 'Face Gate off', icon: ShieldOff, run: (id) => machinesApi.setFaceGate(id, false) },
    {
      key: 'uninstall', label: 'Remove tracker', icon: Trash2, destructive: true,
      confirmTitle: 'Remove the tracker from these PCs?',
      confirmBody: 'Each PC clears its restrictions and uninstalls Alpha Tracker. This cannot be undone from here; the tracker must be installed again to resume.',
      run: (id) => machinesApi.uninstall(id),
    },
    {
      key: 'forget', label: 'Forget PCs', icon: Trash2, destructive: true,
      confirmTitle: 'Forget these PCs?',
      confirmBody: 'Each PC is removed from the list along with its employee and shift assignments. If a PC is still running the tracker, it registers again on its next sync.',
      run: (id) => machinesApi.remove(id),
    },
  ];
  const onBulk = (a: BulkAction) => (a.destructive ? setPending(a) : runBulk(a));

  return (
    <div className="space-y-6 p-6">
      <div className="flex items-start justify-between gap-4">
        <div className="flex items-center gap-3">
          <div className="rounded-lg bg-primary/10 p-2">
            <Laptop className="h-6 w-6 text-primary" />
          </div>
          <div>
            <h1 className="text-2xl font-semibold">PCs &amp; Windows accounts</h1>
            <p className="text-sm text-muted-foreground">
              PCs register themselves when Alpha Tracker is installed. Open a PC to assign employees, manage
              its administrator and see what is happening on it.
            </p>
          </div>
        </div>
        <div className="flex items-center gap-2">
          <LiveBadge live={live} />
          <SilenceAllButton />
          <BulkAssignDialog machines={machines} onDone={() => load(true)} />
          <Button variant="outline" size="sm" onClick={() => load()} disabled={loading}>
            <RefreshCw className={`mr-2 h-4 w-4 ${loading ? 'animate-spin' : ''}`} /> Refresh
          </Button>
        </div>
      </div>

      {/* Stats cards — each one filters the list when clicked (all seven on one row at lg+) */}
      <div className="grid grid-cols-2 gap-3 sm:grid-cols-4 lg:grid-cols-7">
        {FILTERS.filter((f) => f.card).map((c) => {
          const active = filters.status === c.key;
          const Icon = c.icon;
          return (
            <button
              key={c.key || 'all'}
              onClick={() => setFilters({ status: active ? '' : c.key })}
              aria-pressed={active}
              className={`group relative overflow-hidden rounded-xl border bg-card p-4 text-left shadow-sm outline-none transition-all duration-200 hover:-translate-y-0.5 hover:shadow-md focus-visible:ring-2 focus-visible:ring-primary ${
                active ? 'border-primary ring-2 ring-primary' : 'border-border'
              }`}
            >
              <div className="flex items-center gap-2.5">
                <span className={`flex h-9 w-9 shrink-0 items-center justify-center rounded-lg ${c.tint}`}>
                  <Icon className="h-5 w-5" />
                </span>
                <div className="min-w-0">
                  <div className={`text-2xl font-bold tabular-nums leading-none ${c.value}`}>{counts[c.key] ?? 0}</div>
                  <div className="mt-1 truncate text-xs font-medium text-muted-foreground">{c.label}</div>
                </div>
              </div>
            </button>
          );
        })}
      </div>

      {/* Filter bar — search + status chips (every bucket, including ones without a card) */}
      <div className="flex flex-col gap-3 rounded-xl border border-border bg-card p-3 shadow-sm sm:flex-row sm:items-center">
        <div className="relative w-full sm:max-w-xs">
          <Search className="pointer-events-none absolute left-3 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground" />
          <Input
            value={searchInput}
            onChange={(e) => setSearchInput(e.target.value)}
            placeholder="Search hostname, IP, MAC, employee…"
            className="pl-9"
            aria-label="Search PCs"
          />
        </div>
        <div className="flex flex-wrap gap-1.5">
          {FILTERS.map((c) => {
            const active = filters.status === c.key;
            const Icon = c.icon;
            return (
              <button
                key={`chip-${c.key || 'all'}`}
                onClick={() => setFilters({ status: c.key })}
                aria-pressed={active}
                className={`inline-flex items-center gap-1.5 rounded-full border px-3 py-1 text-xs font-medium transition-colors ${
                  active
                    ? 'border-primary bg-primary text-primary-foreground'
                    : 'border-border bg-background text-muted-foreground hover:bg-muted'
                }`}
              >
                <Icon className="h-3.5 w-3.5" /> {c.label}
                <span className={`ml-0.5 rounded-full px-1.5 text-[10px] tabular-nums ${active ? 'bg-primary-foreground/20' : 'bg-muted-foreground/10'}`}>
                  {counts[c.key] ?? 0}
                </span>
              </button>
            );
          })}
        </div>
      </div>

      {/* Bulk action bar — shows while one or more PCs are ticked */}
      {selected.size > 0 && (
        <div className="flex flex-wrap items-center gap-2 rounded-xl border border-primary/40 bg-primary/5 px-4 py-2.5 shadow-sm">
          <span className="text-sm font-medium">{selected.size} selected</span>
          <span className="h-4 w-px bg-border" />
          {BULK_ACTIONS.map((a) => {
            const Icon = a.icon;
            return (
              <Button
                key={a.key}
                size="sm"
                variant={a.destructive ? 'destructive' : 'outline'}
                disabled={running}
                onClick={() => onBulk(a)}
              >
                {running ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <Icon className="mr-2 h-4 w-4" />}
                {a.label}
              </Button>
            );
          })}
          <Button size="sm" variant="ghost" className="ml-auto" onClick={() => setSelected(new Set())} disabled={running}>
            Clear
          </Button>
        </div>
      )}

      {loading && machines.length === 0 ? (
        <div className="flex min-h-[300px] items-center justify-center">
          <Loader2 className="h-8 w-8 animate-spin text-primary" />
        </div>
      ) : machines.length === 0 ? (
        <Card>
          <CardContent className="py-12 text-center text-sm text-muted-foreground">
            No PCs yet. Install Alpha Tracker (with the DLP service) on a PC — it appears here within seconds.
          </CardContent>
        </Card>
      ) : filtered.length === 0 ? (
        <Card>
          <CardContent className="py-12 text-center text-sm text-muted-foreground">
            No PCs match {filters.q.trim() ? `“${filters.q.trim()}”` : 'this filter'}.
          </CardContent>
        </Card>
      ) : (
        <Card>
          <CardContent className="p-0">
            <div className="overflow-x-auto">
              <table className="w-full text-sm">
                <thead>
                  <tr className="border-b text-left text-xs text-muted-foreground">
                    <th className="w-10 px-4 py-3">
                      <input
                        type="checkbox"
                        aria-label="Select all PCs"
                        ref={(el) => { if (el) el.indeterminate = someSelected; }}
                        checked={allSelected}
                        onChange={toggleAll}
                      />
                    </th>
                    <th className="px-4 py-3 font-medium">PC</th>
                    <th className="px-4 py-3 font-medium">IP address</th>
                    <th className="px-4 py-3 font-medium">MAC address</th>
                    <th className="px-4 py-3 font-medium">Status</th>
                    <th className="px-4 py-3 font-medium">At the screen</th>
                    <th className="px-4 py-3 font-medium">Employees</th>
                    <th className="px-4 py-3 font-medium">Version</th>
                    <th className="px-4 py-3 font-medium">Last seen</th>
                    <th className="px-4 py-3" />
                  </tr>
                </thead>
                <tbody className="divide-y">
                  {filtered.map((m) => {
                    const liveAssign = m.assignments.filter((a) => a.status !== 'removing');
                    const screen = m.online ? m.pcStatus?.userAtScreen : '';
                    const isSel = selected.has(m.id);
                    return (
                      <tr
                        key={m.id}
                        onClick={() => setDetailId(m.id)}
                        className={`cursor-pointer ${isSel ? 'bg-primary/5' : 'hover:bg-muted/40'}`}
                      >
                        <td className="px-4 py-3" onClick={(e) => e.stopPropagation()}>
                          <input
                            type="checkbox"
                            aria-label={`Select ${m.hostname || m.machineId}`}
                            checked={isSel}
                            onChange={() => toggleOne(m.id)}
                          />
                        </td>
                        <td className="px-4 py-3">
                          <button onClick={() => setDetailId(m.id)} className="text-left font-medium hover:text-primary hover:underline">
                            {m.hostname || m.machineId}
                          </button>
                          <div className="text-xs text-muted-foreground">
                            {[m.hardware?.manufacturer, m.hardware?.model].filter(Boolean).join(' ')}
                          </div>
                        </td>
                        <td className="px-4 py-3 font-mono text-xs">{m.ipAddresses.join(', ') || '—'}</td>
                        <td className="px-4 py-3 font-mono text-xs whitespace-nowrap">
                          {m.macAddress || '—'}
                        </td>
                        <td className="px-4 py-3">
                          <OnlineBadge online={m.online} updating={m.updating} />
                          {m.lastUninstall?.status === 'applied' && (
                            <span
                              className="ml-2 rounded bg-destructive/10 px-1.5 py-0.5 text-xs font-medium text-destructive"
                              title={m.lastUninstall.user?.startsWith('local:')
                                ? `Uninstalled on the PC by ${m.lastUninstall.user.slice(6)}`
                                : 'Removed from the web'}
                            >
                              Tracker removed
                            </span>
                          )}
                        </td>
                        <td className="px-4 py-3">
                          {screen ? (
                            <div className="space-y-1.5">
                              <div className="flex items-center gap-1.5">
                                <User className="h-3.5 w-3.5 shrink-0 text-muted-foreground" />
                                <span className="font-medium">{screen}</span>
                                {m.pcStatus?.userAtScreenIsEmployee && (
                                  <span className="rounded bg-muted px-1.5 py-0.5 text-[10px] font-medium uppercase tracking-wide text-muted-foreground">Employee</span>
                                )}
                              </div>
                              {m.pcStatus?.restrictionsPaused === 'tracking_stopped' && (
                                <span className="inline-flex items-center gap-1 rounded-full border border-amber-500/30 bg-amber-500/10 px-2 py-0.5 text-[11px] font-medium text-amber-600">
                                  <ShieldOff className="h-3 w-3" /> Restrictions removed
                                </span>
                              )}
                              {m.pcStatus?.restrictionsPaused === 'admin_console' && (
                                <span className="inline-flex items-center gap-1 rounded-full border bg-muted px-2 py-0.5 text-[11px] font-medium text-muted-foreground">
                                  <Shield className="h-3 w-3" /> Admin session · restrictions paused
                                </span>
                              )}
                            </div>
                          ) : (
                            <span className="text-muted-foreground">—</span>
                          )}
                        </td>
                        <td className="px-4 py-3" onClick={(e) => e.stopPropagation()}>
                          {liveAssign.length === 0 ? (
                            <span className="text-muted-foreground">none</span>
                          ) : (
                            <div className="flex max-w-[380px] flex-wrap gap-1.5">
                              {liveAssign.map((a) => (
                                <RestrictionsChip key={a.employeeId} machine={m} assignment={a} onChanged={() => load(true)} />
                              ))}
                            </div>
                          )}
                        </td>
                        <td className="px-4 py-3 text-xs">{m.clientVersion || '—'}</td>
                        <td className="px-4 py-3 text-xs">{formatDateTime(m.lastSeenAt)}</td>
                        <td className="px-4 py-3 text-right">
                          <Button variant="ghost" size="sm" onClick={() => setDetailId(m.id)}>
                            Details <ChevronRight className="ml-1 h-4 w-4" />
                          </Button>
                        </td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
            {filters.q.trim() || filters.status ? (
              <div className="border-t px-4 py-2 text-xs text-muted-foreground">
                Showing {filtered.length} of {machines.length}
              </div>
            ) : null}
          </CardContent>
        </Card>
      )}

      {/* Confirm for destructive bulk actions (Remove tracker / Forget PCs) */}
      <AlertDialog open={!!pending} onOpenChange={(v) => { if (!v) setPending(null); }}>
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>{pending?.confirmTitle}</AlertDialogTitle>
            <AlertDialogDescription>
              {pending?.confirmBody} This applies to the {selected.size} selected PC(s).
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel disabled={running}>Cancel</AlertDialogCancel>
            <AlertDialogAction
              className="bg-destructive text-destructive-foreground hover:bg-destructive/90"
              onClick={(e) => {
                e.preventDefault(); // run, then close ourselves so the dialog stays until it starts
                const a = pending;
                setPending(null);
                if (a) runBulk(a);
              }}
            >
              {pending?.label}
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>

      <PcDetailsSheet machine={detailPc} others={machines} onClose={() => setDetailId(null)} onSaved={() => load(true)} />
    </div>
  );
}

// ─── detail panel ──────────────────────────────────────────────────────────

function Field({ label, value, mono }: { label: React.ReactNode; value?: React.ReactNode; mono?: boolean }) {
  const empty = value === undefined || value === null || value === '';
  return (
    <div className="flex items-start justify-between gap-4 py-1.5 text-sm">
      <span className="shrink-0 text-muted-foreground">{label}</span>
      <span className={`text-right ${mono ? 'font-mono text-xs' : ''}`}>
        {empty ? <span className="text-muted-foreground">—</span> : value}
      </span>
    </div>
  );
}

function Section({ title, icon: Icon, children }: { title: string; icon: LucideIcon; children: React.ReactNode }) {
  return (
    <div className="rounded-lg border p-3">
      <div className="mb-1 flex items-center gap-2 text-sm font-semibold">
        <Icon className="h-4 w-4 text-primary" /> {title}
      </div>
      <div className="divide-y">{children}</div>
    </div>
  );
}

function PcDetailsSheet({ machine, others, onClose, onSaved }: {
  machine: Machine | null; others: Machine[]; onClose: () => void; onSaved: () => void;
}) {
  const [name, setName] = useState('');
  const [ip, setIp] = useState('');
  const [gateway, setGateway] = useState('');
  const [showGateway, setShowGateway] = useState(false);
  const [swapWith, setSwapWith] = useState('');
  useEffect(() => {
    if (machine) { setName(machine.hostname || ''); setIp(primaryIp(machine)); setGateway(''); setShowGateway(false); setSwapWith(''); }
  }, [machine?.id]); // eslint-disable-line react-hooks/exhaustive-deps

  // PCs we can swap IPs with (any other PC that currently has an IP).
  const swapChoices = useMemo(
    () => others.filter((o) => machine && o.id !== machine.id && primaryIp(o) !== '')
      .sort((a, b) => (a.hostname || a.machineId).localeCompare(b.hostname || b.machineId)),
    [others, machine?.id], // eslint-disable-line react-hooks/exhaustive-deps
  );
  const swap = useMutation({
    mutationFn: (otherId: string) => machinesApi.swapIp(machine!.id, otherId),
    onSuccess: (r) => {
      toast.success('IPs swapped', { description: `This PC → ${r.thisIp}, the other PC → ${r.otherIp}. Applied on both within seconds.` });
      setSwapWith('');
      onSaved();
    },
    onError: (e) => toast.error(errMsg(e)),
  });

  const lastBody = useRef<{ hostname?: string; staticIp?: string; gateway?: string; swap?: boolean }>({});
  const save = useMutation({
    mutationFn: (body: { hostname?: string; staticIp?: string; gateway?: string; swap?: boolean }) => {
      lastBody.current = body;
      return machinesApi.updateIdentity(machine!.id, body);
    },
    onSuccess: (r) => {
      const swapped = r.swappedWith ? ` IPs swapped with ${r.swappedWith}.` : '';
      if (r.applied === 'queued') toast.success('Sent to the PC', { description: 'Applied within seconds — a name change restarts the PC after ~45 s.' + swapped });
      else if (r.applied === 'saved_only') toast.success('Saved', { description: r.detail || 'The tracker is offline; it applies this when it comes back.' });
      else toast.success('Saved');
      setIp(''); setGateway('');
      onSaved();
    },
    onError: (e) => {
      // 409 = the IP is already another PC's. Offer to swap the two PCs' IPs.
      if (e instanceof ApiError && e.status === 409) {
        toast.error(errMsg(e), {
          description: 'Swap exchanges the two PCs’ IPs so neither is lost.',
          action: { label: 'Swap IPs', onClick: () => save.mutate({ ...lastBody.current, swap: true }) },
          duration: 10000,
        });
        return;
      }
      toast.error(errMsg(e));
    },
  });

  const m = machine;
  const hw = m?.hardware;
  const screen = m?.online ? m.pcStatus?.userAtScreen : '';
  const place = m ? [m.seat, m.room && `Room ${m.room}`, m.floor && `Floor ${m.floor}`].filter(Boolean).join(', ') : '';
  const employees = (m?.assignments ?? []).filter((a) => a.status !== 'removing').map((a) => a.employeeName || a.employeeId);
  const currentIp = m ? primaryIp(m) : '';
  const nameChanged = !!m && name.trim().toUpperCase() !== (m.hostname || '').toUpperCase();
  const ipChanged = ip.trim() !== currentIp; // field is pre-filled with the current IP
  const ipEntered = ip.trim() !== '';
  // Gateway suggested from the entered IP's subnet (x.y.z.1).
  const autoGateway = /^\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}$/.test(ip.trim())
    ? ip.trim().split('.').slice(0, 3).join('.') + '.1' : '';

  const onSave = () => {
    const body: { hostname?: string; staticIp?: string; gateway?: string } = {};
    if (nameChanged) body.hostname = name.trim();
    if (ipChanged) { body.staticIp = ip.trim(); if (ipEntered && gateway.trim()) body.gateway = gateway.trim(); }
    if (body.hostname === undefined && body.staticIp === undefined) return;
    save.mutate(body);
  };

  return (
    <Sheet open={!!m} onOpenChange={(v) => { if (!v) onClose(); }}>
      <SheetContent className="w-full overflow-y-auto sm:max-w-lg">
        {m && (
          <>
            <SheetHeader>
              <SheetTitle className="flex items-center gap-2">
                <Monitor className="h-5 w-5 text-primary" /> {m.hostname || m.machineId}
              </SheetTitle>
              <SheetDescription className="flex flex-wrap items-center gap-2">
                <OnlineBadge online={m.online} updating={m.updating} />
                {m.clientVersion && <span className="text-xs">Tracker v{m.clientVersion.replace(/\.0$/, '')}</span>}
              </SheetDescription>
            </SheetHeader>

            <div className="mt-4 space-y-3">
              {/* Change name / IP */}
              <Section title="Name & IP" icon={Pencil}>
                <div className="space-y-3 py-2">
                  <div className="space-y-1.5">
                    <Label htmlFor="pc-name">Computer name</Label>
                    <Input id="pc-name" value={name} maxLength={63}
                      onChange={(e) => setName(e.target.value.toUpperCase())} placeholder="e.g. CAU-OFFICE-07" />
                  </div>
                  <div className="space-y-1.5">
                    <Label htmlFor="pc-ip">IP address</Label>
                    <Input id="pc-ip" value={ip} onChange={(e) => setIp(e.target.value.trim())}
                      placeholder="e.g. 10.60.10.50 — clear for DHCP" />
                    <p className="text-xs text-muted-foreground">
                      {currentIp
                        ? <>Showing the PC&apos;s current address. Change it to move the PC to a different fixed IP on its network{autoGateway && <> (gateway <span className="font-mono">{gateway.trim() || autoGateway}</span>)</>}, or clear it for automatic (DHCP).</>
                        : <>Enter an address to give the PC a fixed IP{autoGateway && <> (gateway <span className="font-mono">{gateway.trim() || autoGateway}</span>)</>}.</>}
                    </p>
                    {ipEntered && (
                      showGateway ? (
                        <div className="pt-1">
                          <Label htmlFor="pc-gw" className="text-xs">Gateway</Label>
                          <Input id="pc-gw" value={gateway} onChange={(e) => setGateway(e.target.value.trim())}
                            placeholder={autoGateway || 'e.g. 10.60.10.1'} />
                        </div>
                      ) : (
                        <button type="button" onClick={() => setShowGateway(true)}
                          className="text-xs text-primary hover:underline">Set gateway manually</button>
                      )
                    )}
                  </div>
                  <Button size="sm" disabled={save.isPending || (!nameChanged && !ipChanged)} onClick={onSave}>
                    {save.isPending ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <Save className="mr-2 h-4 w-4" />}
                    Save changes
                  </Button>
                  <p className="text-[11px] text-muted-foreground">
                    The tracker applies this on the PC within seconds. A name change restarts the PC after ~45 s.
                    Clear the IP and save to return the PC to automatic (DHCP).
                  </p>

                  {/* Swap IP with another PC */}
                  <div className="mt-1 space-y-1.5 border-t pt-3">
                    <Label htmlFor="pc-swap">Swap IP with another PC</Label>
                    <div className="flex gap-2">
                      <select
                        id="pc-swap"
                        value={swapWith}
                        onChange={(e) => setSwapWith(e.target.value)}
                        className="h-9 flex-1 rounded-md border border-input bg-background px-2 text-sm"
                      >
                        <option value="">Choose a PC…</option>
                        {swapChoices.map((o) => (
                          <option key={o.id} value={o.id}>
                            {(o.hostname || o.machineId)} · {primaryIp(o)}
                          </option>
                        ))}
                      </select>
                      <Button
                        size="sm"
                        variant="outline"
                        disabled={!swapWith || swap.isPending}
                        onClick={() => {
                          const other = swapChoices.find((o) => o.id === swapWith);
                          if (!other) return;
                          if (!window.confirm(`Swap IPs: ${m.hostname || m.machineId} (${currentIp || '—'}) ↔ ${other.hostname || other.machineId} (${primaryIp(other)})?`)) return;
                          swap.mutate(swapWith);
                        }}
                      >
                        {swap.isPending ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <RefreshCw className="mr-2 h-4 w-4" />}
                        Swap
                      </Button>
                    </div>
                    <p className="text-[11px] text-muted-foreground">
                      Each PC takes the other&apos;s address, so no two PCs ever share one IP.
                    </p>
                  </div>
                </div>
              </Section>

              <Section title="Network" icon={Network}>
                <Field label="IP address" value={m.ipAddresses.join(', ')} mono />
                <Field label="MAC address" value={m.macAddress} mono />
                <Field label="At the screen" value={screen || undefined} />
              </Section>

              <Section title="System" icon={Cpu}>
                <Field label="Operating system" value={[m.osName, m.osVersion].filter(Boolean).join(' ')} />
                <Field label="Maker / model" value={[hw?.manufacturer, hw?.model].filter(Boolean).join(' ')} />
                <Field label="Serial number" value={hw?.serial} mono />
                <Field label="Processor" value={hw?.cpu ? `${hw.cpu}${hw.cores ? ` (${hw.cores} cores)` : ''}` : ''} />
                <Field label={<span className="inline-flex items-center gap-1"><MemoryStick className="h-3.5 w-3.5" /> Memory</span>}
                  value={hw?.ramMb ? `${(hw.ramMb / 1024).toFixed(1)} GB` : ''} />
                <Field label={<span className="inline-flex items-center gap-1"><HardDrive className="h-3.5 w-3.5" /> Disk</span>}
                  value={hw?.diskGb ? `${hw.diskGb} GB${hw.diskFreeGb !== undefined && hw.diskFreeGb !== null ? ` (${hw.diskFreeGb} GB free)` : ''}` : ''} />
                <Field
                  label="Windows activation"
                  value={
                    hw?.windowsLicenseStatus === undefined
                      ? undefined
                      : hw.windowsLicenseStatus === 1
                      ? <span className="font-medium text-emerald-600">Activated</span>
                      : [2, 3, 6].includes(hw.windowsLicenseStatus)
                      ? <span className="font-medium text-amber-600">Activated (grace period)</span>
                      : <span className="font-medium text-red-600">Not activated</span>
                  }
                />
                <Field
                  label="Product key"
                  mono
                  value={hw?.productKey || (hw?.productKeyPartial ? `•••••-•••••-•••••-•••••-${hw.productKeyPartial}` : undefined)}
                />
                <Field
                  label="Secure Boot"
                  value={
                    hw?.secureBoot === undefined
                      ? undefined
                      : hw.secureBoot === true
                      ? <span className="font-medium text-emerald-600">On</span>
                      : hw.secureBoot === false
                      ? <span className="font-medium text-amber-600">Off</span>
                      : <span className="text-muted-foreground">Legacy BIOS</span>
                  }
                />
                <Field
                  label="TPM"
                  value={
                    hw?.tpmPresent === undefined ? undefined
                    : hw.tpmPresent
                      ? `${hw.tpmVersion ? `v${hw.tpmVersion}` : 'Present'}${hw.tpmEnabled === false ? ' (disabled)' : ''}`
                      : <span className="text-amber-600">Not present</span>
                  }
                />
                <Field
                  label="BitLocker"
                  value={
                    hw?.bitlocker === undefined ? undefined
                    : hw.bitlocker === 'on'
                      ? <span className="font-medium text-emerald-600">Encrypted</span>
                      : <span className="font-medium text-amber-600">Not encrypted</span>
                  }
                />
              </Section>

              <Section title="People & place" icon={Users}>
                <Field label="Employees" value={employees.length ? employees.join(', ') : undefined} />
                <Field label={<span className="inline-flex items-center gap-1"><MapPin className="h-3.5 w-3.5" /> Seat</span>} value={place || undefined} />
              </Section>

              <Section title="Tracker" icon={ShieldCheck}>
                <Field label="Version" value={m.clientVersion ? `v${m.clientVersion.replace(/\.0$/, '')}` : ''} />
                <Field label="Face Gate" value={m.faceGate ? 'On' : 'Off'} />
                <Field label="Registered" value={m.registeredAt ? formatDateTime(m.registeredAt) : ''} />
                <Field label="Last seen" value={m.lastSeenAt ? formatDateTime(m.lastSeenAt) : ''} />
              </Section>

              <StopSirenButton machineId={m.id} />

              <Button asChild variant="outline" className="w-full">
                <Link href={`/device-specs/pcs/${m.id}`}>
                  <ExternalLink className="mr-2 h-4 w-4" /> Manage PC
                </Link>
              </Button>
            </div>
          </>
        )}
      </SheetContent>
    </Sheet>
  );
}

export default function PcsPage() {
  return (
    <Suspense
      fallback={
        <div className="flex min-h-[300px] items-center justify-center p-6">
          <Loader2 className="h-8 w-8 animate-spin text-primary" />
        </div>
      }
    >
      <PcsPageInner />
    </Suspense>
  );
}
