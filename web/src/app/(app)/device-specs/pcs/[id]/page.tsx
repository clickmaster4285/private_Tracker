'use client';

import { useCallback, useEffect, useState } from 'react';
import Link from 'next/link';
import { useParams, useRouter } from 'next/navigation';
import { ArrowLeft, Laptop, Loader2, PackageX, RefreshCw, Trash2, ShieldAlert } from 'lucide-react';
import { toast } from 'sonner';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { employeesApi, machinesApi, type Employee, type Machine, type RemovalRequest } from '@/lib/api';
import { useMachineEvents } from '@/lib/useMachineEvents';
import {
  AccountsSection,
  AdminSection,
  EmployeesSection,
  FaceGateSection,
  LiveBadge,
  OnlineBadge,
  OverviewSection,
  PcSettingsSection,
  PcPlaceSection,
  PcStatusSection,
  RuleSetSection,
  errMsg,
} from '@/components/pcs/PcParts';

export default function PcDetailPage() {
  const { id } = useParams<{ id: string }>();
  const router = useRouter();
  const [machine, setMachine] = useState<Machine | null>(null);
  const [employees, setEmployees] = useState<Employee[]>([]);
  const [loading, setLoading] = useState(true);
  const [missing, setMissing] = useState(false);
  const [removeOpen, setRemoveOpen] = useState(false);
  const [confirmText, setConfirmText] = useState('');
  const [removing, setRemoving] = useState(false);
  const [removalReq, setRemovalReq] = useState<RemovalRequest | null>(null);
  const [deciding, setDeciding] = useState(false);

  const loadRemoval = useCallback(async () => {
    try {
      const r = await machinesApi.removalRequests('pending');
      setRemovalReq((r.requests ?? []).find((x) => x.machineUuid === id) ?? null);
    } catch { /* ignore */ }
  }, [id]);

  const load = useCallback(
    async (quiet = false) => {
      if (!quiet) setLoading(true);
      try {
        const res = await machinesApi.list();
        const m = (res.machines ?? []).find((x) => x.id === id) ?? null;
        setMachine(m);
        setMissing(!m);
        loadRemoval();
      } catch (e) {
        if (!quiet) toast.error(errMsg(e));
      } finally {
        if (!quiet) setLoading(false);
      }
    },
    [id, loadRemoval],
  );

  useEffect(() => {
    load();
    employeesApi
      .list({ perPage: 1000 })
      .then((r) => setEmployees(r.data ?? []))
      .catch(() => setEmployees([]));
    const t = setInterval(() => load(true), 30_000);
    return () => clearInterval(t);
  }, [load]);

  const live = useMachineEvents(() => load(true));

  async function forget() {
    if (!machine) return;
    if (!confirm(`Forget PC ${machine.hostname}? It registers again on its next sync.`)) return;
    try {
      await machinesApi.remove(machine.id);
      toast.success('PC removed');
      router.push('/device-specs/pcs');
    } catch (e) {
      toast.error(errMsg(e));
    }
  }

  async function removeTracker() {
    if (!machine) return;
    setRemoving(true);
    try {
      const r = await machinesApi.uninstall(machine.id);
      if (r.status === 'already_queued') {
        toast.success('Removal already approved and in progress');
      } else {
        toast.success('Removal requested', {
          description: 'A second administrator must approve before the tracker is removed.',
        });
      }
      setRemoveOpen(false);
      setConfirmText('');
      load(true);
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setRemoving(false);
    }
  }

  async function decideRemoval(action: 'approve' | 'reject' | 'cancel') {
    if (!removalReq) return;
    setDeciding(true);
    try {
      if (action === 'approve') await machinesApi.approveRemoval(removalReq.id);
      else if (action === 'reject') await machinesApi.rejectRemoval(removalReq.id);
      else await machinesApi.cancelRemoval(removalReq.id);
      toast.success(
        action === 'approve' ? 'Approved — the tracker will be removed'
          : action === 'reject' ? 'Removal rejected' : 'Removal request cancelled',
      );
      setRemovalReq(null);
      load(true);
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setDeciding(false);
    }
  }

  if (loading && !machine) {
    return (
      <div className="flex min-h-[400px] items-center justify-center">
        <Loader2 className="h-8 w-8 animate-spin text-primary" />
      </div>
    );
  }

  if (missing || !machine) {
    return (
      <div className="space-y-4 p-6">
        <Link href="/device-specs/pcs" className="inline-flex items-center gap-1 text-sm text-muted-foreground hover:underline">
          <ArrowLeft className="h-4 w-4" /> All PCs
        </Link>
        <p className="text-sm text-muted-foreground">This PC was not found (it may have been removed).</p>
      </div>
    );
  }

  const m = machine;
  return (
    <div className="space-y-6 p-6">
      <Link href="/device-specs/pcs" className="inline-flex items-center gap-1 text-sm text-muted-foreground hover:underline">
        <ArrowLeft className="h-4 w-4" /> All PCs
      </Link>

      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="flex items-center gap-3">
          <div className="rounded-lg bg-primary/10 p-2">
            <Laptop className="h-6 w-6 text-primary" />
          </div>
          <div>
            <h1 className="flex items-center gap-2 text-2xl font-semibold">
              {m.hostname || m.machineId} <OnlineBadge online={m.online} updating={m.updating} />
            </h1>
            <p className="font-mono text-sm text-muted-foreground">
              {m.ipAddresses.join(', ') || '—'} · v{m.clientVersion || '?'}
            </p>
          </div>
        </div>
        <div className="flex items-center gap-2">
          <LiveBadge live={live} />
          <Button variant="outline" size="sm" onClick={() => load()} disabled={loading}>
            <RefreshCw className={`mr-2 h-4 w-4 ${loading ? 'animate-spin' : ''}`} /> Refresh
          </Button>
          <Button variant="outline" size="sm" onClick={forget}>
            <Trash2 className="mr-2 h-4 w-4" /> Forget PC
          </Button>
          <Button
            variant="destructive"
            size="sm"
            onClick={() => setRemoveOpen(true)}
            disabled={!!removalReq || m.lastUninstall?.status === 'pending' || m.lastUninstall?.status === 'sent'}
          >
            <PackageX className="mr-2 h-4 w-4" /> Remove tracker
          </Button>
        </div>
      </div>

      {/* Two-person approval: a pending removal request */}
      {removalReq && (
        <div className="flex flex-wrap items-center justify-between gap-3 rounded-lg border border-amber-500/40 bg-amber-500/10 px-4 py-3 text-sm">
          <div className="flex items-start gap-2">
            <ShieldAlert className="mt-0.5 h-4 w-4 shrink-0 text-amber-600" />
            <div>
              <div className="font-medium text-amber-700 dark:text-amber-400">Tracker removal needs a second administrator</div>
              <div className="text-muted-foreground">
                Requested by {removalReq.requestedByName || removalReq.requestedBy}
                {removalReq.reason ? ` — “${removalReq.reason}”` : ''}. {removalReq.mine
                  ? 'A different administrator must approve it.'
                  : 'Approve to remove the tracker, or reject.'}
              </div>
            </div>
          </div>
          <div className="flex gap-2">
            {removalReq.mine ? (
              <Button size="sm" variant="outline" disabled={deciding} onClick={() => decideRemoval('cancel')}>Cancel request</Button>
            ) : (
              <>
                <Button size="sm" variant="outline" disabled={deciding} onClick={() => decideRemoval('reject')}>Reject</Button>
                <Button size="sm" variant="destructive" disabled={deciding} onClick={() => decideRemoval('approve')}>
                  {deciding ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : null} Approve removal
                </Button>
              </>
            )}
          </div>
        </div>
      )}

      {m.lastUninstall && (
        <div
          className={`rounded-lg px-4 py-3 text-sm ring-1 ring-inset ${
            m.lastUninstall.status === 'failed'
              ? 'bg-destructive/10 text-destructive ring-destructive/20'
              : m.lastUninstall.status === 'applied'
                ? 'bg-success/10 text-success ring-success/20'
                : 'bg-warning/10 text-warning ring-warning/25'
          }`}
        >
          <b>Remove tracker: </b>
          {m.lastUninstall.status === 'pending' &&
            (m.online ? 'waiting for the PC to pick it up…' : 'the PC is offline — it runs as soon as it comes online.')}
          {m.lastUninstall.status === 'sent' && 'the PC received it and is removing the tracker…'}
          {m.lastUninstall.status === 'applied' && m.lastUninstall.user?.startsWith('local:') &&
            `uninstalled on the PC by Windows administrator "${m.lastUninstall.user.slice(6)}" (Control Panel) on ${new Date(m.lastUninstall.updatedAt).toLocaleString()}. Monitoring of this PC has stopped — use Forget PC to remove it from this list, or install the tracker again to track it.`}
          {m.lastUninstall.status === 'applied' && !m.lastUninstall.user?.startsWith('local:') &&
            'all policies were cleared and the uninstaller started. The PC drops off this list once the tracker is gone (use Forget PC to remove it now).'}
          {m.lastUninstall.status === 'failed' && `failed — ${m.lastUninstall.error || 'unknown error'}`}
        </div>
      )}

      <Dialog open={removeOpen} onOpenChange={(o) => { setRemoveOpen(o); if (!o) setConfirmText(''); }}>
        <DialogContent>
          <DialogHeader>
            <DialogTitle>Remove the tracker from {m.hostname || m.machineId}?</DialogTitle>
            <DialogDescription>
              The PC turns off every policy (app and web lockdown, USB / port blocks, delete block, logon hours,
              Face Gate, antivirus guard) and uninstalls Alpha AI Tracker by itself. Nobody needs to be at the PC.
              Monitoring of this PC stops. To track it again, install the tracker again.
            </DialogDescription>
          </DialogHeader>
          <div className="space-y-2">
            <p className="text-sm text-muted-foreground">
              Type <b className="font-mono text-foreground">{m.hostname || m.machineId}</b> to confirm.
            </p>
            <Input value={confirmText} onChange={(e) => setConfirmText(e.target.value)} autoFocus />
          </div>
          <DialogFooter>
            <Button variant="outline" onClick={() => setRemoveOpen(false)} disabled={removing}>
              Cancel
            </Button>
            <Button
              variant="destructive"
              onClick={removeTracker}
              disabled={removing || confirmText.trim().toLowerCase() !== (m.hostname || m.machineId).toLowerCase()}
            >
              {removing ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <PackageX className="mr-2 h-4 w-4" />}
              Remove tracker
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>

      <div className="grid gap-6 xl:grid-cols-2">
        <div className="space-y-6">
          <PcStatusSection machine={m} />
          <EmployeesSection machine={m} employees={employees} onChanged={() => load(true)} />
          <AccountsSection machine={m} />
        </div>
        <div className="space-y-6">
          <FaceGateSection machine={m} onChanged={() => load(true)} />
          <PcPlaceSection machine={m} onChanged={() => load(true)} />
          <PcSettingsSection machine={m} onChanged={() => load(true)} />
          <OverviewSection machine={m} />
          <AdminSection machine={m} onChanged={() => load(true)} />
          <RuleSetSection machine={m} />
        </div>
      </div>
    </div>
  );
}
