'use client';

import { useEffect, useMemo, useState } from 'react';
import { Loader2, Search, Users, Laptop, CheckCircle2, XCircle, UserPlus } from 'lucide-react';
import { toast } from 'sonner';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Checkbox } from '@/components/ui/checkbox';
import { Badge } from '@/components/ui/badge';
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle,
} from '@/components/ui/dialog';
import {
  employeesApi, machinesApi, ApiError, type Machine, type Employee, type BulkAssignOutcome,
} from '@/lib/api';

type Mode = 'spread' | 'cross';

/**
 * Assign many employees to many PCs in one go — for standing up a test batch.
 * Two modes:
 *   • Spread   — each selected employee goes to ONE PC, cycling through the selected PCs.
 *   • Everyone — every selected employee is assigned to every selected PC (shared PCs).
 * Each pair is sent to POST /machines/bulk-assign and reported independently, so one clash
 * (e.g. two testers sharing a shift on a PC) never blocks the rest.
 */
export function BulkAssignDialog({ machines, onDone }: { machines: Machine[]; onDone: () => void }) {
  const [open, setOpen] = useState(false);
  const [employees, setEmployees] = useState<Employee[]>([]);
  const [loadingEmps, setLoadingEmps] = useState(false);
  const [empQuery, setEmpQuery] = useState('');
  const [pcQuery, setPcQuery] = useState('');
  const [selEmps, setSelEmps] = useState<Set<string>>(new Set());
  const [selPcs, setSelPcs] = useState<Set<string>>(new Set());
  const [mode, setMode] = useState<Mode>('spread');
  const [running, setRunning] = useState(false);
  const [outcome, setOutcome] = useState<{ assigned: number; failed: number; fails: BulkAssignOutcome[] } | null>(null);

  // Load every employee once the dialog opens.
  useEffect(() => {
    if (!open) return;
    setLoadingEmps(true);
    employeesApi.list({ perPage: 1000 }).then(
      (res) => setEmployees(res.data ?? []),
      () => toast.error('Could not load employees'),
    ).finally(() => setLoadingEmps(false));
  }, [open]);

  // Reset everything when the dialog closes.
  useEffect(() => {
    if (open) return;
    setSelEmps(new Set());
    setSelPcs(new Set());
    setEmpQuery('');
    setPcQuery('');
    setMode('spread');
    setOutcome(null);
  }, [open]);

  const empName = useMemo(() => {
    const m = new Map<string, string>();
    employees.forEach((e) => m.set(e.employeeId, e.name));
    return m;
  }, [employees]);
  const pcName = useMemo(() => {
    const m = new Map<string, string>();
    machines.forEach((x) => m.set(x.id, x.hostname || x.machineId));
    return m;
  }, [machines]);

  const shownEmps = useMemo(() => {
    const q = empQuery.trim().toLowerCase();
    return employees.filter(
      (e) => !q || e.name.toLowerCase().includes(q) || e.employeeId.toLowerCase().includes(q)
        || (e.department || '').toLowerCase().includes(q),
    );
  }, [employees, empQuery]);
  const shownPcs = useMemo(() => {
    const q = pcQuery.trim().toLowerCase();
    return machines.filter(
      (m) => !q || (m.hostname || '').toLowerCase().includes(q) || m.machineId.toLowerCase().includes(q),
    );
  }, [machines, pcQuery]);

  const toggle = (set: Set<string>, key: string, setFn: (s: Set<string>) => void) => {
    const next = new Set(set);
    next.has(key) ? next.delete(key) : next.add(key);
    setFn(next);
  };

  // Who is already assigned to which PC (status 'removing' is on its way out, so it does not count).
  const assignedSet = useMemo(() => {
    const s = new Set<string>();
    machines.forEach((m) => m.assignments.forEach((a) => {
      if (a.status !== 'removing') s.add(m.id + '|' + a.employeeId);
    }));
    return s;
  }, [machines]);

  // The ordered lists drive both the preview count and the pairs we send.
  const empIds = useMemo(() => employees.map((e) => e.employeeId).filter((id) => selEmps.has(id)), [employees, selEmps]);
  const pcIds = useMemo(() => machines.map((m) => m.id).filter((id) => selPcs.has(id)), [machines, selPcs]);

  const allPairs = useMemo(() => {
    if (empIds.length === 0 || pcIds.length === 0) return [];
    if (mode === 'cross') return empIds.flatMap((e) => pcIds.map((p) => ({ employeeId: e, machineId: p })));
    return empIds.map((e, i) => ({ employeeId: e, machineId: pcIds[i % pcIds.length] })); // spread
  }, [empIds, pcIds, mode]);

  // Skip pairs already assigned — an employee already on a PC is a no-op, so we do not re-send it.
  const pairs = useMemo(
    () => allPairs.filter((p) => !assignedSet.has(p.machineId + '|' + p.employeeId)),
    [allPairs, assignedSet],
  );
  const skipped = allPairs.length - pairs.length;

  // Is this employee already on one of the currently-selected PCs? (shown as a badge)
  const alreadyOnSelected = (employeeId: string) =>
    pcIds.length > 0 && pcIds.some((p) => assignedSet.has(p + '|' + employeeId));

  const run = async () => {
    if (pairs.length === 0) return;
    setRunning(true);
    setOutcome(null);
    try {
      const res = await machinesApi.bulkAssign(pairs);
      setOutcome({ assigned: res.assigned, failed: res.failed, fails: res.results.filter((r) => r.status === 'failed') });
      if (res.failed === 0) toast.success(`Assigned ${res.assigned} of ${pairs.length}`);
      else toast.warning(`Assigned ${res.assigned}, ${res.failed} could not be assigned`);
      onDone();
    } catch (e) {
      toast.error(e instanceof ApiError ? e.message : 'Bulk assign failed');
    } finally {
      setRunning(false);
    }
  };

  return (
    <Dialog open={open} onOpenChange={setOpen}>
      <Button variant="outline" size="sm" onClick={() => setOpen(true)}>
        <UserPlus className="mr-2 h-4 w-4" /> Bulk assign
      </Button>
      <DialogContent className="max-w-3xl">
        <DialogHeader>
          <DialogTitle>Assign employees to PCs</DialogTitle>
          <DialogDescription>
            Pick the employees and the PCs, choose how to pair them, then assign. Each PC provisions a
            Windows account for every employee assigned to it.
          </DialogDescription>
        </DialogHeader>

        <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
          {/* Employees */}
          <div className="rounded-lg border border-border">
            <div className="flex items-center justify-between gap-2 border-b border-border px-3 py-2">
              <span className="flex items-center gap-2 text-sm font-medium"><Users className="h-4 w-4" /> Employees</span>
              <Badge variant="secondary">{selEmps.size} selected</Badge>
            </div>
            <div className="p-2">
              <div className="relative mb-2">
                <Search className="pointer-events-none absolute left-2.5 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground" />
                <Input value={empQuery} onChange={(e) => setEmpQuery(e.target.value)} placeholder="Search employees…" className="pl-9 h-9" />
              </div>
              <div className="mb-2 flex gap-2 text-xs">
                <button className="text-primary hover:underline" onClick={() => setSelEmps(new Set(shownEmps.map((e) => e.employeeId)))}>Select all shown</button>
                <button className="text-muted-foreground hover:underline" onClick={() => setSelEmps(new Set())}>Clear</button>
              </div>
              <div className="h-56 overflow-y-auto pr-1">
                {loadingEmps ? (
                  <div className="flex h-full items-center justify-center text-muted-foreground"><Loader2 className="h-5 w-5 animate-spin" /></div>
                ) : shownEmps.length === 0 ? (
                  <p className="py-6 text-center text-sm text-muted-foreground">No employees match.</p>
                ) : shownEmps.map((e) => (
                  <label key={e.employeeId} className="flex cursor-pointer items-center gap-2 rounded px-2 py-1.5 hover:bg-muted">
                    <Checkbox checked={selEmps.has(e.employeeId)} onCheckedChange={() => toggle(selEmps, e.employeeId, setSelEmps)} />
                    <span className="min-w-0 flex-1 truncate text-sm">{e.name}</span>
                    {alreadyOnSelected(e.employeeId) ? (
                      <span className="shrink-0 rounded bg-amber-500/15 px-1.5 py-0.5 text-[10px] font-medium text-amber-700 dark:text-amber-400">On selected PC</span>
                    ) : (
                      <span className="shrink-0 text-xs text-muted-foreground">{e.department || e.employeeId}</span>
                    )}
                  </label>
                ))}
              </div>
            </div>
          </div>

          {/* PCs */}
          <div className="rounded-lg border border-border">
            <div className="flex items-center justify-between gap-2 border-b border-border px-3 py-2">
              <span className="flex items-center gap-2 text-sm font-medium"><Laptop className="h-4 w-4" /> PCs</span>
              <Badge variant="secondary">{selPcs.size} selected</Badge>
            </div>
            <div className="p-2">
              <div className="relative mb-2">
                <Search className="pointer-events-none absolute left-2.5 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground" />
                <Input value={pcQuery} onChange={(e) => setPcQuery(e.target.value)} placeholder="Search PCs…" className="pl-9 h-9" />
              </div>
              <div className="mb-2 flex gap-2 text-xs">
                <button className="text-primary hover:underline" onClick={() => setSelPcs(new Set(shownPcs.map((m) => m.id)))}>Select all shown</button>
                <button className="text-muted-foreground hover:underline" onClick={() => setSelPcs(new Set())}>Clear</button>
              </div>
              <div className="h-56 overflow-y-auto pr-1">
                {shownPcs.length === 0 ? (
                  <p className="py-6 text-center text-sm text-muted-foreground">No PCs match.</p>
                ) : shownPcs.map((m) => (
                  <label key={m.id} className="flex cursor-pointer items-center gap-2 rounded px-2 py-1.5 hover:bg-muted">
                    <Checkbox checked={selPcs.has(m.id)} onCheckedChange={() => toggle(selPcs, m.id, setSelPcs)} />
                    <span className="min-w-0 flex-1 truncate text-sm">{m.hostname || m.machineId}</span>
                    <span className={`h-2 w-2 shrink-0 rounded-full ${m.online ? 'bg-emerald-500' : 'bg-muted-foreground/40'}`} title={m.online ? 'Online' : 'Offline'} />
                  </label>
                ))}
              </div>
            </div>
          </div>
        </div>

        {/* Mode */}
        <div className="rounded-lg border border-border p-3">
          <p className="mb-2 text-sm font-medium">How to pair</p>
          <div className="grid grid-cols-1 gap-2 sm:grid-cols-2">
            <button
              onClick={() => setMode('spread')}
              className={`rounded-lg border p-3 text-left text-sm transition ${mode === 'spread' ? 'border-primary bg-primary/5' : 'border-border hover:bg-muted'}`}
            >
              <span className="font-medium">Spread across PCs</span>
              <span className="mt-0.5 block text-xs text-muted-foreground">Each employee gets one PC, cycling through the selected PCs.</span>
            </button>
            <button
              onClick={() => setMode('cross')}
              className={`rounded-lg border p-3 text-left text-sm transition ${mode === 'cross' ? 'border-primary bg-primary/5' : 'border-border hover:bg-muted'}`}
            >
              <span className="font-medium">Every employee on every PC</span>
              <span className="mt-0.5 block text-xs text-muted-foreground">Shared PCs: all selected employees on all selected PCs.</span>
            </button>
          </div>
        </div>

        {outcome && outcome.fails.length > 0 && (
          <div className="max-h-32 overflow-y-auto rounded-lg border border-amber-500/40 bg-amber-500/5 p-2 text-xs">
            <p className="mb-1 flex items-center gap-1.5 font-medium text-amber-700 dark:text-amber-400"><XCircle className="h-3.5 w-3.5" /> {outcome.fails.length} could not be assigned</p>
            {outcome.fails.map((f, i) => (
              <p key={i} className="truncate text-muted-foreground">
                {(empName.get(f.employeeId) || f.employeeId)} → {(pcName.get(f.machineId) || f.machineId)}: {f.error}
              </p>
            ))}
          </div>
        )}
        {outcome && outcome.failed === 0 && (
          <p className="flex items-center gap-1.5 text-sm text-emerald-600"><CheckCircle2 className="h-4 w-4" /> All {outcome.assigned} assignments applied.</p>
        )}

        <DialogFooter className="items-center gap-2 sm:justify-between">
          <span className="text-sm text-muted-foreground">
            {allPairs.length === 0
              ? 'Select employees and PCs'
              : pairs.length === 0
              ? `Already assigned (${skipped}) — nothing to do`
              : `${pairs.length} assignment${pairs.length === 1 ? '' : 's'} will be made${skipped > 0 ? ` · ${skipped} already assigned` : ''}`}
          </span>
          <div className="flex gap-2">
            <Button variant="ghost" onClick={() => setOpen(false)}>Close</Button>
            <Button onClick={run} disabled={running || pairs.length === 0}>
              {running ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <UserPlus className="mr-2 h-4 w-4" />}
              Assign {pairs.length > 0 ? pairs.length : ''}
            </Button>
          </div>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
