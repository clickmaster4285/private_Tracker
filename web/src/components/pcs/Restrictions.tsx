'use client';

// "Remove restrictions" / "Re-add restrictions" for ONE employee on ONE PC.
// While removed — and only while that employee is the one signed in at that PC — the PC records
// nothing and blocks nothing for them (PC tracker 0.0.20+). Other employees on the PC stay restricted.
// Company admin only: anyone else gets the server's plain 403 message in a toast.
// PUT /machines/:id/assignments/:employeeId/tracking; the server then pushes machine_changed, so
// open PC pages refresh by themselves (useMachineEvents) — onChanged() reloads at once as well.
// Used by the PC page (every employee row) and the PCs list (one chip per employee).

import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Loader2, Shield, ShieldOff } from 'lucide-react';
import { toast } from 'sonner';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { machinesApi, type Machine, type MachineAssignment } from '@/lib/api';
import { formatDateTime } from '@/lib/format';

/** Oldest PC tracker that honours "Remove restrictions" (the server sends supportsTrackingStop). */
export const RESTRICTIONS_MIN_VERSION = '0.0.20';

/** How long a removal lasts. '' = until an admin re-adds them (minutes left out of the request). */
const DURATIONS = [
  { minutes: '', label: 'Until I re-add them' },
  { minutes: '30', label: '30 minutes' },
  { minutes: '60', label: '1 hour' },
  { minutes: '120', label: '2 hours' },
  { minutes: '240', label: '4 hours' },
  { minutes: '480', label: '8 hours' },
  { minutes: '1440', label: '24 hours' },
];

/** Everything that is off while the restrictions are removed (wide = takes a whole line). */
const TURNED_OFF: { label: string; wide?: boolean }[] = [
  { label: 'Tracking' },
  { label: 'Screenshots' },
  { label: 'Webcam / live view' },
  { label: 'ScreenGuard' },
  { label: 'Face lock' },
  { label: 'Policy screen' },
  { label: 'Internet, app, USB, port, download, upload, delete and startup blocks', wide: true },
  { label: 'Antivirus guard' },
  { label: 'Sign-in hours' },
];

type Mode = 'remove' | 'readd';

const nameOf = (a: MachineAssignment) => a.employeeName || a.employeeId;
const pcOf = (m: Machine) => m.hostname || m.machineId;

function errMessage(e: unknown) {
  return e instanceof Error ? e.message : 'Request failed';
}

/** Clock time in the browser's time zone; the date is added when it is not today. */
function clockText(iso: string): string {
  const d = new Date(iso);
  if (d.toDateString() !== new Date().toDateString()) return formatDateTime(iso);
  return d.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' });
}

/** "until 17:30" (date added when not today) or "until re-added". */
export function restrictionsUntilText(a: MachineAssignment): string {
  return a.trackingStoppedUntil ? `until ${clockText(a.trackingStoppedUntil)}` : 'until re-added';
}

/** "Removed by Amir · Dec 4, 15:10" — who removed the restrictions and when. */
function removedByText(a: MachineAssignment): string {
  return `Removed by ${a.trackingStoppedBy || 'an administrator'} · ${formatDateTime(a.trackingStoppedAt)}`;
}

/**
 * What the PC has not confirmed yet ('' = nothing): the switch on the server and the PC's own
 * report (pcTrackingStopped) differ until the PC applies the latest change.
 */
export function restrictionsPendingText(m: Machine, a: MachineAssignment): string {
  const removed = !!a.trackingStopped;
  if (a.status === 'removing' || removed === !!a.pcTrackingStopped) return '';
  if (!m.supportsTrackingStop) {
    return removed ? `This PC needs tracker ${RESTRICTIONS_MIN_VERSION} to apply it — the restrictions stay on` : '';
  }
  if (removed) return m.online ? 'Waiting for the PC to apply it' : 'PC offline — applies when it connects';
  return m.online
    ? 'Restrictions coming back — waiting for the PC'
    : 'Restrictions coming back — PC offline, applies when it connects';
}

/** "Restrictions off · until 17:30" next to an employee whose restrictions are removed. */
export function RestrictionsBadge({ assignment: a, className = '' }: { assignment: MachineAssignment; className?: string }) {
  if (!a.trackingStopped) return null;
  return (
    <Badge
      variant="outline"
      className={`gap-1 border-amber-500/30 bg-amber-500/15 font-medium text-amber-700 dark:text-amber-300 ${className}`}
      title={removedByText(a)}
    >
      <ShieldOff className="h-3 w-3" /> Restrictions off · {restrictionsUntilText(a)}
    </Badge>
  );
}

/** Amber line under the employee while the PC has not applied the latest change yet. */
export function RestrictionsPendingHint({ machine, assignment }: { machine: Machine; assignment: MachineAssignment }) {
  const text = restrictionsPendingText(machine, assignment);
  return text ? <div className="mt-1 text-xs text-amber-700 dark:text-amber-300">{text}</div> : null;
}

/** Confirm dialog: remove the restrictions (with how long) or re-add them. */
export function RestrictionsDialog({
  machine: m,
  assignment: a,
  mode,
  open,
  onOpenChange,
  onChanged,
}: {
  machine: Machine;
  assignment: MachineAssignment;
  mode: Mode;
  open: boolean;
  onOpenChange: (open: boolean) => void;
  onChanged: () => void;
}) {
  const queryClient = useQueryClient();
  const [minutes, setMinutes] = useState('');
  const [busy, setBusy] = useState(false);
  const name = nameOf(a);
  const pc = pcOf(m);
  const remove = mode === 'remove';

  function setOpen(o: boolean) {
    if (!o) setMinutes('');
    onOpenChange(o);
  }

  async function apply() {
    setBusy(true);
    try {
      const r = await machinesApi.setTracking(m.id, a.employeeId, {
        stopped: remove,
        minutes: remove && minutes ? Number(minutes) : undefined,
      });
      const applies = m.online
        ? 'The PC applies it within seconds.'
        : 'The PC is offline — it applies this as soon as it connects.';
      if (!r.changed) {
        toast.info(remove ? `Restrictions were already removed for ${name}` : `Restrictions were already on for ${name}`);
      } else if (remove) {
        toast.success(`Restrictions removed for ${name}`, {
          description: `${
            r.trackingStoppedUntil
              ? `They come back on by themselves at ${clockText(r.trackingStoppedUntil)}.`
              : 'They stay off until you re-add them.'
          } ${applies}`,
        });
      } else {
        toast.success(`Restrictions re-added for ${name}`, { description: applies });
      }
      setOpen(false);
      onChanged();
      queryClient.invalidateQueries({ queryKey: ['machines'] });
    } catch (e) {
      toast.error(errMessage(e));
    } finally {
      setBusy(false);
    }
  }

  return (
    <Dialog open={open} onOpenChange={setOpen}>
      <DialogContent>
        {remove ? (
          <>
            <DialogHeader>
              <DialogTitle>
                Remove restrictions for {name} on {pc}?
              </DialogTitle>
              <DialogDescription>
                While {name} is the one signed in at this PC, nothing is recorded and nothing is blocked for them.
                This turns off:
              </DialogDescription>
            </DialogHeader>
            <ul className="grid list-disc gap-x-8 gap-y-1 pl-5 text-sm sm:grid-cols-2">
              {TURNED_OFF.map((t) => (
                <li key={t.label} className={t.wide ? 'sm:col-span-2' : ''}>
                  {t.label}
                </li>
              ))}
            </ul>
            <div className="space-y-1 rounded-md bg-amber-500/10 px-3 py-2 text-sm text-amber-800 ring-1 ring-inset ring-amber-500/25 dark:text-amber-300">
              <p>Anyone using {name}&apos;s Windows session is unrestricted too.</p>
              <p>
                This applies only while {name} is the one signed in at this PC. Other employees on this PC stay fully
                restricted.
              </p>
            </div>
            <label className="block space-y-1.5 text-sm">
              <span className="font-medium">How long</span>
              <select
                className="h-9 w-full rounded-md border bg-background px-3 text-sm"
                value={minutes}
                disabled={busy}
                onChange={(e) => setMinutes(e.target.value)}
              >
                {DURATIONS.map((d) => (
                  <option key={d.minutes} value={d.minutes}>
                    {d.label}
                  </option>
                ))}
              </select>
              <span className="block text-xs text-muted-foreground">
                {minutes ? 'They come back on by themselves after that time.' : 'They stay off until you re-add them.'}
              </span>
            </label>
          </>
        ) : (
          <>
            <DialogHeader>
              <DialogTitle>
                Re-add restrictions for {name} on {pc}?
              </DialogTitle>
              <DialogDescription>
                Tracking and every block come back for {name} on this PC within seconds (the internet block can take
                up to a minute).
              </DialogDescription>
            </DialogHeader>
            <p className="text-sm text-muted-foreground">
              If {name} is signed in, they see the policy screen and the face check again, apps that are not allowed
              are closed, and outside their shift Windows signs them out about a minute later.
            </p>
            {a.trackingStopped && (
              <p className="text-xs text-muted-foreground">
                Now: restrictions off {restrictionsUntilText(a)} · {removedByText(a)}
              </p>
            )}
          </>
        )}
        <DialogFooter>
          <Button variant="outline" onClick={() => setOpen(false)} disabled={busy}>
            Cancel
          </Button>
          <Button variant={remove ? 'destructive' : 'default'} onClick={apply} disabled={busy}>
            {busy ? (
              <Loader2 className="mr-2 h-4 w-4 animate-spin" />
            ) : remove ? (
              <ShieldOff className="mr-2 h-4 w-4" />
            ) : (
              <Shield className="mr-2 h-4 w-4" />
            )}
            {remove ? 'Remove restrictions' : 'Re-add restrictions'}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

/**
 * "Remove restrictions" (restrictions on) / "Re-add restrictions" (removed) for one employee on one
 * PC, with its confirm dialog. compact = small icon button for the PCs list chips.
 */
export function RestrictionsButton({
  machine: m,
  assignment: a,
  onChanged,
  compact = false,
}: {
  machine: Machine;
  assignment: MachineAssignment;
  onChanged: () => void;
  compact?: boolean;
}) {
  const [open, setOpen] = useState(false);
  const [mode, setMode] = useState<Mode>('remove');
  if (a.status === 'removing') return null; // being removed from this PC — the server refuses it

  const removed = a.trackingStopped;
  // Re-adding only clears the switch, so it always works; removing needs a tracker that honours it.
  const blocked = removed || m.supportsTrackingStop ? '' : `needs tracker ${RESTRICTIONS_MIN_VERSION}`;
  const label = removed ? 'Re-add restrictions' : 'Remove restrictions';
  const Icon = removed ? Shield : ShieldOff;
  const title = blocked
    ? `${label}: ${blocked} — this PC has ${m.clientVersion ? `v${m.clientVersion}` : 'an older version'}`
    : `${label} for ${nameOf(a)} on ${pcOf(m)}`;
  const start = () => {
    setMode(removed ? 'readd' : 'remove');
    setOpen(true);
  };
  const dialog = (
    <RestrictionsDialog machine={m} assignment={a} mode={mode} open={open} onOpenChange={setOpen} onChanged={onChanged} />
  );

  // The title sits on a wrapper: a disabled button gets no mouse events, so it shows no tooltip.
  if (compact) {
    return (
      <>
        <span title={title} className="inline-flex">
          <Button variant="ghost" size="icon" className="h-6 w-6" aria-label={label} disabled={!!blocked} onClick={start}>
            <Icon className="h-4 w-4" />
          </Button>
        </span>
        {dialog}
      </>
    );
  }
  return (
    <>
      <span title={title} className="inline-flex flex-col items-end">
        <Button variant={removed ? 'default' : 'outline'} size="sm" disabled={!!blocked} onClick={start}>
          <Icon className="mr-2 h-4 w-4" /> {label}
        </Button>
        {blocked && <span className="mt-0.5 text-[11px] text-muted-foreground">{blocked}</span>}
      </span>
      {dialog}
    </>
  );
}

/** One employee in the PCs list: name, "restrictions off" when removed, and the remove / re-add button. */
export function RestrictionsChip({
  machine: m,
  assignment: a,
  onChanged,
}: {
  machine: Machine;
  assignment: MachineAssignment;
  onChanged: () => void;
}) {
  const off = a.trackingStopped;
  const title = [
    `${nameOf(a)} (${a.employeeId})`,
    off ? `Restrictions off · ${restrictionsUntilText(a)}` : '',
    off ? removedByText(a) : '',
    restrictionsPendingText(m, a),
  ]
    .filter(Boolean)
    .join('\n');
  return (
    <span
      title={title}
      className={`inline-flex items-center gap-1 rounded-md border py-0.5 pl-2 pr-0.5 text-xs ${
        off ? 'border-amber-500/40 bg-amber-500/10' : ''
      }`}
    >
      <span className="max-w-[120px] truncate">{nameOf(a)}</span>
      {off && <span className="whitespace-nowrap font-medium text-amber-700 dark:text-amber-300">· restrictions off</span>}
      <RestrictionsButton machine={m} assignment={a} onChanged={onChanged} compact />
    </span>
  );
}
