'use client';

import { useEffect, useMemo, useState } from 'react';
import { CalendarClock, Loader2, Repeat, Trash2 } from 'lucide-react';
import { toast } from 'sonner';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Dialog, DialogContent, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { Textarea } from '@/components/ui/textarea';
import { Checkbox } from '@/components/ui/checkbox';
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/components/ui/select';
import {
  machinesApi,
  shiftAssignmentsApi,
  shiftsApi,
  type Employee,
  type ShiftAssignment,
} from '@/lib/api';

function todayIso(): string {
  const d = new Date();
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
}

/** One assignment as shown in the list: rows that differ only by PC are merged. */
type AssignmentGroup = { key: string; ids: string[]; first: ShiftAssignment };

function groupByPc(rows: ShiftAssignment[]): AssignmentGroup[] {
  const map = new Map<string, AssignmentGroup>();
  for (const r of rows) {
    const key = [r.employeeId, r.shiftId, r.startDate, r.endDate ?? '', r.replacesEmployeeId ?? ''].join('|');
    const g = map.get(key);
    if (g) g.ids.push(r.id);
    else map.set(key, { key, ids: [r.id], first: r });
  }
  return [...map.values()];
}

function dates(a: ShiftAssignment): string {
  if (!a.endDate) return `from ${a.startDate} (ongoing)`;
  return a.startDate === a.endDate ? a.startDate : `${a.startDate} → ${a.endDate}`;
}

/**
 * Extra shifts for one employee (on top of their main shift), from a date to an optional end
 * date, on the shift's working days. There is no PC field: an employee always works on their own
 * PC(s), so the server applies the shift on EVERY PC the employee is assigned to (one row per PC;
 * the list shows them once). Optionally the employee REPLACES someone who shares one of their PCs:
 * that person is then off that shift on those dates, and attendance shows who covered for whom.
 * Rules are checked by the server (409 with a message): the employee must be on a PC, the replaced
 * employee must share it, shifts of one employee never overlap, and the same shift is never held
 * by two employees on one PC.
 */
export function AssignShiftsDialog({
  employee,
  open,
  onOpenChange,
}: {
  employee: Employee | null;
  open: boolean;
  onOpenChange: (open: boolean) => void;
}) {
  const queryClient = useQueryClient();
  const employeeId = employee?.employeeId ?? '';

  const [shiftId, setShiftId] = useState('');
  const [startDate, setStartDate] = useState(todayIso());
  const [endDate, setEndDate] = useState('');
  const [replacing, setReplacing] = useState(false);
  const [replacesId, setReplacesId] = useState('');
  const [reason, setReason] = useState('');

  useEffect(() => {
    if (!open) return;
    setShiftId('');
    setStartDate(todayIso());
    setEndDate('');
    setReplacing(false);
    setReplacesId('');
    setReason('');
  }, [open, employeeId]);

  const listKey = ['shift-assignments', employeeId];
  const { data, isLoading } = useQuery({
    queryKey: listKey,
    queryFn: () => shiftAssignmentsApi.list(employeeId),
    enabled: open && !!employeeId,
  });
  const { data: shiftsData } = useQuery({
    queryKey: ['shifts', 'all'],
    queryFn: () => shiftsApi.listAll(),
    enabled: open,
  });
  const { data: machinesData } = useQuery({
    queryKey: ['machines'],
    queryFn: () => machinesApi.list(),
    enabled: open,
  });

  const live = (s: string) => s !== 'removed' && s !== 'removing' && s !== 'failed';
  // PCs this employee is assigned to — the shift applies on all of them.
  const myPcs = useMemo(
    () =>
      (machinesData?.machines ?? []).filter((m) =>
        m.assignments.some((a) => a.employeeId === employeeId && live(a.status)),
      ),
    [machinesData, employeeId],
  );
  // Replacement candidates: other employees sharing ANY of this employee's PCs (deduplicated).
  const colleagues = useMemo(() => {
    const seen = new Map<string, string>();
    for (const m of myPcs) {
      for (const a of m.assignments) {
        if (a.employeeId === employeeId || !live(a.status) || seen.has(a.employeeId)) continue;
        seen.set(a.employeeId, a.employeeName || a.employeeId);
      }
    }
    return [...seen.entries()].map(([id, name]) => ({ employeeId: id, employeeName: name }));
  }, [myPcs, employeeId]);
  // A replacement is stored only on the PCs the replaced employee also uses (server rule).
  const targetPcs = useMemo(
    () =>
      replacing && replacesId
        ? myPcs.filter((m) => m.assignments.some((a) => a.employeeId === replacesId && live(a.status)))
        : myPcs,
    [myPcs, replacing, replacesId],
  );
  const pcNames = targetPcs.map((m) => m.hostname || m.machineId).join(', ');
  const shifts = (shiftsData?.shifts ?? []).filter((s) => s.id !== data?.mainShift?.shiftId);

  const datesValid = !!startDate && (!endDate || endDate >= startDate);
  const canSave =
    !!employeeId && !!shiftId && myPcs.length > 0 && datesValid && (!replacing || !!replacesId);

  const createMutation = useMutation({
    mutationFn: () =>
      shiftAssignmentsApi.create({
        employeeId,
        shiftId: Number(shiftId),
        startDate,
        endDate: endDate || undefined,
        replacesEmployeeId: replacing ? replacesId : undefined,
        reason: reason.trim() || undefined,
      }),
    onSuccess: () => {
      toast.success(`Shift assigned to ${employee?.name ?? employeeId}`);
      queryClient.invalidateQueries({ queryKey: listKey });
      queryClient.invalidateQueries({ queryKey: ['attendance'] });
      setShiftId('');
      setReplacing(false);
      setReplacesId('');
      setReason('');
    },
    onError: (err: Error) => toast.error(err.message || 'Failed to assign the shift'),
  });

  // Deletes every row of a group (the same shift on each of the employee's PCs).
  const deleteMutation = useMutation({
    mutationFn: async (ids: string[]) => {
      for (const id of ids) await shiftAssignmentsApi.delete(id);
    },
    onSuccess: () => {
      toast.success('Shift removed');
      queryClient.invalidateQueries({ queryKey: listKey });
      queryClient.invalidateQueries({ queryKey: ['attendance'] });
    },
    onError: (err: Error) => toast.error(err.message || 'Failed to remove the shift'),
  });

  const rows = data?.data ?? [];
  const mine = groupByPc(rows.filter((r) => !r.covering));
  const coveredForMe = groupByPc(rows.filter((r) => r.covering));

  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent className="max-w-xl max-h-[90vh] overflow-y-auto">
        <DialogHeader>
          <DialogTitle className="flex items-center gap-2">
            <CalendarClock className="w-4 h-4" />
            Shifts{employee ? ` — ${employee.name}` : ''}
          </DialogTitle>
        </DialogHeader>

        <div className="rounded-md border bg-muted/30 px-3 py-2 text-sm">
          <span className="text-muted-foreground">Main shift: </span>
          {data?.mainShift ? (
            <b>
              {data.mainShift.shiftName} {data.mainShift.startTime}–{data.mainShift.endTime} ·{' '}
              {data.mainShift.workingDays}
            </b>
          ) : (
            <span>none (set it on Edit employee)</span>
          )}
        </div>

        <div className="space-y-3">
          <p className="text-sm font-medium">Add a shift</p>
          <div className="space-y-1.5">
            <Label>Shift</Label>
            <Select value={shiftId} onValueChange={setShiftId}>
              <SelectTrigger>
                <SelectValue placeholder="Pick a shift" />
              </SelectTrigger>
              <SelectContent>
                {shifts.map((s) => (
                  <SelectItem key={s.id} value={String(s.id)}>
                    {s.name} ({s.startTime}–{s.endTime})
                  </SelectItem>
                ))}
              </SelectContent>
            </Select>
          </div>
          {machinesData && myPcs.length === 0 ? (
            <p className="text-xs text-destructive">
              This employee is not assigned to any PC yet. Assign them to a PC first (Device Specs → PCs).
            </p>
          ) : myPcs.length > 0 ? (
            <p className="text-xs text-muted-foreground">
              Applies on {replacing && replacesId ? (targetPcs.length === 1 ? 'the shared PC' : 'the shared PCs') : myPcs.length === 1 ? 'their PC' : 'all their PCs'}: {pcNames}
            </p>
          ) : null}

          <div className="grid grid-cols-2 gap-3">
            <div className="space-y-1.5">
              <Label htmlFor="sa-from">From</Label>
              <Input
                id="sa-from"
                type="date"
                value={startDate}
                onChange={(e) => {
                  setStartDate(e.target.value);
                  if (endDate && e.target.value > endDate) setEndDate(e.target.value);
                }}
              />
            </div>
            <div className="space-y-1.5">
              <Label htmlFor="sa-to">To (empty = ongoing)</Label>
              <Input id="sa-to" type="date" value={endDate} min={startDate} onChange={(e) => setEndDate(e.target.value)} />
            </div>
          </div>
          {!datesValid && <p className="text-xs text-destructive">&quot;To&quot; must be on or after &quot;From&quot;.</p>}

          <div className="space-y-2 rounded-md border px-3 py-2">
            <label className="flex items-center gap-2 text-sm">
              <Checkbox
                checked={replacing}
                onCheckedChange={(v) => {
                  setReplacing(v === true);
                  if (v !== true) setReplacesId('');
                }}
                disabled={myPcs.length === 0}
              />
              Replacing another employee on their PC (optional)
            </label>
            {replacing && (
              <Select value={replacesId} onValueChange={setReplacesId}>
                <SelectTrigger>
                  <SelectValue placeholder={colleagues.length ? 'Who is being replaced?' : 'Nobody else on their PCs'} />
                </SelectTrigger>
                <SelectContent>
                  {colleagues.map((a) => (
                    <SelectItem key={a.employeeId} value={a.employeeId}>
                      {a.employeeName || a.employeeId}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            )}
            <p className="text-xs text-muted-foreground">
              The replaced employee is off this shift on these dates; attendance shows who covered for whom.
            </p>
          </div>

          <div className="space-y-1.5">
            <Label htmlFor="sa-reason">Reason (optional)</Label>
            <Textarea
              id="sa-reason"
              rows={2}
              placeholder="e.g. covering for Bilal on leave"
              value={reason}
              onChange={(e) => setReason(e.target.value)}
            />
          </div>

          <Button className="w-full" disabled={!canSave || createMutation.isPending} onClick={() => createMutation.mutate()}>
            {createMutation.isPending && <Loader2 className="w-4 h-4 mr-2 animate-spin" />}
            Assign shift
          </Button>
        </div>

        <div className="border-t pt-3 space-y-2">
          <p className="text-sm font-medium">Extra and replacement shifts</p>
          {isLoading ? (
            <div className="flex justify-center py-3">
              <Loader2 className="w-4 h-4 animate-spin text-muted-foreground" />
            </div>
          ) : mine.length === 0 ? (
            <p className="text-sm text-muted-foreground">None.</p>
          ) : (
            <ul className="space-y-1.5">
              {mine.map(({ key, ids, first: a }) => (
                <li key={key} className="flex items-start justify-between gap-2 rounded-md border px-3 py-2 text-sm">
                  <div className="min-w-0">
                    <p>
                      <b>{a.shiftName}</b> {a.startTime}–{a.endTime} · {dates(a)}
                    </p>
                    {a.replacesEmployeeId && (
                      <p className="flex items-center gap-1 text-xs text-amber-600">
                        <Repeat className="w-3 h-3" /> replacing {a.replacesEmployeeName || a.replacesEmployeeId}
                      </p>
                    )}
                    {a.reason && <p className="text-xs text-muted-foreground break-words">{a.reason}</p>}
                  </div>
                  <Button
                    type="button"
                    variant="ghost"
                    size="icon"
                    className="h-7 w-7 shrink-0"
                    aria-label="Remove shift"
                    disabled={deleteMutation.isPending}
                    onClick={() => deleteMutation.mutate(ids)}
                  >
                    <Trash2 className="w-4 h-4 text-muted-foreground" />
                  </Button>
                </li>
              ))}
            </ul>
          )}
          {coveredForMe.length > 0 && (
            <>
              <p className="pt-2 text-sm font-medium">Covered by others (this employee is off)</p>
              <ul className="space-y-1.5">
                {coveredForMe.map(({ key, first: a }) => (
                  <li key={key} className="rounded-md border border-dashed px-3 py-2 text-sm">
                    <b>{a.shiftName}</b> {a.startTime}–{a.endTime} · covered by {a.employeeName || a.employeeId} ·{' '}
                    {dates(a)}
                  </li>
                ))}
              </ul>
            </>
          )}
        </div>
      </DialogContent>
    </Dialog>
  );
}
