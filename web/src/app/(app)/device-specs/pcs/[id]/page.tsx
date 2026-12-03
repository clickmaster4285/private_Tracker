'use client';

import { useCallback, useEffect, useState } from 'react';
import Link from 'next/link';
import { useParams, useRouter } from 'next/navigation';
import { ArrowLeft, Laptop, Loader2, RefreshCw, Trash2 } from 'lucide-react';
import { toast } from 'sonner';
import { Button } from '@/components/ui/button';
import { employeesApi, machinesApi, type Employee, type Machine } from '@/lib/api';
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

  const load = useCallback(
    async (quiet = false) => {
      if (!quiet) setLoading(true);
      try {
        const res = await machinesApi.list();
        const m = (res.machines ?? []).find((x) => x.id === id) ?? null;
        setMachine(m);
        setMissing(!m);
      } catch (e) {
        if (!quiet) toast.error(errMsg(e));
      } finally {
        if (!quiet) setLoading(false);
      }
    },
    [id],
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
              {m.hostname || m.machineId} <OnlineBadge online={m.online} />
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
        </div>
      </div>

      <div className="grid gap-6 xl:grid-cols-2">
        <div className="space-y-6">
          <PcStatusSection machine={m} />
          <EmployeesSection machine={m} employees={employees} onChanged={() => load(true)} />
          <AccountsSection machine={m} />
        </div>
        <div className="space-y-6">
          <FaceGateSection machine={m} onChanged={() => load(true)} />
          <PcSettingsSection machine={m} onChanged={() => load(true)} />
          <OverviewSection machine={m} />
          <AdminSection machine={m} onChanged={() => load(true)} />
          <RuleSetSection machine={m} />
        </div>
      </div>
    </div>
  );
}
