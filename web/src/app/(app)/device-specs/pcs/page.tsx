'use client';

import { useCallback, useEffect, useMemo, useState } from 'react';
import { KeyRound, Laptop, Loader2, RefreshCw, ShieldCheck, Trash2, UserPlus, UserMinus, Wifi, WifiOff } from 'lucide-react';
import { toast } from 'sonner';
import { Button } from '@/components/ui/button';
import { Badge } from '@/components/ui/badge';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { Input } from '@/components/ui/input';
import { Switch } from '@/components/ui/switch';
import {
  ApiError,
  employeesApi,
  machinesApi,
  type Employee,
  type Machine,
  type MachineAssignmentStatus,
} from '@/lib/api';
import { formatDateTime } from '@/lib/format';
import { useMachineEvents } from '@/lib/useMachineEvents';

const STATUS_LABEL: Record<MachineAssignmentStatus, string> = {
  pending: 'Waiting for PC',
  created: 'Account ready',
  failed: 'Failed',
  removing: 'Removing',
};

const STATUS_CLASS: Record<MachineAssignmentStatus, string> = {
  pending: 'bg-amber-500/15 text-amber-700 dark:text-amber-300 border-amber-500/30',
  created: 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-300 border-emerald-500/30',
  failed: 'bg-red-500/15 text-red-700 dark:text-red-300 border-red-500/30',
  removing: 'bg-slate-500/15 text-slate-700 dark:text-slate-300 border-slate-500/30',
};

function errMsg(e: unknown) {
  return e instanceof ApiError ? e.message : e instanceof Error ? e.message : 'Request failed';
}

export default function PcsPage() {
  const [machines, setMachines] = useState<Machine[]>([]);
  const [employees, setEmployees] = useState<Employee[]>([]);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState<string | null>(null);
  const [pick, setPick] = useState<Record<string, string>>({});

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
    employeesApi
      .list({ perPage: 1000 })
      .then((r) => setEmployees(r.data ?? []))
      .catch(() => setEmployees([]));
    // Real-time updates arrive over the WebSocket below; this slow refresh only keeps the
    // Online/Offline badges honest when a PC silently disappears.
    const t = setInterval(() => load(true), 30_000);
    return () => clearInterval(t);
  }, [load]);

  const live = useMachineEvents(() => load(true));

  const sortedEmployees = useMemo(
    () => [...employees].sort((a, b) => a.name.localeCompare(b.name)),
    [employees],
  );

  async function assign(m: Machine) {
    const employeeId = pick[m.id];
    if (!employeeId) return;
    setBusy(m.id);
    try {
      const r = await machinesApi.assign(m.id, employeeId);
      toast.success(r.windowsUser ? `Assigned — Windows user "${r.windowsUser}"` : 'Assigned');
      setPick((p) => ({ ...p, [m.id]: '' }));
      await load(true);
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setBusy(null);
    }
  }

  async function unassign(m: Machine, employeeId: string, name: string) {
    if (!confirm(`Remove ${name} from ${m.hostname}? Their Windows account will be disabled (files are kept).`)) return;
    setBusy(m.id + employeeId);
    try {
      await machinesApi.unassign(m.id, employeeId);
      toast.success('Removed — the PC disables the account on its next sync');
      await load(true);
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setBusy(null);
    }
  }

  async function forget(m: Machine) {
    if (!confirm(`Forget PC ${m.hostname}? It registers again on its next sync.`)) return;
    setBusy(m.id);
    try {
      await machinesApi.remove(m.id);
      await load(true);
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setBusy(null);
    }
  }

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
              PCs register themselves when Alpha Tracker is installed. Assign employees and each one gets
              their own Windows account on that PC, where Alpha signs in automatically.
            </p>
          </div>
        </div>
        <div className="flex items-center gap-2">
          <Badge
            variant="outline"
            className={live ? 'border-emerald-500/30 text-emerald-600' : 'text-muted-foreground'}
            title={live ? 'Changes appear instantly (WebSocket)' : 'Reconnecting… (refreshing every 30 s)'}
          >
            <span className={`mr-1.5 inline-block h-2 w-2 rounded-full ${live ? 'bg-emerald-500' : 'bg-slate-400'}`} />
            {live ? 'Live' : 'Connecting'}
          </Badge>
          <Button variant="outline" size="sm" onClick={() => load()} disabled={loading}>
            <RefreshCw className={`mr-2 h-4 w-4 ${loading ? 'animate-spin' : ''}`} /> Refresh
          </Button>
        </div>
      </div>

      {loading && machines.length === 0 ? (
        <div className="flex min-h-[300px] items-center justify-center">
          <Loader2 className="h-8 w-8 animate-spin text-primary" />
        </div>
      ) : machines.length === 0 ? (
        <Card>
          <CardContent className="py-12 text-center text-sm text-muted-foreground">
            No PCs yet. Install Alpha Tracker (with the DLP service) on a PC — it appears here within a minute.
          </CardContent>
        </Card>
      ) : (
        <div className="grid gap-4 xl:grid-cols-2">
          {machines.map((m) => {
            const assignedIds = new Set(m.assignments.map((a) => a.employeeId));
            return (
              <Card key={m.id}>
                <CardHeader className="pb-3">
                  <div className="flex items-start justify-between gap-3">
                    <div>
                      <CardTitle className="flex items-center gap-2 text-lg">
                        {m.hostname || m.machineId}
                        {m.online ? (
                          <Badge variant="outline" className="gap-1 border-emerald-500/30 text-emerald-600">
                            <Wifi className="h-3 w-3" /> Online
                          </Badge>
                        ) : (
                          <Badge variant="outline" className="gap-1 text-muted-foreground">
                            <WifiOff className="h-3 w-3" /> Offline
                          </Badge>
                        )}
                      </CardTitle>
                      <p className="mt-1 text-xs text-muted-foreground">Last seen {formatDateTime(m.lastSeenAt)}</p>
                    </div>
                    <Button
                      variant="ghost"
                      size="icon"
                      title="Forget this PC"
                      onClick={() => forget(m)}
                      disabled={busy === m.id}
                    >
                      <Trash2 className="h-4 w-4" />
                    </Button>
                  </div>
                </CardHeader>
                <CardContent className="space-y-4">
                  <dl className="grid grid-cols-[110px_1fr] gap-x-3 gap-y-1 text-sm">
                    <dt className="text-muted-foreground">IP address</dt>
                    <dd className="font-mono">{m.ipAddresses.length ? m.ipAddresses.join(', ') : '—'}</dd>
                    <dt className="text-muted-foreground">MAC address</dt>
                    <dd className="font-mono">{m.macAddress || '—'}</dd>
                    <dt className="text-muted-foreground">Windows</dt>
                    <dd>{m.hardware?.os || m.osName || '—'}</dd>
                    <dt className="text-muted-foreground">Computer</dt>
                    <dd>{[m.hardware?.manufacturer, m.hardware?.model].filter(Boolean).join(' ') || '—'}</dd>
                    <dt className="text-muted-foreground">Serial</dt>
                    <dd className="font-mono">{m.hardware?.serial || '—'}</dd>
                    <dt className="text-muted-foreground">CPU</dt>
                    <dd>{m.hardware?.cpu ? `${m.hardware.cpu}${m.hardware.cores ? ` · ${m.hardware.cores} cores` : ''}` : '—'}</dd>
                    <dt className="text-muted-foreground">Memory / disk</dt>
                    <dd>
                      {m.hardware?.ramMb ? `${(m.hardware.ramMb / 1024).toFixed(1)} GB RAM` : '—'}
                      {m.hardware?.diskGb ? ` · ${m.hardware.diskGb} GB disk (${m.hardware.diskFreeGb ?? 0} GB free)` : ''}
                    </dd>
                    <dt className="text-muted-foreground">Registered</dt>
                    <dd>{formatDateTime(m.registeredAt)}</dd>
                  </dl>

                  <LocalAccounts machine={m} />
                  <AdminPanel machine={m} onChanged={() => load(true)} />

                  <div>
                    <h3 className="mb-2 text-sm font-medium">Employees on this PC</h3>
                    {m.assignments.length === 0 ? (
                      <p className="text-sm text-muted-foreground">Nobody assigned yet.</p>
                    ) : (
                      <ul className="divide-y rounded-md border">
                        {m.assignments.map((a) => (
                          <li key={a.employeeId} className="flex items-center justify-between gap-3 px-3 py-2 text-sm">
                            <div className="min-w-0">
                              <div className="font-medium">
                                {a.employeeName || a.employeeId}{' '}
                                <span className="text-xs text-muted-foreground">({a.employeeId})</span>
                              </div>
                              <div className="text-xs text-muted-foreground">
                                Windows user: <span className="font-mono">{a.windowsUser}</span>
                              </div>
                              {a.status === 'failed' && a.lastError && (
                                <div className="mt-1 text-xs text-red-600">{a.lastError}</div>
                              )}
                            </div>
                            <div className="flex shrink-0 items-center gap-2">
                              <Badge variant="outline" className={STATUS_CLASS[a.status]}>
                                {STATUS_LABEL[a.status] ?? a.status}
                              </Badge>
                              {a.status !== 'removing' && (
                                <Button
                                  variant="ghost"
                                  size="icon"
                                  title="Remove from this PC"
                                  disabled={busy === m.id + a.employeeId}
                                  onClick={() => unassign(m, a.employeeId, a.employeeName || a.employeeId)}
                                >
                                  <UserMinus className="h-4 w-4" />
                                </Button>
                              )}
                            </div>
                          </li>
                        ))}
                      </ul>
                    )}
                  </div>

                  <div className="flex gap-2">
                    <select
                      className="h-9 flex-1 rounded-md border bg-background px-3 text-sm"
                      value={pick[m.id] ?? ''}
                      onChange={(e) => setPick((p) => ({ ...p, [m.id]: e.target.value }))}
                    >
                      <option value="">Choose an employee…</option>
                      {sortedEmployees
                        .filter((e) => !assignedIds.has(e.employeeId))
                        .map((e) => (
                          <option key={e.employeeId} value={e.employeeId}>
                            {e.name} ({e.employeeId})
                          </option>
                        ))}
                    </select>
                    <Button size="sm" onClick={() => assign(m)} disabled={!pick[m.id] || busy === m.id}>
                      <UserPlus className="mr-2 h-4 w-4" /> Assign
                    </Button>
                  </div>
                </CardContent>
              </Card>
            );
          })}
        </div>
      )}
    </div>
  );
}

function LocalAccounts({ machine: m }: { machine: Machine }) {
  const accounts = m.localAccounts ?? [];
  if (accounts.length === 0) return null;
  return (
    <div>
      <h3 className="mb-2 text-sm font-medium">Windows accounts on this PC</h3>
      <ul className="divide-y rounded-md border text-sm">
        {accounts.map((a) => (
          <li key={a.sid} className="flex items-center justify-between gap-2 px-3 py-1.5">
            <span className="min-w-0 truncate">
              <span className="font-medium">{a.name}</span>
              {a.profilePath && <span className="ml-2 text-xs text-muted-foreground">{a.profilePath}</span>}
            </span>
            <span className="flex shrink-0 gap-1">
              {a.isAdmin && <Badge variant="secondary">Admin</Badge>}
              {a.alphaManaged && <Badge variant="outline">Alpha</Badge>}
              {m.adminProtect && m.adminAccount.toLowerCase() === a.name.toLowerCase() && (
                <Badge variant="outline" className="border-emerald-500/30 text-emerald-600">
                  Protected
                </Badge>
              )}
              {!a.enabled && (
                <Badge variant="outline" className="text-muted-foreground">
                  Disabled
                </Badge>
              )}
            </span>
          </li>
        ))}
      </ul>
    </div>
  );
}

function AdminPanel({ machine: m, onChanged }: { machine: Machine; onChanged: () => void }) {
  // Windows' built-in "Administrator" is hidden and disabled by default — never offer it
  // unless it is already switched on (or already the managed account).
  const admins = (m.localAccounts ?? []).filter(
    (a) =>
      a.isAdmin &&
      !a.alphaManaged &&
      (!a.isBuiltinAdmin || a.enabled || a.name.toLowerCase() === m.adminAccount.toLowerCase()),
  );
  // Default to the PC's own, already-used admin account (e.g. the one that installed Windows).
  const preferred =
    admins.find((a) => !a.isBuiltinAdmin && a.profilePath) ?? admins.find((a) => !a.isBuiltinAdmin) ?? admins[0];
  const [account, setAccount] = useState(m.adminAccount || '');
  const [password, setPassword] = useState('');
  const [confirmPw, setConfirmPw] = useState('');
  const [busy, setBusy] = useState(false);
  const firstAdmin = preferred?.name ?? '';

  useEffect(() => {
    if (!account && firstAdmin) setAccount(m.adminAccount || firstAdmin);
  }, [account, firstAdmin, m.adminAccount]);

  async function toggleProtect(protect: boolean) {
    if (!account) {
      toast.error('Choose the administrator account first');
      return;
    }
    setBusy(true);
    try {
      await machinesApi.setAdmin(m.id, account, protect);
      toast.success(protect ? `"${account}" is now protected` : 'Protection turned off');
      onChanged();
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setBusy(false);
    }
  }

  async function savePassword() {
    if (password.length < 8) {
      toast.error('Password must be at least 8 characters');
      return;
    }
    if (password !== confirmPw) {
      toast.error('Passwords do not match');
      return;
    }
    setBusy(true);
    try {
      await machinesApi.setPassword(m.id, account, password);
      toast.success(`Password sent to ${m.hostname} — applied within seconds`);
      setPassword('');
      setConfirmPw('');
      onChanged();
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setBusy(false);
    }
  }

  const lp = m.lastPassword;
  return (
    <div className="space-y-3 rounded-md border p-3">
      <div className="flex items-center justify-between gap-2">
        <h3 className="flex items-center gap-2 text-sm font-medium">
          <ShieldCheck className="h-4 w-4" /> Managed administrator
        </h3>
        <label className="flex items-center gap-2 text-xs text-muted-foreground">
          Protect (keep enabled, profile can&apos;t be deleted)
          <Switch checked={m.adminProtect} disabled={busy || !account} onCheckedChange={toggleProtect} />
        </label>
      </div>
      <select
        className="h-9 w-full rounded-md border bg-background px-3 text-sm"
        value={account}
        onChange={(e) => setAccount(e.target.value)}
      >
        {admins.length === 0 && <option value="">No administrator accounts reported yet</option>}
        {admins.map((a) => (
          <option key={a.sid} value={a.name}>
            {a.name}
            {a.isBuiltinAdmin ? ' (built-in Administrator)' : ''}
            {!a.enabled ? ' — disabled' : ''}
          </option>
        ))}
      </select>
      {m.adminProtect && m.adminStatus && (
        <p className={`text-xs ${m.adminStatus.startsWith('ok') ? 'text-emerald-600' : 'text-amber-600'}`}>
          {m.adminStatus}
        </p>
      )}
      <div className="grid gap-2 sm:grid-cols-[1fr_1fr_auto]">
        <Input
          type="password"
          autoComplete="new-password"
          placeholder="New password"
          value={password}
          onChange={(e) => setPassword(e.target.value)}
        />
        <Input
          type="password"
          autoComplete="new-password"
          placeholder="Confirm password"
          value={confirmPw}
          onChange={(e) => setConfirmPw(e.target.value)}
        />
        <Button size="sm" onClick={savePassword} disabled={busy || !account || !password}>
          <KeyRound className="mr-2 h-4 w-4" /> Set password
        </Button>
      </div>
      {lp && (
        <p
          className={`text-xs ${
            lp.status === 'applied' ? 'text-emerald-600' : lp.status === 'failed' ? 'text-red-600' : 'text-muted-foreground'
          }`}
        >
          Last password change for &quot;{lp.user}&quot;:{' '}
          {lp.status === 'applied' ? 'applied' : lp.status === 'failed' ? `failed — ${lp.error}` : 'waiting for the PC'} ·{' '}
          {formatDateTime(lp.updatedAt)}
        </p>
      )}
    </div>
  );
}
