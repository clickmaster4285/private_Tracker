'use client';

// One-time sign-in password for ONE employee on ONE PC (Face Gate PCs).
// For an employee who cannot sign in by face (camera broken, face not enrolled): the admin
// creates a password here and tells it to the employee, who presses F2 on the gate screen and
// types their user name + the password. It works once, for a few minutes, and ends after 5 wrong
// tries. Company admin only: anyone else gets the server's plain 403 message in a toast.
// POST /machines/:id/assignments/:employeeId/gate-otp. The password is shown once — the server
// keeps only a hash.

import { useEffect, useState } from 'react';
import { Copy, KeyRound, Loader2 } from 'lucide-react';
import { toast } from 'sonner';
import { Button } from '@/components/ui/button';
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { machinesApi, type GateOtp, type Machine, type MachineAssignment } from '@/lib/api';

const DURATIONS = [
  { minutes: 5, label: '5 minutes' },
  { minutes: 10, label: '10 minutes' },
  { minutes: 30, label: '30 minutes' },
  { minutes: 60, label: '1 hour' },
];

const nameOf = (a: MachineAssignment) => a.employeeName || a.employeeId;
const pcOf = (m: Machine) => m.hostname || m.machineId;

function errMessage(e: unknown) {
  return e instanceof Error ? e.message : 'Request failed';
}

/** "4:32" left until the password ends; '' once it has ended. */
function useTimeLeft(expiresAt: string | undefined): string {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!expiresAt) return;
    const t = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(t);
  }, [expiresAt]);
  if (!expiresAt) return '';
  const left = Math.floor((new Date(expiresAt).getTime() - now) / 1000);
  if (left <= 0) return '';
  return `${Math.floor(left / 60)}:${String(left % 60).padStart(2, '0')}`;
}

function GateOtpDialog({
  machine: m,
  assignment: a,
  open,
  onOpenChange,
}: {
  machine: Machine;
  assignment: MachineAssignment;
  open: boolean;
  onOpenChange: (open: boolean) => void;
}) {
  const [minutes, setMinutes] = useState(10);
  const [busy, setBusy] = useState(false);
  const [otp, setOtp] = useState<GateOtp | null>(null);
  const left = useTimeLeft(otp?.expiresAt);

  // Closing the dialog forgets the password: it cannot be shown again.
  function change(next: boolean) {
    if (busy) return;
    if (!next) setOtp(null);
    onOpenChange(next);
  }

  async function create() {
    setBusy(true);
    try {
      setOtp(await machinesApi.issueGateOtp(m.id, a.employeeId, minutes));
    } catch (e) {
      toast.error(errMessage(e));
    } finally {
      setBusy(false);
    }
  }

  async function copy() {
    if (!otp) return;
    try {
      await navigator.clipboard.writeText(otp.code.replace(/\s/g, ''));
      toast.success('Password copied');
    } catch {
      toast.error('Could not copy — read the password from the screen');
    }
  }

  return (
    <Dialog open={open} onOpenChange={change}>
      <DialogContent className="sm:max-w-md">
        <DialogHeader>
          <DialogTitle>One-time password for {nameOf(a)}</DialogTitle>
          <DialogDescription>
            For signing in on {pcOf(m)} without the camera. It works once and ends after 5 wrong tries.
          </DialogDescription>
        </DialogHeader>

        {otp ? (
          <div className="space-y-3 text-sm">
            <div className="rounded-md border bg-muted/40 p-4 text-center">
              <div className="font-mono text-3xl font-semibold tracking-widest">{otp.code}</div>
              <div className={`mt-2 text-xs ${left ? 'text-muted-foreground' : 'text-red-600'}`}>
                {left ? `Ends in ${left}` : 'This password has ended — create a new one.'}
              </div>
            </div>
            <ol className="list-decimal space-y-1 pl-5 text-muted-foreground">
              <li>
                On the PC&apos;s sign-in screen press <span className="font-medium text-foreground">F2</span>.
              </li>
              <li>
                User name: <span className="font-mono text-foreground">{otp.windowsUser}</span> (or{' '}
                <span className="font-mono text-foreground">{otp.employeeId}</span>).
              </li>
              <li>Type the password above and press Sign in.</li>
            </ol>
            <p className="text-xs text-muted-foreground">
              This password is shown only now. The employee&apos;s shift and &quot;PC in use&quot; rules still apply.
            </p>
          </div>
        ) : (
          <div className="space-y-2 text-sm">
            <div className="font-medium">How long should it work?</div>
            <div className="flex flex-wrap gap-2">
              {DURATIONS.map((d) => (
                <Button
                  key={d.minutes}
                  type="button"
                  size="sm"
                  variant={minutes === d.minutes ? 'default' : 'outline'}
                  disabled={busy}
                  onClick={() => setMinutes(d.minutes)}
                >
                  {d.label}
                </Button>
              ))}
            </div>
            <p className="text-xs text-muted-foreground">
              Creating a new password ends any earlier one for this employee on this PC. The sign-in is recorded
              in All Alerts.
            </p>
          </div>
        )}

        <DialogFooter>
          {otp ? (
            <>
              <Button variant="outline" onClick={copy} disabled={!left}>
                <Copy className="mr-2 h-4 w-4" />
                Copy
              </Button>
              <Button onClick={() => change(false)}>Done</Button>
            </>
          ) : (
            <>
              <Button variant="outline" onClick={() => change(false)} disabled={busy}>
                Cancel
              </Button>
              <Button onClick={create} disabled={busy}>
                {busy && <Loader2 className="mr-2 h-4 w-4 animate-spin" />}
                Create password
              </Button>
            </>
          )}
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

/** Button on every employee row of the PC page. Hidden while the employee is being removed. */
export function GateOtpButton({ machine: m, assignment: a }: { machine: Machine; assignment: MachineAssignment }) {
  const [open, setOpen] = useState(false);
  if (a.status === 'removing') return null;

  const blocked = !m.faceGate
    ? 'Face Gate is off for this PC'
    : a.status !== 'created'
      ? 'the Windows account is not ready yet'
      : '';
  const title = blocked
    ? `One-time password: ${blocked}`
    : `One-time sign-in password for ${nameOf(a)} on ${pcOf(m)}`;

  // The title sits on a wrapper: a disabled button gets no mouse events, so it shows no tooltip.
  return (
    <>
      <span title={title} className="inline-flex">
        <Button variant="outline" size="sm" disabled={!!blocked} onClick={() => setOpen(true)}>
          <KeyRound className="mr-2 h-4 w-4" />
          One-time password
        </Button>
      </span>
      <GateOtpDialog machine={m} assignment={a} open={open} onOpenChange={setOpen} />
    </>
  );
}
