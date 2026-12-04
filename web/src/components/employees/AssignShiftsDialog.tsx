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

function dates(a: ShiftAssignment): string {
  if (!a.endDate) return `from ${a.startDate} (ongoing)`;
  return a.startDate === a.endDate ? a.startDate : `${a.startDate} → ${a.endDate}`;
}

/**
 * Extra shifts for one employee (on top of their main shift), each on one of their PCs, from a
 * date to an optional end date, on the shift's working days. Optionally the employee REPLACES
 * someone assigned to the same PC: that person is then off that shift on those dates, and
 * attendance shows who covered for whom. Rules are checked by the server (409 with a message):
 * the employee and the replaced employee must be on that PC, shifts of one employee never
 * overlap, and the same shift is never held by two employees on one PC.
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
  const [machineId, setMachineId] = useState('');
  const [startDate, setStartDate] = useState(todayIso());
  const [endDate, setEndDate] = useState('');
  const [replacing, setReplacing] = useState(false);
  const [replacesId, setReplacesId] = useState('');
  const [reason, setReason] = useState('');

  useEffect(() => {
    if (!open) return;
    setShiftId('');
    setMachineId('');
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
  // Only PCs this employee is assigned to (rule: a shift is always on one of their PCs).
  const myPcs = useMemo(
    () =>
      (machinesData?.machines ?? []).filter((m) =>
        m.assignments.some((a) => a.employeeId === employeeId && live(a.status)),
      ),
    [machinesData, employeeId],
  );
  const pc = myPcs.find((m) => m.id === machineId);
  // Replacement candidates: other employees on the SAME PC.
  const colleagues = (pc?.assignments ?? []).filter((a) => a.employeeId !== employeeId && live(a.status));
  const shifts = (shiftsData?.shifts ?? []).filter((s) => s.id !== data?.mainShift?.shiftId);

  const datesValid = !!startDate && (!endDate || endDate >= startDate);
  const canSave =
    !!employeeId && !!shiftId && !!machineId && datesValid && (!replacing || !!replacesId);

  const createMutation = useMutation({
    mutationFn: () =>
      shiftAssignmentsApi.create({
        employeeId,
        shiftId: Number(shiftId),
        machineId,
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

  const deleteMutation = useMutation({
    mutationFn: (id: string) => shiftAssignmentsApi.delete(id),
    onSuccess: () => {
      toast.success('Shift removed');
      queryClient.invalidateQueries({ queryKey: listKey });
      queryClient.invalidateQueries({ queryKey: ['attendance'] });
    },
    onError: (err: Error) => toast.error(err.message || 'Failed to remove the shift'),
  });

  const rows = data?.data ?? [];
  const mine = rows.filter((r) => !r.covering);
  const coveredForMe = rows.filter((r) => r.covering);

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
          <div className="grid grid-cols-2 gap-3">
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
            <div className="space-y-1.5">
              <Label>PC</Label>
              <Select
                value={machineId}
                onValueChange={(v) => {
                  setMachineId(v);
                  setReplacesId('');
                }}
              >
                <SelectTrigger>
                  <SelectValue placeholder={myPcs.length ? 'Pick a PC' : 'Not assigned to any PC'} />
                </SelectTrigger>
                <SelectContent>
                  {myPcs.map((m) => (
                    <SelectItem key={m.id} value={m.id}>
                      {m.hostname || m.machineId}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
            </div>
          </div>
          {myPcs.length === 0 && (
            <p className="text-xs text-muted-foreground">
              Assign this employee to a PC first (Device Specs → PCs). A shift is always on one of their PCs.
            </p>
          )}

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
              <Checkbox checked={replacing} onCheckedChange={(v) => setReplacing(v === true)} disabled={!machineId} />
              Replacing another employee on this PC (optional)
            </label>
            {replacing && (
              <Select value={replacesId} onValueChange={setReplacesId}>
                <SelectTrigger>
                  <SelectValue placeholder={colleagues.length ? 'Who is being replaced?' : 'Nobody else on this PC'} />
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
              {mine.map((a) => (
                <li key={a.id} className="flex items-start justify-between gap-2 rounded-md border px-3 py-2 text-sm">
                  <div className="min-w-0">
                    <p>
                      <b>{a.shiftName}</b> {a.startTime}–{a.endTime} · PC {a.machineName} · {dates(a)}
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
                    onClick={() => deleteMutation.mutate(a.id)}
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
                {coveredForMe.map((a) => (
                  <li key={a.id} className="rounded-md border border-dashed px-3 py-2 text-sm">
                    <b>{a.shiftName}</b> {a.startTime}–{a.endTime} · covered by {a.employeeName || a.employeeId} ·
                    PC {a.machineName} · {dates(a)}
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
