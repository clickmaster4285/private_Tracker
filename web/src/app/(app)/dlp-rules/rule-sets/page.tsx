'use client';

import { useCallback, useEffect, useMemo, useState } from 'react';
import { Layers, Loader2, Pencil, Plus, Save, Trash2, X } from 'lucide-react';
import { toast } from 'sonner';
import { Button } from '@/components/ui/button';
import { Badge } from '@/components/ui/badge';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { Input } from '@/components/ui/input';
import { Switch } from '@/components/ui/switch';
import { Textarea } from '@/components/ui/textarea';
import {
  ApiError,
  ruleSetsApi,
  type RuleSet,
  type RuleSetApp,
  type RuleSetAssignments,
  type RuleSetInput,
} from '@/lib/api';

const SWITCH_INFO: Record<string, { label: string; hint: string; group: 'Blocking' | 'Monitoring' }> = {
  networkLockdown: { label: 'Internet block', hint: 'Only the allowed websites below can be reached', group: 'Blocking' },
  appBlock: { label: 'App blocking', hint: 'Only the allowed apps below can run', group: 'Blocking' },
  usbBlock: { label: 'USB storage block', hint: 'Block USB drives', group: 'Blocking' },
  portBlock: { label: 'Port / device control', hint: 'Apply Ports Control rules', group: 'Blocking' },
  downloadBlock: { label: 'Block file downloads', hint: 'No downloads in Chrome / Edge / Brave', group: 'Blocking' },
  uploadBlock: { label: 'Block file uploads', hint: 'No "Choose file" in Chrome / Edge / Brave', group: 'Blocking' },
  deleteBlock: { label: 'Delete block', hint: 'Stop deleting files on drives', group: 'Blocking' },
  startupBlock: { label: 'Startup apps block', hint: 'Stop apps adding themselves to startup', group: 'Blocking' },
  singleSession: { label: 'Single Windows session', hint: 'Sign out other users on the PC', group: 'Blocking' },
  faceVerify: { label: 'Face lock', hint: 'Unlock the PC with the face check', group: 'Blocking' },
  screenGuard: { label: 'ScreenGuard', hint: 'Lock the screen when a phone camera is pointed at it', group: 'Blocking' },
  cameraGate: { label: 'Camera gate', hint: 'Require attendance-camera presence', group: 'Blocking' },
  logonHours: { label: 'Logon hours', hint: 'Only allow sign-in during the shift', group: 'Blocking' },
  loginReboot: { label: 'Reboot after login', hint: 'Restart once after the first login', group: 'Blocking' },
  policyGate: { label: 'Policy gate', hint: 'Hold the desktop until blocking is verified', group: 'Blocking' },
  screenshots: { label: 'Screenshots', hint: 'Take periodic screenshots', group: 'Monitoring' },
  webcam: { label: 'Webcam snapshots', hint: 'Capture webcam images', group: 'Monitoring' },
  liveStream: { label: 'Live stream', hint: 'Allow live screen viewing', group: 'Monitoring' },
  antivirus: { label: 'Antivirus guard', hint: 'Keep Defender on and healthy', group: 'Monitoring' },
};

function errMsg(e: unknown) {
  return e instanceof ApiError ? e.message : e instanceof Error ? e.message : 'Request failed';
}

function appsToText(apps: RuleSetApp[]) {
  return apps
    .map((a) => (a.path ? a.path : [a.publisher, a.product].filter(Boolean).join(' | ')))
    .join('\n');
}

function textToApps(text: string): RuleSetApp[] {
  return text
    .split('\n')
    .map((l) => l.trim())
    .filter(Boolean)
    .map((l) => {
      if (l.includes('|')) {
        const [publisher, product] = l.split('|').map((x) => x.trim());
        return { path: '', publisher, product: product ?? '', sha256: '' };
      }
      return { path: l, publisher: '', product: '', sha256: '' };
    });
}

interface Draft {
  id: number | null;
  name: string;
  description: string;
  switches: Record<string, boolean>;
  hosts: string;
  apps: string;
}

export default function RuleSetsPage() {
  const [tab, setTab] = useState<'sets' | 'assign'>('sets');
  const [sets, setSets] = useState<RuleSet[]>([]);
  const [keys, setKeys] = useState<string[]>([]);
  const [assign, setAssign] = useState<RuleSetAssignments>({ employees: [], machines: [] });
  const [loading, setLoading] = useState(true);
  const [draft, setDraft] = useState<Draft | null>(null);
  const [saving, setSaving] = useState(false);
  const [filter, setFilter] = useState('');

  const load = useCallback(async () => {
    try {
      const [s, a] = await Promise.all([ruleSetsApi.list(), ruleSetsApi.assignments()]);
      setSets(s.ruleSets);
      setKeys(s.switchKeys);
      setAssign(a);
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    load();
  }, [load]);

  function newDraft() {
    setDraft({ id: null, name: '', description: '', switches: {}, hosts: '', apps: '' });
  }

  function editDraft(s: RuleSet) {
    setDraft({
      id: s.id,
      name: s.name,
      description: s.description,
      switches: { ...s.switches },
      hosts: s.allowHosts.join('\n'),
      apps: appsToText(s.allowApps),
    });
  }

  async function save() {
    if (!draft) return;
    const body: RuleSetInput = {
      name: draft.name.trim(),
      description: draft.description.trim(),
      switches: draft.switches,
      allowHosts: draft.hosts.split('\n').map((h) => h.trim()).filter(Boolean),
      allowApps: textToApps(draft.apps),
    };
    if (!body.name) {
      toast.error('Give the rule set a name');
      return;
    }
    setSaving(true);
    try {
      if (draft.id == null) await ruleSetsApi.create(body);
      else await ruleSetsApi.update(draft.id, body);
      toast.success('Saved — PCs using this set update within a few minutes');
      setDraft(null);
      await load();
    } catch (e) {
      toast.error(errMsg(e));
    } finally {
      setSaving(false);
    }
  }

  async function remove(s: RuleSet) {
    if (!confirm(`Delete "${s.name}"? Its ${s.employeeCount} employee(s) and ${s.machineCount} PC(s) go back to no rules.`)) return;
    try {
      await ruleSetsApi.remove(s.id);
      toast.success('Deleted');
      await load();
    } catch (e) {
      toast.error(errMsg(e));
    }
  }

  async function setEmployee(employeeId: string, value: string) {
    const id = value ? Number(value) : null;
    try {
      await ruleSetsApi.assignEmployee(employeeId, id);
      setAssign((a) => ({
        ...a,
        employees: a.employees.map((e) => (e.employeeId === employeeId ? { ...e, ruleSetId: id } : e)),
      }));
      toast.success('Rule set updated');
    } catch (e) {
      toast.error(errMsg(e));
    }
  }

  async function setMachine(machineId: string, value: string) {
    const id = value ? Number(value) : null;
    try {
      await ruleSetsApi.assignMachine(machineId, id);
      setAssign((a) => ({
        ...a,
        machines: a.machines.map((m) => (m.id === machineId ? { ...m, ruleSetId: id } : m)),
      }));
      toast.success('Rule set updated');
    } catch (e) {
      toast.error(errMsg(e));
    }
  }

  const employees = useMemo(() => {
    const f = filter.trim().toLowerCase();
    return f
      ? assign.employees.filter(
          (e) => e.name.toLowerCase().includes(f) || e.employeeId.toLowerCase().includes(f),
        )
      : assign.employees;
  }, [assign.employees, filter]);

  const setOptions = (
    <>
      <option value="">No rules (nothing blocked)</option>
      {sets.map((s) => (
        <option key={s.id} value={s.id}>
          {s.name}
        </option>
      ))}
    </>
  );

  const onCount = (s: RuleSet) => Object.values(s.switches).filter(Boolean).length;

  return (
    <div className="space-y-6 p-6">
      <div className="flex items-start justify-between gap-4">
        <div className="flex items-center gap-3">
          <div className="rounded-lg bg-primary/10 p-2">
            <Layers className="h-6 w-6 text-primary" />
          </div>
          <div>
            <h1 className="text-2xl font-semibold">Rule Sets</h1>
            <p className="text-sm text-muted-foreground">
              Fleet-wide switches (Block USB, Block downloads, etc.) live under <b>Settings → Runtime
              Policies</b> and apply to everyone. <b>Rule sets</b> are <i>additional</i>, targeted blocks on
              top of those: build a set and attach it to specific employees or PCs. On a PC the signed-in
              employee&apos;s set wins; if they have none, the PC&apos;s set applies. &quot;No rule sets&quot;
              does not mean nothing is blocked — it means no <i>extra</i> per-employee/PC rules beyond Runtime
              Policies.
            </p>
          </div>
        </div>
        {tab === 'sets' && !draft && (
          <Button onClick={newDraft}>
            <Plus className="mr-2 h-4 w-4" /> New rule set
          </Button>
        )}
      </div>

      <div className="flex gap-2 border-b">
        {(['sets', 'assign'] as const).map((t) => (
          <button
            key={t}
            onClick={() => setTab(t)}
            className={`-mb-px border-b-2 px-4 py-2 text-sm font-medium ${
              tab === t ? 'border-primary text-primary' : 'border-transparent text-muted-foreground'
            }`}
          >
            {t === 'sets' ? 'Rule sets' : 'Assign to employees & PCs'}
          </button>
        ))}
      </div>

      {loading ? (
        <div className="flex min-h-[300px] items-center justify-center">
          <Loader2 className="h-8 w-8 animate-spin text-primary" />
        </div>
      ) : tab === 'sets' ? (
        draft ? (
          <Card>
            <CardHeader>
              <CardTitle>{draft.id == null ? 'New rule set' : `Edit: ${draft.name}`}</CardTitle>
            </CardHeader>
            <CardContent className="space-y-6">
              <div className="grid gap-4 md:grid-cols-2">
                <div className="space-y-1">
                  <label className="text-sm font-medium">Name</label>
                  <Input
                    value={draft.name}
                    placeholder="e.g. Accounts team"
                    onChange={(e) => setDraft({ ...draft, name: e.target.value })}
                  />
                </div>
                <div className="space-y-1">
                  <label className="text-sm font-medium">Description</label>
                  <Input
                    value={draft.description}
                    placeholder="Optional"
                    onChange={(e) => setDraft({ ...draft, description: e.target.value })}
                  />
                </div>
              </div>

              {(['Blocking', 'Monitoring'] as const).map((group) => (
                <div key={group}>
                  <h3 className="mb-2 text-sm font-semibold">{group}</h3>
                  <div className="grid gap-2 md:grid-cols-2">
                    {keys
                      .filter((k) => (SWITCH_INFO[k]?.group ?? 'Blocking') === group)
                      .map((k) => (
                        <label
                          key={k}
                          className="flex cursor-pointer items-center justify-between gap-3 rounded-md border px-3 py-2"
                        >
                          <span>
                            <span className="block text-sm font-medium">{SWITCH_INFO[k]?.label ?? k}</span>
                            <span className="block text-xs text-muted-foreground">{SWITCH_INFO[k]?.hint}</span>
                          </span>
                          <Switch
                            checked={!!draft.switches[k]}
                            onCheckedChange={(v) =>
                              setDraft({ ...draft, switches: { ...draft.switches, [k]: v } })
                            }
                          />
                        </label>
                      ))}
                  </div>
                </div>
              ))}

              <div className="grid gap-4 md:grid-cols-2">
                <div className="space-y-1">
                  <label className="text-sm font-medium">Allowed websites (used by Internet lockdown)</label>
                  <Textarea
                    rows={8}
                    value={draft.hosts}
                    placeholder={'one per line, e.g.\nmail.google.com\nportal.company.com'}
                    onChange={(e) => setDraft({ ...draft, hosts: e.target.value })}
                  />
                </div>
                <div className="space-y-1">
                  <label className="text-sm font-medium">Allowed apps (used by App blocking)</label>
                  <Textarea
                    rows={8}
                    value={draft.apps}
                    placeholder={
                      'one per line — a full path, or Publisher | Product\nC:\\Program Files\\Microsoft Office\\root\\Office16\\EXCEL.EXE\nMicrosoft Corporation | Microsoft Teams'
                    }
                    onChange={(e) => setDraft({ ...draft, apps: e.target.value })}
                  />
                </div>
              </div>

              <div className="flex justify-end gap-2">
                <Button variant="outline" onClick={() => setDraft(null)} disabled={saving}>
                  <X className="mr-2 h-4 w-4" /> Cancel
                </Button>
                <Button onClick={save} disabled={saving}>
                  {saving ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <Save className="mr-2 h-4 w-4" />}
                  Save
                </Button>
              </div>
            </CardContent>
          </Card>
        ) : sets.length === 0 ? (
          <Card>
            <CardContent className="py-12 text-center text-sm text-muted-foreground">
              No rule sets yet — employees and PCs still follow the fleet-wide Runtime Policies; they just have
              no <i>extra</i> targeted rules. Click <b>New rule set</b> to add some.
            </CardContent>
          </Card>
        ) : (
          <div className="grid gap-4 lg:grid-cols-2">
            {sets.map((s) => (
              <Card key={s.id}>
                <CardHeader className="pb-2">
                  <div className="flex items-start justify-between gap-2">
                    <div>
                      <CardTitle className="text-lg">{s.name}</CardTitle>
                      {s.description && <p className="text-sm text-muted-foreground">{s.description}</p>}
                    </div>
                    <div className="flex gap-1">
                      <Button variant="ghost" size="icon" title="Edit" onClick={() => editDraft(s)}>
                        <Pencil className="h-4 w-4" />
                      </Button>
                      <Button variant="ghost" size="icon" title="Delete" onClick={() => remove(s)}>
                        <Trash2 className="h-4 w-4" />
                      </Button>
                    </div>
                  </div>
                </CardHeader>
                <CardContent className="space-y-3 text-sm">
                  <div className="flex flex-wrap gap-1">
                    {onCount(s) === 0 ? (
                      <span className="text-muted-foreground">All switches off</span>
                    ) : (
                      Object.entries(s.switches)
                        .filter(([, v]) => v)
                        .map(([k]) => (
                          <Badge key={k} variant="secondary">
                            {SWITCH_INFO[k]?.label ?? k}
                          </Badge>
                        ))
                    )}
                  </div>
                  <div className="text-muted-foreground">
                    {s.allowHosts.length} allowed website(s) · {s.allowApps.length} allowed app(s)
                  </div>
                  <div className="text-muted-foreground">
                    Used by {s.employeeCount} employee(s) and {s.machineCount} PC(s)
                  </div>
                </CardContent>
              </Card>
            ))}
          </div>
        )
      ) : (
        <div className="grid gap-6 xl:grid-cols-2">
          <Card>
            <CardHeader className="pb-3">
              <CardTitle className="text-lg">Employees</CardTitle>
              <Input placeholder="Search employees…" value={filter} onChange={(e) => setFilter(e.target.value)} />
            </CardHeader>
            <CardContent>
              <ul className="max-h-[600px] divide-y overflow-y-auto rounded-md border">
                {employees.map((e) => (
                  <li key={e.employeeId} className="flex items-center justify-between gap-3 px-3 py-2 text-sm">
                    <div className="min-w-0">
                      <div className="font-medium">{e.name}</div>
                      <div className="text-xs text-muted-foreground">
                        {e.employeeId}
                        {e.department ? ` · ${e.department}` : ''}
                      </div>
                    </div>
                    <select
                      className="h-9 w-56 rounded-md border bg-background px-2 text-sm"
                      value={e.ruleSetId ?? ''}
                      onChange={(ev) => setEmployee(e.employeeId, ev.target.value)}
                    >
                      {setOptions}
                    </select>
                  </li>
                ))}
                {employees.length === 0 && (
                  <li className="px-3 py-6 text-center text-sm text-muted-foreground">No employees</li>
                )}
              </ul>
            </CardContent>
          </Card>
          <Card>
            <CardHeader className="pb-3">
              <CardTitle className="text-lg">PCs</CardTitle>
              <p className="text-xs text-muted-foreground">
                Used when the signed-in employee has no rule set of their own.
              </p>
            </CardHeader>
            <CardContent>
              <ul className="max-h-[600px] divide-y overflow-y-auto rounded-md border">
                {assign.machines.map((m) => (
                  <li key={m.id} className="flex items-center justify-between gap-3 px-3 py-2 text-sm">
                    <div className="min-w-0">
                      <div className="font-medium">{m.hostname || m.id}</div>
                      <div className="font-mono text-xs text-muted-foreground">{m.ipAddresses || '—'}</div>
                    </div>
                    <select
                      className="h-9 w-56 rounded-md border bg-background px-2 text-sm"
                      value={m.ruleSetId ?? ''}
                      onChange={(ev) => setMachine(m.id, ev.target.value)}
                    >
                      {setOptions}
                    </select>
                  </li>
                ))}
                {assign.machines.length === 0 && (
                  <li className="px-3 py-6 text-center text-sm text-muted-foreground">
                    No PCs registered yet (see Device Specs → PCs &amp; Windows Accounts)
                  </li>
                )}
              </ul>
            </CardContent>
          </Card>
        </div>
      )}
    </div>
  );
}
