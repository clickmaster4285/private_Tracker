'use client';

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import Link from 'next/link';
import {
  Search, Loader2, CheckCircle2, XCircle, Clock, Settings2, Download, Power, Ban, Trash2, Pencil,
  MonitorDown, ServerCog, AlertTriangle, PlayCircle, Zap, HardDrive, KeyRound, Upload, Network, FileSpreadsheet,
  ChevronDown, ChevronRight, Monitor, MoreHorizontal, Package, Unplug,
} from 'lucide-react';
import {
  DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuSeparator, DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { Skeleton } from '@/components/ui/skeleton';
import { toast } from 'sonner';
import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle,
} from '@/components/ui/dialog';
import { Switch } from '@/components/ui/switch';
import {
  osDeployApi, ApiError,
  type OsDeployOverview, type OsDeployPc,
} from '@/lib/api';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { formatDateTime, formatRelative } from '@/lib/format';
import {
  MAC_RE, readSheetRows, rowsToPlan, downloadTemplate, type PlanRow,
} from '@/components/os-deployment/sheet';
import { statusOf, TONE } from '@/components/os-deployment/status';

const PER_PAGE = 50;

const CHIPS = [
  { key: '', label: 'All new' },
  { key: 'waiting', label: 'Waiting' },
  { key: 'planned', label: 'Planned' },
  { key: 'installing', label: 'Installing' },
  { key: 'failed', label: 'Failed' },
  { key: 'ignored', label: 'Ignored' },
];

function errMsg(e: unknown) {
  if (e instanceof ApiError) return e.message;
  return e instanceof Error ? e.message : 'Something went wrong';
}

/** An IPv4 as one number for ascending sort (10.60.10.9 before 10.60.10.18); blanks sort last. */
function ipNum(ip: string): number {
  const p = (ip || '').trim().split('.');
  if (p.length !== 4) return Number.POSITIVE_INFINITY;
  let n = 0;
  for (const part of p) {
    const v = Number(part);
    if (!Number.isInteger(v) || v < 0 || v > 255) return Number.POSITIVE_INFINITY;
    n = n * 256 + v;
  }
  return n;
}

// ─── Settings ────────────────────────────────────────────────────────────────

function SettingsDialog({ open, onOpenChange, overview }: {
  open: boolean; onOpenChange: (v: boolean) => void; overview?: OsDeployOverview;
}) {
  const qc = useQueryClient();
  const s = overview?.settings;
  const [adminUser, setAdminUser] = useState('CAUAdmin');
  const [password, setPassword] = useState('');
  const [password2, setPassword2] = useState('');
  const [prefix, setPrefix] = useState('CAU');
  const [edition, setEdition] = useState('Windows 11 Pro');
  const [productKey, setProductKey] = useState('');
  const [timeZone, setTimeZone] = useState('Pakistan Standard Time');
  const [staticPrefix, setStaticPrefix] = useState('24');
  const [staticGateway, setStaticGateway] = useState('');
  const [staticDns, setStaticDns] = useState('');
  useEffect(() => {
    if (open && s) {
      setAdminUser(s.adminUser); setPrefix(s.computerPrefix); setEdition(s.edition);
      setProductKey(s.productKey); setTimeZone(s.timeZone); setPassword(''); setPassword2('');
      setStaticPrefix(String(s.staticPrefix || 24)); setStaticGateway(s.staticGateway); setStaticDns(s.staticDns);
    }
  }, [open, s]);

  const mismatch = password !== '' && password !== password2;
  const save = useMutation({
    mutationFn: () => osDeployApi.updateSettings({
      adminUser, computerPrefix: prefix, edition, productKey, timeZone,
      staticPrefix: Number(staticPrefix), staticGateway, staticDns,
      ...(password ? { adminPassword: password } : {}),
    }),
    onSuccess: () => { qc.invalidateQueries({ queryKey: ['os-deploy'] }); onOpenChange(false); },
  });

  const field = 'w-full bg-background border border-border rounded-md px-2 py-1.5';
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent className="max-w-xl">
        <DialogHeader>
          <DialogTitle>Windows installation settings</DialogTitle>
          <DialogDescription>
            Used for every PC installed from this page. The disk of an approved PC is erased completely.
          </DialogDescription>
        </DialogHeader>
        <div className="grid grid-cols-2 gap-3 text-sm">
          <label className="space-y-1">
            <span className="text-xs text-muted-foreground">Local admin account</span>
            <input value={adminUser} onChange={(e) => setAdminUser(e.target.value)} className={field} />
          </label>
          <label className="space-y-1">
            <span className="text-xs text-muted-foreground">Computer name prefix (e.g. CAU → CAU-3C4D5E)</span>
            <input value={prefix} onChange={(e) => setPrefix(e.target.value.toUpperCase())} maxLength={8} className={field} />
          </label>
          <label className="space-y-1">
            <span className="text-xs text-muted-foreground">
              Admin password {s?.hasPassword ? '(set — leave empty to keep)' : '(required)'}
            </span>
            <input type="password" value={password} onChange={(e) => setPassword(e.target.value)} className={field} autoComplete="new-password" />
          </label>
          <label className="space-y-1">
            <span className="text-xs text-muted-foreground">Confirm password</span>
            <input type="password" value={password2} onChange={(e) => setPassword2(e.target.value)} className={field} autoComplete="new-password" />
          </label>
          <label className="space-y-1">
            <span className="text-xs text-muted-foreground">Windows edition (name inside the ISO)</span>
            <input value={edition} onChange={(e) => setEdition(e.target.value)} list="os-editions" className={field} />
            <datalist id="os-editions">
              <option value="Windows 11 Pro" /><option value="Windows 10 Pro" />
              <option value="Windows 11 Enterprise" /><option value="Windows 11 Education" />
            </datalist>
          </label>
          <label className="space-y-1">
            <span className="text-xs text-muted-foreground">Time zone (Windows name)</span>
            <input value={timeZone} onChange={(e) => setTimeZone(e.target.value)} className={field} />
          </label>
          <label className="space-y-1 col-span-2">
            <span className="text-xs text-muted-foreground">
              Fallback product key (optional). Each PC normally gets its own key from <b>Product keys</b>; this one is
              used only when that list has no free key. Empty = Microsoft&apos;s generic key for the edition.
            </span>
            <input value={productKey} onChange={(e) => setProductKey(e.target.value.toUpperCase())} placeholder="XXXXX-XXXXX-XXXXX-XXXXX-XXXXX" className={field} />
          </label>
          <div className="col-span-2 pt-2 border-t border-border text-xs text-muted-foreground">
            <b className="text-foreground">Static IP network</b>: used for PCs you give a static IP (Edit on a PC).
            The PC installs with a temporary address and switches to its static IP at the very end.
          </div>
          <label className="space-y-1">
            <span className="text-xs text-muted-foreground">Subnet prefix (24 = 255.255.255.0)</span>
            <input type="number" min={8} max={30} value={staticPrefix} onChange={(e) => setStaticPrefix(e.target.value)} className={field} />
          </label>
          <label className="space-y-1">
            <span className="text-xs text-muted-foreground">Gateway (empty = none)</span>
            <input value={staticGateway} onChange={(e) => setStaticGateway(e.target.value.trim())} placeholder="e.g. 192.168.50.1" className={field} />
          </label>
          <label className="space-y-1 col-span-2">
            <span className="text-xs text-muted-foreground">DNS servers, comma-separated (empty = none)</span>
            <input value={staticDns} onChange={(e) => setStaticDns(e.target.value)} placeholder="e.g. 192.168.50.1, 8.8.8.8" className={field} />
          </label>
        </div>
        {mismatch && <p className="text-xs text-destructive">The passwords do not match.</p>}
        {save.isError && <p className="text-xs text-destructive">{errMsg(save.error)}</p>}
        <DialogFooter>
          <button type="button" onClick={() => onOpenChange(false)} className="px-3 py-2 rounded-lg border border-border text-sm">Cancel</button>
          <button type="button" disabled={mismatch || save.isPending || (!s?.hasPassword && password.length < 8)}
            onClick={() => save.mutate()}
            className="px-3 py-2 rounded-lg bg-primary text-primary-foreground text-sm disabled:opacity-50">
            {save.isPending ? 'Saving…' : 'Save'}
          </button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

// ─── Import a PC list (Excel / CSV) ──────────────────────────────────────────

function ImportPcsDialog({ open, onOpenChange }: { open: boolean; onOpenChange: (v: boolean) => void }) {
  const qc = useQueryClient();
  const [plan, setPlan] = useState<PlanRow[]>([]);
  const [fileName, setFileName] = useState('');
  const [readErr, setReadErr] = useState('');
  useEffect(() => { if (open) { setPlan([]); setFileName(''); setReadErr(''); run.reset(); } }, [open]); // eslint-disable-line react-hooks/exhaustive-deps
  const run = useMutation({
    mutationFn: () => osDeployApi.importPcs(plan),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['os-deploy'] }),
  });
  const onFile = async (f: File | undefined) => {
    if (!f) return;
    setReadErr(''); run.reset();
    try {
      const rows = await readSheetRows(f);
      const p = rowsToPlan(rows);
      setFileName(f.name);
      setPlan(p);
      if (p.length === 0) setReadErr('No PC rows found. Use the template: MAC address, Computer name, Static IP, Product key.');
    } catch {
      setReadErr('Could not read that file. Save it as .xlsx or .csv and try again.');
    }
  };
  const errByRow = new Map((run.data?.results ?? []).filter((r) => !r.ok).map((r) => [r.row, r.error ?? '']));
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent className="max-w-4xl">
        <DialogHeader>
          <DialogTitle>Import PC list from Excel</DialogTitle>
          <DialogDescription>
            One row per PC: <b>MAC address</b> (required), <b>Computer name</b>, <b>Static IP</b>, <b>Product key</b>.
            PCs that have not started from the network yet are added as <i>planned</i> and get these settings
            when they do. Nothing is installed until you click Install.
          </DialogDescription>
        </DialogHeader>
        <div className="flex items-center gap-2 flex-wrap text-sm">
          <label className="inline-flex items-center gap-1 px-3 py-1.5 rounded-lg bg-primary text-primary-foreground cursor-pointer">
            <Upload className="w-3.5 h-3.5" /> Choose Excel / CSV file
            <input type="file" accept=".xlsx,.xls,.ods,.csv" className="hidden"
              onChange={(e) => { onFile(e.target.files?.[0]); e.target.value = ''; }} />
          </label>
          <button type="button" onClick={downloadTemplate}
            className="inline-flex items-center gap-1 px-3 py-1.5 rounded-lg border border-border bg-card">
            <FileSpreadsheet className="w-3.5 h-3.5" /> Download template
          </button>
          {fileName && <span className="text-xs text-muted-foreground">{fileName}: {plan.length} PC row(s)</span>}
        </div>
        {readErr && <p className="text-xs text-destructive">{readErr}</p>}
        {run.data && (
          <p className={`text-sm ${run.data.failed ? 'text-warning' : 'text-success'}`}>
            {run.data.ok} PC(s) saved ({run.data.added} new){run.data.failed ? `, ${run.data.failed} row(s) need fixing (see below)` : ''}.
          </p>
        )}
        {run.isError && <p className="text-xs text-destructive">{errMsg(run.error)}</p>}
        {plan.length > 0 && (
          <div className="max-h-[360px] overflow-y-auto border border-border rounded-lg">
            <table className="w-full text-xs">
              <thead className="sticky top-0 bg-card">
                <tr className="border-b border-border text-left text-muted-foreground">
                  <th className="px-2 py-1.5">#</th><th className="px-2 py-1.5">MAC address</th><th className="px-2 py-1.5">Computer name</th>
                  <th className="px-2 py-1.5">Static IP</th><th className="px-2 py-1.5">Product key</th><th className="px-2 py-1.5">Result</th>
                </tr>
              </thead>
              <tbody>
                {plan.map((r, i) => {
                  const err = errByRow.get(i + 1);
                  return (
                    <tr key={i} className="border-b border-border last:border-0">
                      <td className="px-2 py-1 text-muted-foreground">{i + 1}</td>
                      <td className={`px-2 py-1 font-mono ${MAC_RE.test(r.mac) ? '' : 'text-destructive'}`}>{r.mac || 'missing'}</td>
                      <td className="px-2 py-1">{r.hostname || <span className="text-muted-foreground">automatic</span>}</td>
                      <td className="px-2 py-1 font-mono">{r.staticIp || <span className="text-muted-foreground font-sans">DHCP</span>}</td>
                      <td className="px-2 py-1 font-mono">{r.productKey ? `*****-…-${r.productKey.slice(-5)}` : <span className="text-muted-foreground font-sans">from list</span>}</td>
                      <td className={`px-2 py-1 ${err ? 'text-destructive' : run.data ? 'text-success' : 'text-muted-foreground'}`}>
                        {err ?? (run.data ? 'Saved' : '—')}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )}
        <DialogFooter>
          <button type="button" onClick={() => onOpenChange(false)} className="px-3 py-2 rounded-lg border border-border text-sm">Close</button>
          <button type="button" disabled={plan.length === 0 || run.isPending} onClick={() => run.mutate()}
            className="px-3 py-2 rounded-lg bg-primary text-primary-foreground text-sm disabled:opacity-50">
            {run.isPending ? 'Importing…' : `Import ${plan.length} PC(s)`}
          </button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

// ─── Edit one PC: name, static IP, product key ───────────────────────────────

function toastReleaseResult(r: { released: number; queued: number; savedOnly: number }) {
  if (r.released === 0) {
    toast.message('No static IPs to release');
    return;
  }
  toast.success(`Released ${r.released} static IP(s)`, {
    description: r.queued > 0
      ? `${r.queued} PC(s) will switch to DHCP within seconds. ${r.savedOnly > 0 ? `${r.savedOnly} saved for next install.` : ''}`.trim()
      : 'Saved — tracker not registered yet, or PC not installed; DHCP is applied at the next install / when the tracker comes online.',
  });
}

function EditPcDialog({ pc, onClose, staticNetwork }: {
  pc: OsDeployPc | null; onClose: () => void; staticNetwork?: string;
}) {
  const qc = useQueryClient();
  const [name, setName] = useState('');
  const [ip, setIp] = useState('');
  const [keyId, setKeyId] = useState(0);
  const keys = useQuery({ queryKey: ['os-deploy', 'keys'], queryFn: osDeployApi.keys, enabled: !!pc });
  useEffect(() => {
    if (pc) { setName(pc.hostname); setIp(pc.staticIp); setKeyId(pc.keyId); }
  }, [pc]);
  const save = useMutation({
    mutationFn: () => osDeployApi.updatePc(pc!.id, {
      hostname: name.trim().toUpperCase(),
      staticIp: ip.trim(),
      ...(pc!.keyUsed ? {} : { keyId }),
    }),
    onSuccess: (r) => {
      if (r.applied === 'queued') {
        toast.success('Queued on the PC', {
          description: 'The tracker will apply the name and/or static IP within seconds. A rename reboots the PC after ~45 s.',
        });
      } else if (r.applied === 'saved_only') {
        toast.success('Saved for next install', {
          description: r.detail || 'Tracker not registered yet — values are used at install time only.',
        });
      } else {
        toast.success('Saved');
      }
      qc.invalidateQueries({ queryKey: ['os-deploy'] });
      onClose();
    },
    onError: (e) => toast.error(errMsg(e)),
  });
  const release = useMutation({
    mutationFn: () => osDeployApi.releaseStaticIp({ ids: [pc!.id] }),
    onSuccess: (r) => {
      toastReleaseResult(r);
      setIp('');
      qc.invalidateQueries({ queryKey: ['os-deploy'] });
    },
    onError: (e) => toast.error(errMsg(e)),
  });
  const choices = (keys.data?.data ?? []).filter((k) => !k.usedAt && (!k.pcId || k.pcId === pc?.id));
  const field = 'w-full bg-background border border-border rounded-md px-2 py-1.5';
  const installed = !!pc && (pc.status === 'installed' || pc.status === 'windows_ready' || !!pc.trackerVersion);
  const hasStatic = !!(ip.trim() || pc?.staticIp);
  return (
    <Dialog open={!!pc} onOpenChange={(v) => !v && onClose()}>
      <DialogContent className="max-w-lg">
        <DialogHeader>
          <DialogTitle>Edit PC {pc?.mac}</DialogTitle>
          <DialogDescription>
            {installed
              ? 'On an installed PC with the tracker online, name and static IP are pushed within seconds (a rename reboots after ~45 s). Clear the IP or click Release to switch the PC back to DHCP.'
              : 'Applied when Windows is installed on this PC. Clear the static IP (or Release) to use DHCP at install.'}
          </DialogDescription>
        </DialogHeader>
        <div className="space-y-3 text-sm">
          <label className="space-y-1 block">
            <span className="text-xs text-muted-foreground">Computer name (empty = automatic {pc?.computerName}; with special characters such as ( ) at most 15)</span>
            <input value={name} onChange={(e) => setName(e.target.value.toUpperCase())} maxLength={63} className={field} />
          </label>
          <label className="space-y-1 block">
            <span className="text-xs text-muted-foreground">
              Static IP (empty = DHCP){staticNetwork ? ` · network ${staticNetwork}` : ''}
            </span>
            <div className="flex gap-2">
              <input value={ip} onChange={(e) => setIp(e.target.value.trim())} placeholder="e.g. 192.168.50.21" className={field} />
              <button type="button" disabled={!hasStatic || release.isPending || save.isPending}
                onClick={() => {
                  if (!window.confirm(`Release static IP on ${pc?.computerName || pc?.mac}? The PC will use DHCP.`)) return;
                  release.mutate();
                }}
                className="inline-flex items-center gap-1.5 shrink-0 px-3 py-1.5 rounded-md border border-border text-xs hover:bg-muted/40 disabled:opacity-50"
                title="Clear static IP and restore DHCP on the PC">
                <Unplug className="w-3.5 h-3.5" /> {release.isPending ? '…' : 'Release'}
              </button>
            </div>
            <p className="text-[11px] text-muted-foreground mt-1">
              To assign again later: type an IP here and Save, or use Edit on the PC row.
            </p>
          </label>
          <label className="space-y-1 block">
            <span className="text-xs text-muted-foreground">Product key</span>
            {pc?.keyUsed ? (
              <div className="font-mono text-xs px-2 py-1.5 border border-border rounded-md bg-muted/30">
                {pc.keyMasked} <span className="font-sans text-muted-foreground">(given to Windows Setup; cannot change)</span>
              </div>
            ) : (
              <select value={keyId} onChange={(e) => setKeyId(Number(e.target.value))} className={field}>
                <option value={0}>Automatic: next free key from the list ({keys.data?.free ?? 0} free)</option>
                {choices.map((k) => (
                  <option key={k.id} value={k.id}>{k.key}{k.label ? ` · ${k.label}` : ''}{k.pcId ? ' (this PC)' : ''}</option>
                ))}
              </select>
            )}
          </label>
        </div>
        {(save.isError || release.isError) && (
          <p className="text-xs text-destructive">{errMsg(save.error || release.error)}</p>
        )}
        <DialogFooter>
          <button type="button" onClick={onClose} className="px-3 py-2 rounded-lg border border-border text-sm">Cancel</button>
          <button type="button" disabled={save.isPending || release.isPending} onClick={() => save.mutate()}
            className="px-3 py-2 rounded-lg bg-primary text-primary-foreground text-sm disabled:opacity-50">
            {save.isPending ? 'Saving…' : 'Save'}
          </button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

// ─── Auto-install ────────────────────────────────────────────────────────────

function AutoInstallCard({ overview, onChanged }: { overview?: OsDeployOverview; onChanged: () => void }) {
  const [hours, setHours] = useState('-1');
  const until = overview?.settings.autoInstallUntil ? new Date(overview.settings.autoInstallUntil) : null;
  const active = !!until && until.getTime() > Date.now();
  const always = active && until!.getFullYear() >= 9000;
  const save = useMutation({
    mutationFn: (h: number) => osDeployApi.updateSettings({ autoInstallHours: h }),
    onSuccess: (_, h) => {
      toast.success(h === 0 ? 'Automatic install switched off' : h === -1 ? 'Automatic install is always on' : `Automatic install on for ${h} hour(s)`);
      onChanged();
    },
    onError: (e) => toast.error(errMsg(e)),
  });
  const steps = ['Approve', 'Windows', 'Product key', 'Name & static IP', 'Tracker', 'Drivers'];
  return (
    <div className={`rounded-xl border p-5 shadow-card ${active ? 'border-primary/30 bg-primary/5' : 'border-border bg-card'}`}>
      <div className="flex items-start justify-between gap-4 flex-wrap">
        <div className="flex items-start gap-3">
          <div className={`w-9 h-9 rounded-lg flex items-center justify-center shrink-0 ${active ? 'bg-primary text-primary-foreground' : 'bg-muted text-muted-foreground'}`}>
            <Zap className="w-4 h-4" />
          </div>
          <div>
            <div className="text-sm font-semibold text-foreground flex items-center gap-2 flex-wrap">
              Fully automatic install
              {active ? (
                <span className="px-2 py-0.5 rounded-full bg-success/10 text-success text-xs font-medium">
                  {always ? 'On, always' : `On until ${until!.toLocaleString()}`}
                </span>
              ) : (
                <span className="px-2 py-0.5 rounded-full bg-muted text-muted-foreground text-xs font-medium">Off: each PC needs a click</span>
              )}
            </div>
            <p className="text-xs text-muted-foreground mt-1 max-w-2xl">
              Every new PC with an <b>empty disk</b> that starts from the network is installed with no click. A PC whose
              disk already has data is never erased automatically: it waits for you to click Install.
            </p>
            <div className="flex items-center gap-1 flex-wrap mt-2">
              {steps.map((s, i) => (
                <span key={s} className="inline-flex items-center gap-1 text-[11px]">
                  <span className={`px-2 py-0.5 rounded-md ${active || i > 0 ? 'bg-card border border-border text-foreground' : 'bg-warning/10 text-warning border border-warning/20'}`}>
                    {s}{i === 0 && !active ? ' (manual)' : ''}
                  </span>
                  {i < steps.length - 1 && <ChevronRight className="w-3 h-3 text-muted-foreground" />}
                </span>
              ))}
            </div>
          </div>
        </div>
        <div className="flex items-center gap-2">
          {active ? (
            <>
              {!always && (
                <button type="button" disabled={save.isPending} onClick={() => save.mutate(-1)}
                  className="px-3 py-2 rounded-lg bg-primary text-primary-foreground text-sm font-medium disabled:opacity-50">Keep always on</button>
              )}
              <button type="button" disabled={save.isPending} onClick={() => save.mutate(0)}
                className="px-3 py-2 rounded-lg border border-border bg-card text-sm hover:bg-muted/40">Turn off</button>
            </>
          ) : (
            <>
              <select value={hours} onChange={(e) => setHours(e.target.value)}
                className="bg-background border border-input rounded-lg px-2 py-2 text-sm">
                <option value="-1">Always</option>
                {[1, 2, 4, 8, 12, 24].map((h) => <option key={h} value={h}>For {h} hour{h > 1 ? 's' : ''}</option>)}
              </select>
              <button type="button" disabled={save.isPending || !overview?.settings.enabled}
                onClick={() => save.mutate(Number(hours))}
                className="px-3 py-2 rounded-lg bg-primary text-primary-foreground text-sm font-medium disabled:opacity-50">Turn on</button>
            </>
          )}
        </div>
      </div>
    </div>
  );
}

// ─── Install confirmation ────────────────────────────────────────────────────

function InstallDialog({ target, onClose, onDone }: {
  target: { ids?: number[]; allWaiting?: boolean; count: number } | null;
  onClose: () => void; onDone: () => void;
}) {
  const [typed, setTyped] = useState('');
  useEffect(() => { setTyped(''); }, [target]);
  const run = useMutation({
    mutationFn: () => osDeployApi.install({ ids: target?.ids, allWaiting: target?.allWaiting }),
    onSuccess: () => { onDone(); onClose(); },
  });
  return (
    <Dialog open={!!target} onOpenChange={(v) => !v && onClose()}>
      <DialogContent className="max-w-md">
        <DialogHeader>
          <DialogTitle>Install Windows on {target?.count} PC{target?.count === 1 ? '' : 's'}?</DialogTitle>
          <DialogDescription>
            The whole disk of {target?.count === 1 ? 'this PC' : 'these PCs'} will be erased, then Windows and the
            Alpha tracker are installed with no questions. PCs waiting at the boot screen start within about 15 seconds.
          </DialogDescription>
        </DialogHeader>
        <label className="text-sm space-y-1 block">
          <span className="text-xs text-muted-foreground">Type ERASE to confirm</span>
          <input value={typed} onChange={(e) => setTyped(e.target.value)}
            className="w-full bg-background border border-border rounded-md px-2 py-1.5" />
        </label>
        {run.isError && <p className="text-xs text-destructive">{errMsg(run.error)}</p>}
        <DialogFooter>
          <button type="button" onClick={onClose} className="px-3 py-2 rounded-lg border border-border text-sm">Cancel</button>
          <button type="button" disabled={typed !== 'ERASE' || run.isPending} onClick={() => run.mutate()}
            className="px-3 py-2 rounded-lg bg-destructive text-destructive-foreground text-sm disabled:opacity-50">
            {run.isPending ? 'Starting…' : 'Erase & install Windows'}
          </button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

// ─── Page ────────────────────────────────────────────────────────────────────

function OsDeploymentInner() {
  const qc = useQueryClient();
  const [filters, setFilters] = useUrlQueryState(
    { search: {}, status: {}, view: {} },
    { search: '', status: '', view: 'new' },
    { debounceMs: 300 },
  );
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [selected, setSelected] = useState<Set<number>>(new Set());
  const [installTarget, setInstallTarget] = useState<{ ids?: number[]; allWaiting?: boolean; count: number } | null>(null);
  const [importOpen, setImportOpen] = useState(false);
  const [editPc, setEditPc] = useState<OsDeployPc | null>(null);
  const keyCounts = useQuery({ queryKey: ['os-deploy', 'keys'], queryFn: osDeployApi.keys, refetchInterval: 30_000 });

  const overview = useQuery({
    queryKey: ['os-deploy', 'overview'],
    queryFn: osDeployApi.overview,
    refetchInterval: 10_000,
  });

  const installedView = filters.view === 'installed';
  // "New PCs" = everything not installed yet (optionally one sub-state); "Installed PCs" = finished.
  const listStatus = installedView ? 'installed' : filters.status || 'new';

  const query = useInfiniteQuery({
    queryKey: ['os-deploy', 'pcs', filters.search, listStatus],
    queryFn: ({ pageParam }) =>
      osDeployApi.list({ search: filters.search || undefined, status: listStatus, page: pageParam, perPage: PER_PAGE }),
    initialPageParam: 1,
    getNextPageParam: (last) => (last.page < last.totalPages ? last.page + 1 : undefined),
    placeholderData: keepPreviousData,
    refetchInterval: 5_000,
  });

  const sentinelRef = useRef<HTMLDivElement | null>(null);
  useEffect(() => {
    const el = sentinelRef.current;
    if (!el) return;
    const obs = new IntersectionObserver(
      (entries) => {
        if (entries[0]?.isIntersecting && query.hasNextPage && !query.isFetchingNextPage) query.fetchNextPage();
      },
      { rootMargin: '300px' },
    );
    obs.observe(el);
    return () => obs.disconnect();
  }, [query.hasNextPage, query.isFetchingNextPage, query.fetchNextPage]);

  const rows = useMemo(() => {
    const all = query.data?.pages.flatMap((p) => p.data) ?? [];
    // Installed PCs are easiest to scan in IP order; the New-PCs tab keeps its status order.
    if (!installedView) return all;
    return [...all].sort((a, b) => ipNum(a.ip) - ipNum(b.ip) || a.computerName.localeCompare(b.computerName));
  }, [query.data, installedView]);
  const ov = overview.data;
  const counts: Record<string, number | undefined> = ov?.counts ?? {};
  const waitingAll = (counts.waiting ?? 0) + (counts.planned ?? 0);
  const withStaticIp = counts.withStaticIp ?? 0;
  const total = Object.entries(counts)
    .filter(([k]) => k !== 'withStaticIp')
    .reduce<number>((a, [, b]) => a + (b ?? 0), 0);
  const newTotal = total - (counts.installed ?? 0);
  const notReady = (ov?.readiness ?? []).filter((r) => !r.ok && r.key !== 'enabled');
  const refresh = () => qc.invalidateQueries({ queryKey: ['os-deploy'] });

  const toggle = useMutation({
    mutationFn: (enabled: boolean) => osDeployApi.updateSettings({ enabled }),
    onSuccess: refresh,
    onError: (e) => toast.error(errMsg(e)),
  });
  const ignore = useMutation({
    mutationFn: osDeployApi.ignore,
    onSuccess: (r) => { toast.success(`${r.updated} PC(s) ignored`); setSelected(new Set()); refresh(); },
    onError: (e) => toast.error(errMsg(e)),
  });
  const wake = useMutation({
    mutationFn: osDeployApi.wake,
    onSuccess: (r) => toast.success(`Power-on signal sent to ${r.sent} PC(s)`, { description: 'Works only when Wake-on-LAN is on in their BIOS.' }),
    onError: (e) => toast.error(errMsg(e)),
  });
  const remove = useMutation({
    mutationFn: osDeployApi.remove,
    onSuccess: () => { toast.success('PC removed from the list'); refresh(); },
    onError: (e) => toast.error(errMsg(e)),
  });
  const unignore = useMutation({
    mutationFn: osDeployApi.unignore,
    onSuccess: (r) => { toast.success(`${r.updated} PC(s) back in the list`, { description: 'Waiting for approval.' }); refresh(); },
    onError: (e) => toast.error(errMsg(e)),
  });
  const releaseStatic = useMutation({
    mutationFn: (body: { ids?: number[]; all?: boolean }) => osDeployApi.releaseStaticIp(body),
    onSuccess: (r) => { toastReleaseResult(r); setSelected(new Set()); refresh(); },
    onError: (e) => toast.error(errMsg(e)),
  });

  const selIds = [...selected];
  const selWithStatic = rows.filter((r) => selected.has(r.id) && r.staticIp).map((r) => r.id);
  const allChecked = rows.length > 0 && rows.every((r) => selected.has(r.id));
  const readyCount = (ov?.readiness ?? []).filter((r) => r.ok).length;
  const onlineCount = rows.filter((r) => r.trackerOnline).length;

  return (
    <div className="space-y-6 animate-fade-in">
      {/* Header */}
      <div className="flex items-start justify-between gap-4 flex-wrap">
        <div className="flex items-center gap-3">
          <div className="w-10 h-10 rounded-xl bg-primary/10 flex items-center justify-center">
            <MonitorDown className="w-5 h-5 text-primary" />
          </div>
          <div>
            <h1 className="text-2xl font-display font-semibold text-foreground leading-tight">OS Deployment</h1>
            <p className="text-sm text-muted-foreground">Install Windows, drivers and the Alpha tracker on new PCs over the network</p>
          </div>
        </div>
        <div className="flex items-center gap-2 flex-wrap">
          <label className={`flex items-center gap-2 rounded-lg border px-3 py-2 text-sm ${ov?.settings.enabled ? 'border-success/30 bg-success/5' : 'border-border bg-card'}`}>
            <span className="relative flex h-2 w-2">
              {ov?.settings.enabled && <span className="animate-ping absolute inline-flex h-full w-full rounded-full bg-success opacity-60" />}
              <span className={`relative inline-flex rounded-full h-2 w-2 ${ov?.settings.enabled ? 'bg-success' : 'bg-muted-foreground'}`} />
            </span>
            <span className="font-medium">Network boot {ov?.settings.enabled ? 'on' : 'off'}</span>
            <Switch checked={!!ov?.settings.enabled} disabled={toggle.isPending || !ov} onCheckedChange={(v) => toggle.mutate(v)} />
          </label>
          <button type="button" onClick={() => setImportOpen(true)}
            className="inline-flex items-center gap-2 px-3 py-2 rounded-lg border border-border bg-card text-sm hover:bg-muted/40">
            <FileSpreadsheet className="w-4 h-4" /> Import PC list
          </button>
          <Link href="/os-deployment/product-keys"
            className="inline-flex items-center gap-2 px-3 py-2 rounded-lg border border-border bg-card text-sm hover:bg-muted/40">
            <KeyRound className="w-4 h-4" /> Product keys
            {keyCounts.data && <span className="px-1.5 py-0.5 rounded-md bg-success/10 text-success text-[11px] font-medium">{keyCounts.data.free} free</span>}
          </Link>
          <button type="button" onClick={() => setSettingsOpen(true)}
            className="inline-flex items-center gap-2 px-3 py-2 rounded-lg border border-border bg-card text-sm hover:bg-muted/40">
            <Settings2 className="w-4 h-4" /> Settings
          </button>
          <button type="button" disabled={!withStaticIp || releaseStatic.isPending}
            onClick={() => {
              if (!window.confirm(
                `Release all ${withStaticIp} static IP(s)? Those PCs switch to DHCP. You can assign a static IP again later from Edit on each PC.`,
              )) return;
              releaseStatic.mutate({ all: true });
            }}
            className="inline-flex items-center gap-2 px-3 py-2 rounded-lg border border-border bg-card text-sm hover:bg-muted/40 disabled:opacity-50"
            title="Clear every planned/assigned static IP and restore DHCP on installed PCs">
            <Unplug className="w-4 h-4" /> Release all static IPs{withStaticIp > 0 ? ` (${withStaticIp})` : ''}
          </button>
          <button type="button" disabled={!waitingAll} onClick={() => setInstallTarget({ allWaiting: true, count: waitingAll })}
            className="inline-flex items-center gap-2 px-4 py-2 rounded-lg bg-primary text-primary-foreground text-sm font-medium shadow-sm hover:opacity-90 disabled:opacity-50">
            <PlayCircle className="w-4 h-4" /> Install all waiting ({waitingAll})
          </button>
        </div>
      </div>

      {/* Stats */}
      <div className="grid grid-cols-2 md:grid-cols-3 xl:grid-cols-5 gap-4">
        <StatTile title="Waiting for approval" value={counts.waiting} icon={Clock} tone="bg-warning/10 text-warning" loading={overview.isLoading} />
        <StatTile title="Planned" value={counts.planned} icon={FileSpreadsheet} tone="bg-accent text-accent-foreground" loading={overview.isLoading} hint="From your PC list" />
        <StatTile title="Installing" value={counts.installing} icon={Loader2} tone="bg-primary/10 text-primary" loading={overview.isLoading} />
        <StatTile title="Installed" value={counts.installed} icon={CheckCircle2} tone="bg-success/10 text-success" loading={overview.isLoading} />
        <StatTile title="Failed" value={counts.failed} icon={XCircle} tone="bg-destructive/10 text-destructive" loading={overview.isLoading} />
      </div>

      {/* Readiness */}
      <details className="group bg-card rounded-xl border border-border shadow-card" open={notReady.length > 0}>
        <summary className="flex items-center gap-3 px-5 py-4 cursor-pointer list-none">
          <div className={`w-8 h-8 rounded-lg flex items-center justify-center ${notReady.length ? 'bg-warning/10' : 'bg-success/10'}`}>
            <ServerCog className={`w-4 h-4 ${notReady.length ? 'text-warning' : 'text-success'}`} />
          </div>
          <div className="flex-1">
            <div className="text-sm font-semibold text-foreground">Server readiness</div>
            <div className="text-xs text-muted-foreground">
              {overview.isLoading ? 'Checking…' : notReady.length === 0
                ? `All ${readyCount} checks passed, ready to install`
                : `${notReady.length} item${notReady.length === 1 ? '' : 's'} to fix before installing`}
            </div>
          </div>
          <ChevronDown className="w-4 h-4 text-muted-foreground transition-transform group-open:rotate-180" />
        </summary>
        <div className="px-5 pb-5 border-t border-border pt-4">
          <div className="grid md:grid-cols-2 xl:grid-cols-3 gap-3">
            {(ov?.readiness ?? []).map((r) => (
              <div key={r.key} className={`flex items-start gap-2.5 rounded-lg border p-3 ${r.ok ? 'border-border' : 'border-destructive/30 bg-destructive/5'}`}>
                {r.ok ? <CheckCircle2 className="w-4 h-4 text-success mt-0.5 shrink-0" /> : <XCircle className="w-4 h-4 text-destructive mt-0.5 shrink-0" />}
                <div className="min-w-0">
                  <div className="text-sm font-medium text-foreground">{r.label}</div>
                  <div className="text-xs text-muted-foreground break-words">{r.detail}</div>
                </div>
              </div>
            ))}
          </div>
          {overview.isError && <p className="text-sm text-destructive mt-2">{errMsg(overview.error)}</p>}
          <div className="mt-4 rounded-lg bg-muted/40 p-3 text-xs text-muted-foreground">
            <p className="font-medium text-foreground mb-1">Preparing a new PC</p>
            <ol className="list-decimal ml-4 space-y-0.5">
              <li>Connect it with a network cable (Wi-Fi cannot network-boot) and switch it on.</li>
              <li>A PC with an empty disk starts from the network by itself; Secure Boot can stay on.</li>
              <li>If it does not appear, press F12 at power-on and choose Network / IPv4.</li>
              <li>A disk that already has data is never erased automatically: click Install, then restart it.</li>
            </ol>
          </div>
        </div>
      </details>

      <AutoInstallCard overview={ov} onChanged={refresh} />

      {/* PCs */}
      <div className="bg-card rounded-xl border border-border shadow-card">
        <div className="flex items-end gap-6 px-5 border-b border-border">
          {([
            { v: 'new', label: 'New PCs', n: newTotal, icon: MonitorDown },
            { v: 'installed', label: 'Installed PCs', n: counts.installed ?? 0, icon: CheckCircle2 },
          ] as const).map((t) => {
            const on = (filters.view || 'new') === t.v;
            return (
              <button key={t.v} type="button" onClick={() => { setFilters({ view: t.v, status: '' }); setSelected(new Set()); }}
                className={`inline-flex items-center gap-2 py-3.5 text-sm border-b-2 -mb-px transition-colors ${
                  on ? 'border-primary text-foreground font-semibold' : 'border-transparent text-muted-foreground hover:text-foreground'}`}>
                <t.icon className="w-4 h-4" /> {t.label}
                <span className={`px-2 py-0.5 rounded-full text-xs tabular-nums ${on ? 'bg-primary/10 text-primary' : 'bg-muted text-muted-foreground'}`}>{t.n}</span>
              </button>
            );
          })}
        </div>
        <div className="flex items-center justify-between gap-3 flex-wrap p-4 border-b border-border">
          {!installedView ? (
            <div className="inline-flex flex-wrap p-1 rounded-lg bg-muted/60">
              {CHIPS.map((c) => (
                <button key={c.key || 'all'} type="button" onClick={() => setFilters({ status: c.key })}
                  className={`px-3 py-1.5 rounded-md text-sm transition-colors ${
                    filters.status === c.key ? 'bg-card text-foreground shadow-sm font-medium' : 'text-muted-foreground hover:text-foreground'}`}>
                  {c.label}
                  <span className="ml-1.5 text-xs tabular-nums opacity-70">{c.key ? counts[c.key] ?? 0 : newTotal}</span>
                </button>
              ))}
            </div>
          ) : (
            <div className="flex items-center gap-3 flex-wrap text-sm">
              <span className="inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full bg-success/10 text-success font-medium">
                <span className="w-2 h-2 rounded-full bg-success" /> {onlineCount} online
              </span>
              <span className="inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full bg-muted text-muted-foreground font-medium">
                <span className="w-2 h-2 rounded-full bg-muted-foreground/60" /> {rows.length - onlineCount} offline
              </span>
              <span className="text-xs text-muted-foreground">Online = the tracker reported in the last 3 minutes</span>
            </div>
          )}
          <div className="relative">
            <Search className="w-4 h-4 absolute left-3 top-2.5 text-muted-foreground" />
            <input value={filters.search} onChange={(e) => setFilters({ search: e.target.value })}
              placeholder="Search name, MAC, model, IP"
              className="bg-background border border-input rounded-lg pl-9 pr-3 py-2 text-sm w-72 focus:outline-none focus:ring-2 focus:ring-ring" />
          </div>
        </div>

        {selIds.length > 0 && (
          <div className="flex items-center gap-2 flex-wrap px-4 py-2.5 bg-primary/5 border-b border-border text-sm">
            <span className="font-medium text-foreground">{selIds.length} selected</span>
            <button type="button" onClick={() => setInstallTarget({ ids: selIds, count: selIds.length })}
              className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg bg-primary text-primary-foreground text-xs font-medium">
              <Download className="w-3.5 h-3.5" /> Install
            </button>
            <button type="button" onClick={() => wake.mutate(selIds)}
              className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg border border-border bg-card text-xs">
              <Power className="w-3.5 h-3.5" /> Power on
            </button>
            <button type="button" onClick={() => ignore.mutate(selIds)}
              className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg border border-border bg-card text-xs">
              <Ban className="w-3.5 h-3.5" /> Ignore
            </button>
            {selWithStatic.length > 0 && (
              <button type="button" disabled={releaseStatic.isPending}
                onClick={() => {
                  if (!window.confirm(`Release static IP on ${selWithStatic.length} selected PC(s)? They will use DHCP.`)) return;
                  releaseStatic.mutate({ ids: selWithStatic });
                }}
                className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg border border-border bg-card text-xs disabled:opacity-50">
                <Unplug className="w-3.5 h-3.5" /> Release static IP ({selWithStatic.length})
              </button>
            )}
            <button type="button" onClick={() => setSelected(new Set())} className="ml-auto text-xs text-muted-foreground hover:text-foreground">Clear</button>
          </div>
        )}

        {query.isError && <p className="px-4 pt-4 text-sm text-destructive">{errMsg(query.error)}</p>}

        <div className="overflow-x-auto">
          <table className="w-full min-w-[1150px] text-sm">
            <thead>
              <tr className="border-b text-left text-xs text-muted-foreground">
                <th className="w-10 px-4 py-3">
                  <input type="checkbox" checked={allChecked} aria-label="Select all"
                    onChange={(e) => setSelected(e.target.checked ? new Set(rows.map((r) => r.id)) : new Set())} />
                </th>
                {['PC', 'Connection', 'Status', 'Progress', 'Drivers', 'Network & licence', ''].map((h) => (
                  <th key={h} className="px-4 py-3 font-medium">{h}</th>
                ))}
              </tr>
            </thead>
            <tbody className="divide-y">
              {query.isLoading && Array.from({ length: 4 }).map((_, i) => (
                <tr key={i}>
                  {[16, 190, 90, 120, 230, 90, 130, 24].map((w, j) => (
                    <td key={j} className="px-4 py-3"><Skeleton className="h-4" style={{ width: w }} /></td>
                  ))}
                </tr>
              ))}
              {rows.map((p) => {
                const st = statusOf(p);
                const planned = !p.bootSeen && p.status === 'waiting';
                const inFlow = p.status !== 'waiting' && p.status !== 'ignored';
                const stuckBoot = p.status === 'waiting' && p.bootSeen && (p.stage === 'dhcp' || p.stage === 'tftp')
                  && Date.now() - new Date(p.lastSeenAt).getTime() > 90_000;
                return (
                  <tr key={p.id} className={`align-top transition-colors ${selected.has(p.id) ? 'bg-primary/5' : 'hover:bg-muted/40'}`}>
                    <td className="px-4 py-3">
                      <input type="checkbox" checked={selected.has(p.id)} aria-label={`Select ${p.computerName}`} onChange={(e) => {
                        const n = new Set(selected);
                        if (e.target.checked) n.add(p.id); else n.delete(p.id);
                        setSelected(n);
                      }} />
                    </td>
                    <td className="px-4 py-3">
                      <div className="flex items-start gap-3">
                        <div className={`w-9 h-9 rounded-lg flex items-center justify-center shrink-0 ${p.trackerOnline ? 'bg-success/10' : 'bg-muted'}`}>
                          <Monitor className={`w-4 h-4 ${p.trackerOnline ? 'text-success' : 'text-muted-foreground'}`} />
                        </div>
                        <div className="min-w-0">
                          <button type="button" onClick={() => setEditPc(p)} title="Edit name, static IP and product key"
                            className="group/name inline-flex items-center gap-1.5 font-semibold text-foreground hover:text-primary">
                            {p.computerName}
                            <Pencil className="w-3 h-3 opacity-0 group-hover/name:opacity-100 transition-opacity" />
                          </button>
                          <div className="text-xs text-muted-foreground font-mono">{p.mac}</div>
                          <div className="text-xs text-muted-foreground">
                            {[p.manufacturer, p.product].filter(Boolean).join(' ') || 'Model not reported yet'}
                            {p.platform && <span> · {p.platform === 'pcbios' ? 'Legacy BIOS' : 'UEFI'}</span>}
                          </div>
                          {p.diskState && (
                            <div className={`text-[11px] inline-flex items-center gap-1 mt-0.5 ${p.diskState === 'data' ? 'text-warning' : p.diskState === 'none' ? 'text-destructive' : 'text-muted-foreground'}`}>
                              <HardDrive className="w-3 h-3" />
                              {p.diskState === 'empty' ? 'Empty disk' : p.diskState === 'data' ? 'Disk has data' : 'No disk found'}
                              {p.diskBytes > 0 && ` · ${Math.round(p.diskBytes / 1e9)} GB`}
                            </div>
                          )}
                        </div>
                      </div>
                    </td>
                    <td className="px-4 py-3"><ConnectionCell pc={p} /></td>
                    <td className="px-4 py-3">
                      <span className={`inline-flex px-2.5 py-1 rounded-full text-xs font-medium whitespace-nowrap ${planned ? 'bg-accent text-accent-foreground' : st.cls}`}>
                        {planned ? 'Planned' : st.label}
                      </span>
                      {p.autoApproved && p.status !== 'waiting' && <div className="text-[11px] text-muted-foreground mt-1">Started automatically</div>}
                      {p.lastError && <div className="text-[11px] text-destructive mt-1 max-w-[220px] break-words">{p.lastError}</div>}
                      {stuckBoot && (
                        <div className="text-[11px] text-warning mt-1 max-w-[220px]">Asked to boot but did not load the boot menu. Check Secure Boot in its BIOS.</div>
                      )}
                    </td>
                    <td className="px-4 py-3 max-w-[300px]">
                      {p.activity && (
                        <div className={`flex items-start gap-1.5 text-xs font-medium ${TONE[p.activityTone] ?? ''}`}>
                          {p.activityTone === 'active' && <Loader2 className="w-3.5 h-3.5 shrink-0 animate-spin" />}
                          {p.activityTone === 'warn' && <AlertTriangle className="w-3.5 h-3.5 shrink-0" />}
                          {p.activityTone === 'ok' && <CheckCircle2 className="w-3.5 h-3.5 shrink-0" />}
                          <span className="leading-snug">{p.activity}</span>
                        </div>
                      )}
                      {p.percent != null && (
                        <div className="h-1.5 w-full max-w-[220px] rounded-full bg-muted overflow-hidden mt-1.5">
                          <div className="h-full bg-primary transition-all" style={{ width: `${p.percent}%` }} />
                        </div>
                      )}
                      {inFlow && <Steps pc={p} />}
                      {p.trackerLastSeenAt && !p.trackerOnline && (
                        <div className="text-[11px] text-muted-foreground mt-1" title={formatDateTime(p.trackerLastSeenAt)}>
                          Tracker last seen {formatRelative(p.trackerLastSeenAt)}
                        </div>
                      )}
                    </td>
                    <td className="px-4 py-3"><DriversCell pc={p} /></td>
                    <td className="px-4 py-3 text-xs">
                      <div className="flex items-center gap-1.5 text-foreground">
                        <Network className="w-3.5 h-3.5 text-muted-foreground" />
                        {p.staticIp
                          ? <span>Static <span className="font-mono">{p.staticIp}</span></span>
                          : <span>DHCP{p.ip && <span className="text-muted-foreground font-mono"> · {p.ip}</span>}</span>}
                      </div>
                      <div className="flex items-center gap-1.5 mt-1 text-muted-foreground">
                        <KeyRound className="w-3.5 h-3.5" />
                        {p.keyMasked
                          ? <span><span className="font-mono">…{p.keyMasked.slice(-5)}</span>{p.keyUsed && <span className="text-success"> · activated</span>}</span>
                          : <span>Next free key</span>}
                      </div>
                    </td>
                    <td className="px-4 py-3 text-right whitespace-nowrap">
                      {p.status === 'waiting' && (
                        <button type="button" onClick={() => setInstallTarget({ ids: [p.id], count: 1 })}
                          className="inline-flex items-center gap-1 px-2.5 py-1 mr-1 rounded-md bg-primary/10 text-primary text-xs font-medium hover:bg-primary/15">
                          <Download className="w-3.5 h-3.5" /> Install
                        </button>
                      )}
                      <DropdownMenu>
                        <DropdownMenuTrigger asChild>
                          <button type="button" className="p-1.5 rounded-md hover:bg-muted text-muted-foreground" aria-label="PC actions">
                            <MoreHorizontal className="w-4 h-4" />
                          </button>
                        </DropdownMenuTrigger>
                        <DropdownMenuContent align="end" className="w-52">
                          <DropdownMenuItem onSelect={() => setEditPc(p)}>
                            <Pencil className="w-4 h-4 mr-2" /> Edit name, IP and key
                          </DropdownMenuItem>
                          {!!p.staticIp && (
                            <DropdownMenuItem
                              disabled={releaseStatic.isPending}
                              onSelect={() => {
                                if (!window.confirm(`Release static IP ${p.staticIp} on ${p.computerName}? The PC will use DHCP.`)) return;
                                releaseStatic.mutate({ ids: [p.id] });
                              }}>
                              <Unplug className="w-4 h-4 mr-2" /> Release static IP
                            </DropdownMenuItem>
                          )}
                          {p.status !== 'waiting' && (
                            <DropdownMenuItem onSelect={() => setInstallTarget({ ids: [p.id], count: 1 })}>
                              <Download className="w-4 h-4 mr-2" /> Install again
                            </DropdownMenuItem>
                          )}
                          <DropdownMenuItem onSelect={() => wake.mutate([p.id])}>
                            <Power className="w-4 h-4 mr-2" /> Power on (Wake-on-LAN)
                          </DropdownMenuItem>
                          {p.status !== 'ignored' ? (
                            <DropdownMenuItem onSelect={() => ignore.mutate([p.id])}>
                              <Ban className="w-4 h-4 mr-2" /> Ignore
                            </DropdownMenuItem>
                          ) : (
                            <DropdownMenuItem onSelect={() => unignore.mutate({ ids: [p.id] })}>
                              <CheckCircle2 className="w-4 h-4 mr-2" /> Un-ignore
                            </DropdownMenuItem>
                          )}
                          <DropdownMenuSeparator />
                          <DropdownMenuItem className="text-destructive focus:text-destructive"
                            onSelect={() => { if (window.confirm('Remove this PC from the list? It reappears if it network-boots again.')) remove.mutate(p.id); }}>
                            <Trash2 className="w-4 h-4 mr-2" /> Remove from list
                          </DropdownMenuItem>
                        </DropdownMenuContent>
                      </DropdownMenu>
                    </td>
                  </tr>
                );
              })}
              {!query.isLoading && rows.length === 0 && (
                <tr>
                  <td colSpan={8} className="px-4 py-16">
                    <div className="flex flex-col items-center text-center">
                      <div className="w-12 h-12 rounded-full bg-muted flex items-center justify-center mb-3">
                        <MonitorDown className="w-5 h-5 text-muted-foreground" />
                      </div>
                      <p className="text-sm font-medium text-foreground">{filters.status || filters.search ? 'No PCs match' : 'No PCs yet'}</p>
                      <p className="text-sm text-muted-foreground mt-1 max-w-md">
                        {filters.status || filters.search
                          ? 'Try another tab or search term.'
                          : 'Switch network boot on and start a new PC from the network, or import your PC list from Excel.'}
                      </p>
                    </div>
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>
        <div ref={sentinelRef} className="px-4 py-3 border-t border-border text-xs text-muted-foreground flex items-center gap-2">
          {query.isFetchingNextPage && <Loader2 className="w-3.5 h-3.5 animate-spin" />}
          {rows.length > 0 && `Showing ${rows.length} of ${query.data?.pages[0]?.total ?? rows.length} PC${rows.length === 1 ? '' : 's'} · updates live every 5 seconds`}
        </div>
      </div>

      <SettingsDialog open={settingsOpen} onOpenChange={setSettingsOpen} overview={ov} />
      <ImportPcsDialog open={importOpen} onOpenChange={setImportOpen} />
      <EditPcDialog pc={editPc} onClose={() => setEditPc(null)}
        staticNetwork={ov ? `/${ov.settings.staticPrefix}${ov.settings.staticGateway ? `, gateway ${ov.settings.staticGateway}` : ', no gateway'}` : undefined} />
      <InstallDialog target={installTarget} onClose={() => setInstallTarget(null)}
        onDone={() => { setSelected(new Set()); refresh(); }} />
    </div>
  );
}

// ─── Row pieces ──────────────────────────────────────────────────────────────

function StatTile({ title, value, icon: Icon, tone, hint, loading }: {
  title: string; value?: number; icon: typeof Clock; tone: string; hint?: string; loading?: boolean;
}) {
  return (
    <div className="bg-card rounded-xl border border-border p-5 shadow-card hover:shadow-card-hover transition-shadow">
      <div className="flex items-start justify-between">
        <p className="text-sm font-medium text-muted-foreground">{title}</p>
        <div className={`p-2 rounded-lg ${tone}`}><Icon className="w-4 h-4" /></div>
      </div>
      {loading ? <Skeleton className="h-8 w-12 mt-2" /> : (
        <p className="text-3xl font-display font-bold text-foreground mt-1 tabular-nums">{value ?? 0}</p>
      )}
      {hint && <p className="text-xs text-muted-foreground mt-1">{hint}</p>}
    </div>
  );
}

const STEP_NAMES = ['Boot', 'Windows Setup', 'First start', 'Tracker', 'Drivers'];

/** Where the PC is in the install: boot → Windows Setup → first start → tracker → drivers. */
function Steps({ pc }: { pc: OsDeployPc }) {
  const reached = { dhcp: 0, tftp: 0, ipxe: 0, winpe: 1, windows: 2, tracker: 4 }[pc.stage] ?? 0; // steps finished
  const driversDone = pc.driversTotal > 0 && pc.driversDone >= pc.driversTotal;
  const done = driversDone ? 5 : reached;
  const warn = pc.status === 'failed' || pc.activityTone === 'warn';
  return (
    <div className="flex items-center gap-1 mt-2" aria-label="Install steps">
      {STEP_NAMES.map((name, i) => (
        <span key={name} title={name} className={`h-1.5 w-7 rounded-full ${
          i < done ? 'bg-success' : i === done ? (warn ? 'bg-warning' : 'bg-primary animate-pulse') : 'bg-muted'}`} />
      ))}
      <span className="text-[11px] text-muted-foreground ml-1">{done >= 5 ? 'All steps done' : STEP_NAMES[done]}</span>
    </div>
  );
}

/** Online / offline: the tracker's last report for installed PCs, the network-boot contact before that. */
function ConnectionCell({ pc }: { pc: OsDeployPc }) {
  if (pc.trackerVersion) {
    const seen = pc.trackerLastSeenAt;
    return pc.trackerOnline ? (
      <div>
        <span className="inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full bg-success/10 text-success text-xs font-medium">
          <span className="relative flex h-2 w-2">
            <span className="animate-ping absolute inline-flex h-full w-full rounded-full bg-success opacity-60" />
            <span className="relative inline-flex rounded-full h-2 w-2 bg-success" />
          </span>
          Online
        </span>
        <div className="text-[11px] text-muted-foreground mt-1">Tracker v{pc.trackerVersion}</div>
      </div>
    ) : (
      <div>
        <span className="inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full bg-muted text-muted-foreground text-xs font-medium">
          <span className="w-2 h-2 rounded-full bg-muted-foreground/60" /> Offline
        </span>
        {seen && (
          <div className="text-[11px] text-muted-foreground mt-1 whitespace-nowrap" title={formatDateTime(seen)}>
            Last seen {formatRelative(seen)}
          </div>
        )}
      </div>
    );
  }
  if (!pc.bootSeen) {
    return <span className="text-xs text-muted-foreground">Not connected yet</span>;
  }
  const recent = Date.now() - new Date(pc.lastSeenAt).getTime() < 5 * 60_000;
  return (
    <div>
      <span className={`inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full text-xs font-medium ${
        recent ? 'bg-primary/10 text-primary' : 'bg-muted text-muted-foreground'}`}>
        <span className={`w-2 h-2 rounded-full ${recent ? 'bg-primary' : 'bg-muted-foreground/60'}`} />
        {recent ? 'On network' : 'Not seen'}
      </span>
      <div className="text-[11px] text-muted-foreground mt-1 whitespace-nowrap" title={formatDateTime(pc.lastSeenAt)}>
        Last contact {formatRelative(pc.lastSeenAt)}
      </div>
    </div>
  );
}

function DriversCell({ pc }: { pc: OsDeployPc }) {
  if (!pc.driversTotal) {
    const pending = pc.status !== 'ignored' && !pc.trackerVersion;
    return <span className="text-xs text-muted-foreground">{pending ? 'After install' : 'Not via Alpha'}</span>;
  }
  const running = pc.driversDone < pc.driversTotal;
  const failed = pc.driversFailed?.length ?? 0;
  const ok = pc.driversDone - (running ? 0 : failed);
  const pct = Math.round((pc.driversDone / pc.driversTotal) * 100);
  return (
    <div className="min-w-[120px]" title={failed ? `Failed: ${pc.driversFailed.join(', ')}` : undefined}>
      <div className="flex items-center gap-1.5 text-xs font-medium">
        <Package className={`w-3.5 h-3.5 ${running ? 'text-primary' : failed ? 'text-warning' : 'text-success'}`} />
        <span className="tabular-nums text-foreground">{running ? pc.driversDone : ok} / {pc.driversTotal}</span>
        <span className="text-muted-foreground font-normal">{running ? 'installing' : 'installed'}</span>
      </div>
      <div className="h-1.5 w-24 rounded-full bg-muted overflow-hidden mt-1">
        <div className={`h-full transition-all ${running ? 'bg-primary' : failed ? 'bg-warning' : 'bg-success'}`} style={{ width: `${pct}%` }} />
      </div>
      {failed > 0 && <div className="text-[11px] text-warning mt-1">{failed} failed: hover to see which</div>}
    </div>
  );
}

export default function OsDeploymentPage() {
  return (
    <Suspense fallback={<div className="flex justify-center py-16"><Loader2 className="w-6 h-6 animate-spin text-primary" /></div>}>
      <OsDeploymentInner />
    </Suspense>
  );
}
