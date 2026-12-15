'use client';

import { Suspense, useCallback, useEffect, useMemo, useState } from 'react';
import Link from 'next/link';
import {
  ChevronRight, Laptop, Loader2, RefreshCw, Search, Wifi, WifiOff, UserX, UserCheck, ShieldOff,
  Trash2, ScanFace, ShieldCheck, Clock, type LucideIcon,
} from 'lucide-react';
import { toast } from 'sonner';
import { Button } from '@/components/ui/button';
import { Card, CardContent } from '@/components/ui/card';
import { Input } from '@/components/ui/input';
import {
  AlertDialog, AlertDialogAction, AlertDialogCancel, AlertDialogContent, AlertDialogDescription,
  AlertDialogFooter, AlertDialogHeader, AlertDialogTitle,
} from '@/components/ui/alert-dialog';
import { machinesApi, type Machine } from '@/lib/api';
import { formatDateTime } from '@/lib/format';
import { useMachineEvents } from '@/lib/useMachineEvents';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { LiveBadge, OnlineBadge, errMsg } from '@/components/pcs/PcParts';
import { RestrictionsChip } from '@/components/pcs/Restrictions';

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
    case 'offline': return !m.online;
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
          <Button variant="outline" size="sm" onClick={() => load()} disabled={loading}>
            <RefreshCw className={`mr-2 h-4 w-4 ${loading ? 'animate-spin' : ''}`} /> Refresh
          </Button>
        </div>
      </div>

      {/* Stats cards — each one filters the list when clicked */}
      <div className="grid grid-cols-2 gap-4 sm:grid-cols-3 lg:grid-cols-6">
        {FILTERS.filter((f) => f.card).map((c) => {
          const active = filters.status === c.key;
          const Icon = c.icon;
          return (
            <button
              key={c.key || 'all'}
              onClick={() => setFilters({ status: active ? '' : c.key })}
              aria-pressed={active}
              className={`group relative overflow-hidden rounded-xl border bg-card p-5 text-left shadow-sm outline-none transition-all duration-200 hover:-translate-y-0.5 hover:shadow-md focus-visible:ring-2 focus-visible:ring-primary ${
                active ? 'border-primary ring-2 ring-primary' : 'border-border'
              }`}
            >
              <div className="flex items-center gap-3">
                <span className={`flex h-10 w-10 shrink-0 items-center justify-center rounded-lg ${c.tint}`}>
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
                      <tr key={m.id} className={isSel ? 'bg-primary/5' : 'hover:bg-muted/40'}>
                        <td className="px-4 py-3">
                          <input
                            type="checkbox"
                            aria-label={`Select ${m.hostname || m.machineId}`}
                            checked={isSel}
                            onChange={() => toggleOne(m.id)}
                          />
                        </td>
                        <td className="px-4 py-3">
                          <Link href={`/device-specs/pcs/${m.id}`} className="font-medium hover:underline">
                            {m.hostname || m.machineId}
                          </Link>
                          <div className="text-xs text-muted-foreground">
                            {[m.hardware?.manufacturer, m.hardware?.model].filter(Boolean).join(' ')}
                          </div>
                        </td>
                        <td className="px-4 py-3 font-mono text-xs">{m.ipAddresses.join(', ') || '—'}</td>
                        <td className="px-4 py-3 font-mono text-xs whitespace-nowrap">
                          {m.macAddress || '—'}
                        </td>
                        <td className="px-4 py-3">
                          <OnlineBadge online={m.online} />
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
                            <>
                              {screen}
                              {m.pcStatus?.userAtScreenIsEmployee && (
                                <span className="ml-1 text-xs text-muted-foreground">(employee)</span>
                              )}
                              {m.pcStatus?.restrictionsPaused === 'tracking_stopped' && (
                                <div className="text-xs text-amber-600">no restrictions — removed by an admin</div>
                              )}
                              {m.pcStatus?.restrictionsPaused === 'admin_console' && (
                                <div className="text-xs text-muted-foreground">no restrictions — Windows administrator</div>
                              )}
                            </>
                          ) : (
                            <span className="text-muted-foreground">—</span>
                          )}
                        </td>
                        <td className="px-4 py-3">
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
                          <Link href={`/device-specs/pcs/${m.id}`}>
                            <Button variant="ghost" size="sm">
                              Manage <ChevronRight className="ml-1 h-4 w-4" />
                            </Button>
                          </Link>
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
    </div>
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
