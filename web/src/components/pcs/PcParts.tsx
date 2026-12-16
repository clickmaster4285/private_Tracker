'use client';

import { useEffect, useMemo, useState } from 'react';
import { Camera, KeyRound, Layers, MapPin, RefreshCw, ScanFace, ShieldCheck, UserMinus, UserPlus, Wifi, WifiOff } from 'lucide-react';
import { toast } from 'sonner';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { Input } from '@/components/ui/input';
import { Switch } from '@/components/ui/switch';
import {
  ApiError,
  machinesApi,
  ruleSetsApi,
  type Employee,
  type Machine,
  type MachineAssignmentStatus,
  type RuleSet,
} from '@/lib/api';
import { formatDateTime } from '@/lib/format';
import { RestrictionsBadge, RestrictionsButton, RestrictionsPendingHint } from '@/components/pcs/Restrictions';
import { GateOtpButton } from '@/components/pcs/GateOtp';

export const STATUS_LABEL: Record<MachineAssignmentStatus, string> = {
  pending: 'Waiting for PC',
  created: 'Account ready',
  failed: 'Failed',
  removing: 'Removing',
};

export const STATUS_CLASS: Record<MachineAssignmentStatus, string> = {
  pending: 'bg-amber-500/15 text-amber-700 dark:text-amber-300 border-amber-500/30',
  created: 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-300 border-emerald-500/30',
  failed: 'bg-red-500/15 text-red-700 dark:text-red-300 border-red-500/30',
  removing: 'bg-slate-500/15 text-slate-700 dark:text-slate-300 border-slate-500/30',
};

export function errMsg(e: unknown) {
  return e instanceof ApiError ? e.message : e instanceof Error ? e.message : 'Request failed';
}

export function OnlineBadge({ online, updating }: { online: boolean; updating?: boolean }) {
  if (updating) {
    return (
      <Badge variant="outline" className="gap-1 border-amber-500/40 text-amber-600">
        <RefreshCw className="h-3 w-3 animate-spin" /> Updating…
      </Badge>
    );
  }
  return online ? (
    <Badge variant="outline" className="gap-1 border-emerald-500/30 text-emerald-600">
      <Wifi className="h-3 w-3" /> Online
    </Badge>
  ) : (
    <Badge variant="outline" className="gap-1 text-muted-foreground">
      <WifiOff className="h-3 w-3" /> Offline
    </Badge>
  );
}

export function LiveBadge({ live }: { live: boolean }) {
  return (
    <Badge
      variant="outline"
      className={live ? 'border-emerald-500/30 text-emerald-600' : 'text-muted-foreground'}
      title={live ? 'Changes appear instantly (WebSocket)' : 'Reconnecting… (refreshing every 30 s)'}
    >
      <span className={`mr-1.5 inline-block h-2 w-2 rounded-full ${live ? 'bg-emerald-500' : 'bg-slate-400'}`} />
      {live ? 'Live' : 'Connecting'}
    </Badge>
  );
}

function Section({ title, icon, children, action }: { title: string; icon?: React.ReactNode; children: React.ReactNode; action?: React.ReactNode }) {
  return (
    <Card>
      <CardHeader className="pb-3">
        <div className="flex items-center justify-between gap-2">
          <CardTitle className="flex items-center gap-2 text-base">
            {icon}
            {title}
          </CardTitle>
          {action}
        </div>
      </CardHeader>
      <CardContent>{children}</CardContent>
    </Card>
  );
}

// ─── Overview + hardware ──────────────────────────────────────────────────────

export function OverviewSection({ machine: m }: { machine: Machine }) {
  const hw = m.hardware ?? {};
  const rows: [string, React.ReactNode][] = [
    ['IP address', <span key="ip" className="font-mono">{m.ipAddresses.length ? m.ipAddresses.join(', ') : '—'}</span>],
    ['MAC address', <span key="mac" className="font-mono">{m.macAddress || '—'}</span>],
    ['Windows', hw.os || m.osName || '—'],
    ['Computer', [hw.manufacturer, hw.model].filter(Boolean).join(' ') || '—'],
    ['Serial number', <span key="sn" className="font-mono">{hw.serial || '—'}</span>],
    ['CPU', hw.cpu ? `${hw.cpu}${hw.cores ? ` · ${hw.cores} cores` : ''}` : '—'],
    ['Memory', hw.ramMb ? `${(hw.ramMb / 1024).toFixed(1)} GB` : '—'],
    ['Disk', hw.diskGb ? `${hw.diskGb} GB (${hw.diskFreeGb ?? 0} GB free)` : '—'],
    ['Windows activation', hw.windowsLicenseStatus === undefined ? '—'
      : hw.windowsLicenseStatus === 1 ? <span key="act" className="font-medium text-emerald-600">Activated</span>
      : [2, 3, 6].includes(hw.windowsLicenseStatus) ? <span key="act" className="font-medium text-amber-600">Activated (grace period)</span>
      : <span key="act" className="font-medium text-red-600">Not activated</span>],
    ['Product key', <span key="pk" className="font-mono text-xs">{hw.productKey || (hw.productKeyPartial ? `•••••-•••••-•••••-•••••-${hw.productKeyPartial}` : '—')}</span>],
    ['Alpha version', m.clientVersion || '—'],
    ['Registered', formatDateTime(m.registeredAt)],
    ['Last seen', formatDateTime(m.lastSeenAt)],
  ];
  return (
    <Section title="Overview">
      <dl className="grid grid-cols-[130px_1fr] gap-x-3 gap-y-1.5 text-sm">
        {rows.map(([k, v]) => (
          <div key={k} className="contents">
            <dt className="text-muted-foreground">{k}</dt>
            <dd>{v}</dd>
          </div>
        ))}
      </dl>
    </Section>
  );
}

// ─── Status on the PC ─────────────────────────────────────────────────────────

/** "Desktop wallpaper" row: what the PC reported in pcStatus.wallpaper (PC 0.0.20+). */
function wallpaperStatus(w: NonNullable<Machine['pcStatus']>['wallpaper']): { text: string; warn?: boolean; muted?: boolean } {
  if (!w) return { text: '— (needs tracker 0.0.20)', muted: true };
  const accounts = w.accounts ? ` (${w.accounts} accounts)` : '';
  switch (w.state) {
    case 'applied':
      return { text: `applied${accounts}` };
    case 'downloading':
      return { text: 'downloading…' };
    case 'applying':
      return { text: `applying…${accounts}` };
    case 'removing':
      return { text: 'removing…' };
    case 'failed':
      return { text: w.error ? `failed — ${w.error}` : 'failed', warn: true };
    case 'disabled_local':
      return { text: 'turned off on this PC', muted: true };
    case 'off':
      return { text: 'off', muted: true };
    default:
      return { text: '—', muted: true };
  }
}

export function PcStatusSection({ machine: m }: { machine: Machine }) {
  const s = m.pcStatus ?? {};
  if (!m.online) {
    return (
      <Section title="Status on the PC">
        <p className="text-sm text-amber-700 dark:text-amber-300">
          The Alpha service on this PC is not reporting. Check the PC is on and connected, and that the
          &quot;Alpha AI Tracker DLP&quot; service is running.
        </p>
      </Section>
    );
  }
  const trackers = s.trackers ?? [];
  const wallpaper = wallpaperStatus(s.wallpaper);
  const employeeAtScreen = !!s.userAtScreenIsEmployee;
  const trackerAtScreen = trackers.some((t) => t.endsWith('(at screen)'));
  let hint = '';
  if (s.updateInProgress) hint = 'An update is being installed — the tracker restarts when it finishes.';
  else if (employeeAtScreen && !trackerAtScreen)
    hint = 'An employee is at the screen but their tracker is not running yet — it starts within ~10 s.';
  return (
    <Section title="Status on the PC">
      <dl className="grid grid-cols-[160px_1fr] gap-x-3 gap-y-1.5 text-sm">
        <dt className="text-muted-foreground">At the screen</dt>
        <dd>
          {s.userAtScreen ? (
            <>
              {s.userAtScreen}{' '}
              <span className="text-xs text-muted-foreground">
                ({employeeAtScreen ? 'employee' : 'not an employee account'})
              </span>
            </>
          ) : (
            <span className="text-muted-foreground">nobody signed in</span>
          )}
        </dd>
        {s.restrictionsPaused !== undefined && (
          <>
            <dt className="text-muted-foreground">Restrictions</dt>
            <dd className={s.restrictionsPaused === 'tracking_stopped' ? 'font-medium text-amber-600' : ''}>
              {s.restrictionsPaused === 'tracking_stopped'
                ? 'Off — removed for the employee at the screen'
                : s.restrictionsPaused === 'admin_console'
                  ? 'Off — a Windows administrator is at the screen'
                  : s.restrictionsPaused
                    ? 'Off'
                    : 'On'}
            </dd>
          </>
        )}
        <dt className="text-muted-foreground">Tracker running for</dt>
        <dd>{trackers.length ? trackers.join(', ') : <span className="text-muted-foreground">not running</span>}</dd>
        <dt className="text-muted-foreground">Last automatic sign-in</dt>
        <dd>{s.lastAutoLogin || <span className="text-muted-foreground">none yet</span>}</dd>
        <dt className="text-muted-foreground">Face presence lock</dt>
        <dd className={s.awayLock?.startsWith('LOCKED') || s.awayLock?.startsWith('DIFFERENT') ? 'font-medium text-amber-600' : ''}>
          {s.awayLock || <span className="text-muted-foreground">—</span>}
        </dd>
        <dt className="text-muted-foreground">Desktop wallpaper</dt>
        <dd className={wallpaper.warn ? 'font-medium text-amber-600' : wallpaper.muted ? 'text-muted-foreground' : ''}>
          {wallpaper.text}
        </dd>
      </dl>
      {hint && <p className="mt-2 text-xs text-amber-600">{hint}</p>}
    </Section>
  );
}

// ─── Windows accounts ─────────────────────────────────────────────────────────

export function AccountsSection({ machine: m }: { machine: Machine }) {
  const accounts = m.localAccounts ?? [];
  return (
    <Section title="Windows accounts on this PC">
      {accounts.length === 0 ? (
        <p className="text-sm text-muted-foreground">Not reported yet.</p>
      ) : (
        <table className="w-full text-sm">
          <thead>
            <tr className="border-b text-left text-xs text-muted-foreground">
              <th className="py-1.5 font-medium">Account</th>
              <th className="py-1.5 font-medium">Profile folder</th>
              <th className="py-1.5 font-medium">Last used</th>
              <th className="py-1.5 text-right font-medium">Type</th>
            </tr>
          </thead>
          <tbody className="divide-y">
            {accounts.map((a) => {
              const protectedAdmin =
                m.adminProtect && m.adminAccount.toLowerCase() === a.name.toLowerCase();
              return (
                <tr key={a.sid} className={a.enabled ? '' : 'text-muted-foreground'}>
                  <td className="py-1.5 font-medium">{a.name}</td>
                  <td className="py-1.5 font-mono text-xs">{a.profilePath || '—'}</td>
                  <td className="py-1.5 text-xs">{a.lastUse ? formatDateTime(a.lastUse) : '—'}</td>
                  <td className="py-1.5">
                    <span className="flex justify-end gap-1">
                      {a.isAdmin && <Badge variant="secondary">Admin</Badge>}
                      {a.alphaManaged && <Badge variant="outline">Employee</Badge>}
                      {protectedAdmin && (
                        <Badge variant="outline" className="border-emerald-500/30 text-emerald-600">
                          Protected
                        </Badge>
                      )}
                      {!a.enabled && <Badge variant="outline">Disabled</Badge>}
                    </span>
                  </td>
                </tr>
              );
            })}
          </tbody>
        </table>
      )}
    </Section>
  );
}

// ─── Employees on this PC ─────────────────────────────────────────────────────

export function EmployeesSection({
  machine: m,
  employees,
  onChanged,
}: {
  machine: Machine;
  employees: Employee[];
  onChanged: () => void;
}) {
  const [pick, setPick] = useState('');
  const [busy, setBusy] = useState<string | null>(null);
  const assignedIds = new Set(m.assignments.map((a) => a.employeeId));
  const options = useMemo(
    () => [...employees].filter((e) => !assignedIds.has(e.employeeId)).sort((a, b) => a.name.localeCompare(b.name)),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [employees, m.assignments],
  );

  async function assign() {
    if (!pick) return;
    setBusy('assign');
    try {
      const r = await machinesApi.assign(m.id, pick);
      toast.success(r.windowsUser ? `Assigned — Windows user "${r.windowsUser}"` : 'Assigned');
      setPick('');
      onChanged();
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setBusy(null);
    }
  }

  async function unassign(employeeId: string, name: string) {
    if (!confirm(`Remove ${name} from ${m.hostname}? Their Windows account is disabled (files are kept) and they are signed out.`))
      return;
    setBusy(employeeId);
    try {
      await machinesApi.unassign(m.id, employeeId);
      toast.success('Removed');
      onChanged();
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setBusy(null);
    }
  }

  return (
    <Section title="Employees on this PC" icon={<UserPlus className="h-4 w-4" />}>
      {m.assignments.length === 0 ? (
        <p className="mb-3 text-sm text-muted-foreground">Nobody assigned yet.</p>
      ) : (
        <ul className="mb-3 divide-y rounded-md border">
          {m.assignments.map((a) => (
            <li key={a.employeeId} className="flex flex-wrap items-center justify-between gap-3 px-3 py-2 text-sm">
              <div className="min-w-0">
                <div className="font-medium">
                  {a.employeeName || a.employeeId}{' '}
                  <span className="text-xs text-muted-foreground">({a.employeeId})</span>
                  <RestrictionsBadge assignment={a} className="ml-2 align-middle" />
                </div>
                <div className="text-xs text-muted-foreground">
                  Windows user: <span className="font-mono">{a.windowsUser}</span>
                </div>
                <RestrictionsPendingHint machine={m} assignment={a} />
                {a.status === 'failed' && a.lastError && <div className="mt-1 text-xs text-red-600">{a.lastError}</div>}
              </div>
              <div className="ml-auto flex shrink-0 items-center gap-2">
                <GateOtpButton machine={m} assignment={a} />
                <RestrictionsButton machine={m} assignment={a} onChanged={onChanged} />
                <Badge variant="outline" className={STATUS_CLASS[a.status]}>
                  {STATUS_LABEL[a.status] ?? a.status}
                </Badge>
                {a.status !== 'removing' && (
                  <Button
                    variant="ghost"
                    size="icon"
                    title="Remove from this PC"
                    disabled={busy === a.employeeId}
                    onClick={() => unassign(a.employeeId, a.employeeName || a.employeeId)}
                  >
                    <UserMinus className="h-4 w-4" />
                  </Button>
                )}
              </div>
            </li>
          ))}
        </ul>
      )}
      <div className="flex gap-2">
        <select
          className="h-9 flex-1 rounded-md border bg-background px-3 text-sm"
          value={pick}
          onChange={(e) => setPick(e.target.value)}
        >
          <option value="">Choose an employee…</option>
          {options.map((e) => (
            <option key={e.employeeId} value={e.employeeId}>
              {e.name} ({e.employeeId})
            </option>
          ))}
        </select>
        <Button size="sm" onClick={assign} disabled={!pick || busy === 'assign'}>
          <UserPlus className="mr-2 h-4 w-4" /> Assign
        </Button>
      </div>
    </Section>
  );
}

// ─── Managed administrator ────────────────────────────────────────────────────

export function AdminSection({ machine: m, onChanged }: { machine: Machine; onChanged: () => void }) {
  // Windows' built-in "Administrator" is hidden and disabled by default — never offer it
  // unless it is already switched on (or already the managed account).
  const admins = (m.localAccounts ?? []).filter(
    (a) =>
      a.isAdmin &&
      !a.alphaManaged &&
      (!a.isBuiltinAdmin || a.enabled || a.name.toLowerCase() === m.adminAccount.toLowerCase()),
  );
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
    <Section
      title="Managed administrator"
      icon={<ShieldCheck className="h-4 w-4" />}
      action={
        <label className="flex items-center gap-2 text-xs text-muted-foreground">
          Protect
          <Switch checked={m.adminProtect} disabled={busy || !account} onCheckedChange={toggleProtect} />
        </label>
      }
    >
      <p className="mb-3 text-xs text-muted-foreground">
        Protected: the PC keeps this account enabled and an administrator, and its profile can&apos;t be deleted.
      </p>
      <select
        className="mb-2 h-9 w-full rounded-md border bg-background px-3 text-sm"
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
        <p className={`mb-3 text-xs ${m.adminStatus.startsWith('ok') ? 'text-emerald-600' : 'text-amber-600'}`}>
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
          className={`mt-2 text-xs ${
            lp.status === 'applied' ? 'text-emerald-600' : lp.status === 'failed' ? 'text-red-600' : 'text-muted-foreground'
          }`}
        >
          Last password change for &quot;{lp.user}&quot;:{' '}
          {lp.status === 'applied' ? 'applied' : lp.status === 'failed' ? `failed — ${lp.error}` : 'waiting for the PC'} ·{' '}
          {formatDateTime(lp.updatedAt)}
        </p>
      )}
    </Section>
  );
}

// ─── Rule set for this PC ─────────────────────────────────────────────────────

export function RuleSetSection({ machine: m }: { machine: Machine }) {
  const [sets, setSets] = useState<RuleSet[]>([]);
  const [current, setCurrent] = useState<number | null>(null);
  const [loaded, setLoaded] = useState(false);

  useEffect(() => {
    Promise.all([ruleSetsApi.list(), ruleSetsApi.assignments()])
      .then(([s, a]) => {
        setSets(s.ruleSets);
        setCurrent(a.machines.find((x) => x.id === m.id)?.ruleSetId ?? null);
      })
      .catch(() => {})
      .finally(() => setLoaded(true));
  }, [m.id]);

  async function change(value: string) {
    const id = value ? Number(value) : null;
    try {
      await ruleSetsApi.assignMachine(m.id, id);
      setCurrent(id);
      toast.success('Rule set updated');
    } catch (e) {
      toast.error(errMsg(e));
    }
  }

  return (
    <Section title="Rule set for this PC" icon={<Layers className="h-4 w-4" />}>
      <p className="mb-3 text-xs text-muted-foreground">
        Used when the signed-in employee has no rule set of their own. No rule set = nothing blocked.
      </p>
      <select
        className="h-9 w-full rounded-md border bg-background px-3 text-sm"
        value={current ?? ''}
        disabled={!loaded}
        onChange={(e) => change(e.target.value)}
      >
        <option value="">No rules (nothing blocked)</option>
        {sets.map((s) => (
          <option key={s.id} value={s.id}>
            {s.name}
          </option>
        ))}
      </select>
    </Section>
  );
}

// ─── Face Gate ────────────────────────────────────────────────────────────────

/** Seat / room / floor: how a guard knows the PC. Used in alerts instead of the computer name. */
export function PcPlaceSection({ machine: m, onChanged }: { machine: Machine; onChanged: () => void }) {
  const [seat, setSeat] = useState(m.seat ?? '');
  const [room, setRoom] = useState(m.room ?? '');
  const [floor, setFloor] = useState(m.floor ?? '');
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (busy) return;
    setSeat(m.seat ?? '');
    setRoom(m.room ?? '');
    setFloor(m.floor ?? '');
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [m.seat, m.room, m.floor]);

  const changed = seat.trim() !== (m.seat ?? '') || room.trim() !== (m.room ?? '') || floor.trim() !== (m.floor ?? '');

  async function save() {
    setBusy(true);
    try {
      await machinesApi.setSettings(m.id, { seat: seat.trim(), room: room.trim(), floor: floor.trim() });
      toast.success('Seat saved');
      onChanged();
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setBusy(false);
    }
  }

  return (
    <Section title="Seat" icon={<MapPin className="h-4 w-4" />}>
      <p className="mb-3 text-xs text-muted-foreground">
        Where this PC stands. Alerts then say &quot;Seat 12, Room 702, Floor 7&quot; with the officer&apos;s name instead of
        only the computer name, and PCs of one room that drop together are reported as one alert.
      </p>
      <div className="flex flex-wrap items-end gap-3">
        {(
          [
            ['Seat', seat, setSeat, 'e.g. 12'],
            ['Room', room, setRoom, 'e.g. 702'],
            ['Floor', floor, setFloor, 'e.g. 7'],
          ] as const
        ).map(([label, value, set, hint]) => (
          <label key={label} className="text-sm">
            <span className="mb-1 block text-xs text-muted-foreground">{label}</span>
            <Input value={value} maxLength={40} placeholder={hint} onChange={(e) => set(e.target.value)} className="w-32" />
          </label>
        ))}
        <Button onClick={save} disabled={busy || !changed}>
          Save
        </Button>
      </div>
    </Section>
  );
}

export function PcSettingsSection({ machine: m, onChanged }: { machine: Machine; onChanged: () => void }) {
  const [seconds, setSeconds] = useState(String(m.awayLockSec ?? 0));
  const [busy, setBusy] = useState(false);

  // Follow live updates (another admin / WebSocket refresh) unless the field is being edited.
  useEffect(() => {
    if (!busy) setSeconds(String(m.awayLockSec ?? 0));
  }, [m.awayLockSec, busy]);

  async function save(settings: { awayLockSec?: number; webcamAlwaysOn?: boolean }, done: string) {
    setBusy(true);
    try {
      await machinesApi.setSettings(m.id, settings);
      toast.success(done);
      onChanged();
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setBusy(false);
    }
  }

  function saveAwayLock() {
    const n = Number(seconds);
    if (!Number.isInteger(n) || n < 0 || (n > 0 && n < 5) || n > 3600) {
      toast.error('Enter 0 (off) or a number of seconds from 5 to 3600');
      return;
    }
    save({ awayLockSec: n }, n === 0 ? 'Face presence lock turned off' : `Face presence lock: locks ${n} s after the employee leaves`);
  }

  const changed = seconds !== String(m.awayLockSec ?? 0);

  return (
    <Section title="Camera & face presence lock" icon={<Camera className="h-4 w-4" />}>
      <div className="space-y-5">
        <div>
          <p className="text-sm font-medium">Face presence lock</p>
          <p className="mb-2 text-xs text-muted-foreground">
            The camera checks the signed-in employee&apos;s face every second. Employee gone for this long → the
            screen locks; their face unlocks it again. A different person at the camera locks it in about 6 seconds.
            Only the face counts — typing or using the mouse does not keep it open. Apps stay open. 0 = off.
          </p>
          <div className="flex items-center gap-2">
            <Input
              type="number"
              min={0}
              max={3600}
              className="w-28"
              value={seconds}
              disabled={busy}
              onChange={(e) => setSeconds(e.target.value)}
              onKeyDown={(e) => e.key === 'Enter' && changed && saveAwayLock()}
            />
            <span className="text-sm text-muted-foreground">seconds</span>
            <Button size="sm" disabled={busy || !changed} onClick={saveAwayLock}>
              Save
            </Button>
          </div>
          <p className="mt-2 text-xs text-muted-foreground">
            Now: <b>{m.awayLockSec > 0 ? `locks ${m.awayLockSec} s after the employee leaves` : 'off'}</b>
            {m.awayLockSec > 0 && !m.faceGate && ' (needs face lock on, and the employee’s face enrolled)'}
          </p>
        </div>

        <div className="flex items-start justify-between gap-4">
          <div>
            <p className="text-sm font-medium">Webcam 24/7</p>
            <p className="text-xs text-muted-foreground">
              On: the webcam runs whenever an employee is signed in. Off: only during the employee&apos;s shift.
              (Webcam monitoring itself is switched in Settings → Tracking.)
            </p>
          </div>
          <Switch
            checked={m.webcamAlwaysOn}
            disabled={busy}
            onCheckedChange={(v) => save({ webcamAlwaysOn: v }, v ? 'Webcam runs 24/7' : 'Webcam only during the shift')}
          />
        </div>
      </div>
    </Section>
  );
}

export function FaceGateSection({ machine: m, onChanged }: { machine: Machine; onChanged: () => void }) {
  const [busy, setBusy] = useState(false);
  const ready = m.assignments.filter((a) => a.status === 'created').length;

  async function toggle(enabled: boolean) {
    const msg = enabled
      ? `Turn on Face Gate for ${m.hostname}?\n\nThe PC will no longer show the list of users. It signs into a camera screen, and only the face of an employee assigned to this PC opens their profile.\n\nAdministrator access: Ctrl + Shift + F12 on the camera screen.`
      : `Turn off Face Gate for ${m.hostname}? The normal Windows sign-in screen comes back.`;
    if (!confirm(msg)) return;
    setBusy(true);
    try {
      await machinesApi.setFaceGate(m.id, enabled);
      toast.success(enabled ? 'Face Gate turned on — the PC switches within seconds' : 'Face Gate turned off');
      onChanged();
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setBusy(false);
    }
  }

  return (
    <Section
      title="Face Gate"
      icon={<ScanFace className="h-4 w-4" />}
      action={<Switch checked={m.faceGate} disabled={busy} onCheckedChange={toggle} />}
    >
      <p className="text-sm text-muted-foreground">
        The PC opens straight to a camera screen. The face of an employee assigned to this PC opens{' '}
        <b>that employee&apos;s</b> Windows profile — nobody picks an account and no password is needed.
        Employee accounts stay locked unless their face was recognised.
      </p>
      <ul className="mt-3 space-y-1 text-xs text-muted-foreground">
        <li>
          • Employees who can open this PC: <b>{ready}</b> (each needs an enrolled face — faces sync from CIIS)
        </li>
        <li>• Administrator: press <b>Ctrl + Shift + F12</b> on the camera screen for the normal sign-in.</li>
        <li>• On by default: every new PC (or a PC added again after “Forget PC”) starts with Face Gate on.</li>
      </ul>
      {m.faceGate && (
        <p className="mt-3 text-sm">
          Status:{' '}
          <span className="font-medium">
            {m.online ? m.pcStatus?.faceGate || 'switching on…' : 'PC offline'}
          </span>
        </p>
      )}
    </Section>
  );
}
