'use client';

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import {
  Search, Loader2, CheckCircle2, XCircle, Clock, Settings2, Download, Power, Ban, Trash2, Pencil,
  MonitorDown, ServerCog, AlertTriangle, PlayCircle, Zap, HardDrive,
} from 'lucide-react';
import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle,
} from '@/components/ui/dialog';
import { Switch } from '@/components/ui/switch';
import {
  osDeployApi, ApiError,
  type OsDeployOverview, type OsDeployPc, type OsDeployStatus,
} from '@/lib/api';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { formatDateTime, formatRelative } from '@/lib/format';

const PER_PAGE = 50;

const STATUS: Record<OsDeployStatus, { label: string; cls: string }> = {
  waiting: { label: 'Waiting for approval', cls: 'bg-warning/15 text-warning' },
  approved: { label: 'Starting install…', cls: 'bg-primary/15 text-primary' },
  installing: { label: 'Installing Windows…', cls: 'bg-primary/15 text-primary' },
  windows_ready: { label: 'Windows ready, installing tracker…', cls: 'bg-primary/15 text-primary' },
  installed: { label: 'Installed', cls: 'bg-success/15 text-success' },
  failed: { label: 'Failed', cls: 'bg-destructive/15 text-destructive' },
  ignored: { label: 'Ignored', cls: 'bg-muted text-muted-foreground' },
};

// What the status chip says: the tracker reporting in beats the stored approval state
// ("Install again" leaves an installed PC "approved", which read as "Starting install…").
function statusOf(p: OsDeployPc): { label: string; cls: string } {
  if (p.trackerVersion) {
    return p.trackerOnline
      ? { label: 'Installed · tracker online', cls: 'bg-success/15 text-success' }
      : { label: 'Installed · tracker offline', cls: 'bg-muted text-muted-foreground' };
  }
  if (p.status === 'approved') {
    if (p.activityTone === 'warn') return { label: 'Stopped: needs a restart', cls: 'bg-warning/15 text-warning' };
    if (p.stage === 'dhcp') return { label: 'Approved: waiting for the PC', cls: 'bg-primary/15 text-primary' };
    return { label: 'Starting Windows Setup…', cls: 'bg-primary/15 text-primary' };
  }
  return STATUS[p.status] ?? STATUS.waiting;
}

const TONE: Record<OsDeployPc['activityTone'], string> = {
  active: 'text-primary',
  ok: 'text-success',
  warn: 'text-warning',
  idle: 'text-muted-foreground',
};

const STAGE: Record<OsDeployPc['stage'], string> = {
  dhcp: 'Asked to boot',
  tftp: 'Boot program sent',
  ipxe: 'Waiting screen loaded',
  winpe: 'Windows Setup running',
  windows: 'Windows started',
  tracker: 'Tracker installed',
};

const CHIPS = [
  { key: '', label: 'All' },
  { key: 'waiting', label: 'Waiting' },
  { key: 'installing', label: 'Installing' },
  { key: 'installed', label: 'Installed' },
  { key: 'failed', label: 'Failed' },
  { key: 'ignored', label: 'Ignored' },
];

function errMsg(e: unknown) {
  if (e instanceof ApiError) return e.message;
  return e instanceof Error ? e.message : 'Something went wrong';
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
  useEffect(() => {
    if (open && s) {
      setAdminUser(s.adminUser); setPrefix(s.computerPrefix); setEdition(s.edition);
      setProductKey(s.productKey); setTimeZone(s.timeZone); setPassword(''); setPassword2('');
    }
  }, [open, s]);

  const mismatch = password !== '' && password !== password2;
  const save = useMutation({
    mutationFn: () => osDeployApi.updateSettings({
      adminUser, computerPrefix: prefix, edition, productKey, timeZone,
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
              Product key (optional — empty uses Microsoft&apos;s generic key for the edition; PCs with a key in the BIOS activate by themselves)
            </span>
            <input value={productKey} onChange={(e) => setProductKey(e.target.value.toUpperCase())} placeholder="XXXXX-XXXXX-XXXXX-XXXXX-XXXXX" className={field} />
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

// ─── Auto-install ────────────────────────────────────────────────────────────

function AutoInstallCard({ overview, onChanged }: { overview?: OsDeployOverview; onChanged: () => void }) {
  const [hours, setHours] = useState('4');
  const until = overview?.settings.autoInstallUntil ? new Date(overview.settings.autoInstallUntil) : null;
  const active = !!until && until.getTime() > Date.now();
  const save = useMutation({
    mutationFn: (h: number) => osDeployApi.updateSettings({ autoInstallHours: h }),
    onSuccess: onChanged,
  });
  return (
    <div className={`rounded-xl border p-4 ${active ? 'border-primary bg-primary/5' : 'border-border bg-card'}`}>
      <div className="flex items-start justify-between gap-4 flex-wrap">
        <div className="flex items-start gap-2">
          <Zap className={`w-4 h-4 mt-0.5 ${active ? 'text-primary' : 'text-muted-foreground'}`} />
          <div>
            <div className="text-sm font-semibold">
              Install automatically {active ? <span className="text-primary">— ON until {until!.toLocaleTimeString()}</span> : <span className="text-muted-foreground">— off</span>}
            </div>
            <p className="text-xs text-muted-foreground mt-0.5 max-w-2xl">
              While on, every new PC with an <b>empty disk</b> that starts from the network installs by itself — no click.
              A PC whose disk already has data is never erased automatically. It switches itself off after the chosen time.
            </p>
          </div>
        </div>
        <div className="flex items-center gap-2">
          {active ? (
            <button type="button" disabled={save.isPending} onClick={() => save.mutate(0)}
              className="px-3 py-2 rounded-lg border border-border bg-card text-sm">Turn off</button>
          ) : (
            <>
              <select value={hours} onChange={(e) => setHours(e.target.value)}
                className="bg-background border border-border rounded-md px-2 py-2 text-sm">
                {[1, 2, 4, 8, 12, 24].map((h) => <option key={h} value={h}>{h} hour{h > 1 ? 's' : ''}</option>)}
              </select>
              <button type="button" disabled={save.isPending || !overview?.settings.enabled}
                onClick={() => save.mutate(Number(hours))}
                className="px-3 py-2 rounded-lg bg-primary text-primary-foreground text-sm disabled:opacity-50">Turn on</button>
            </>
          )}
        </div>
      </div>
      {save.isError && <p className="text-xs text-destructive mt-2">{errMsg(save.error)}</p>}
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
    { search: {}, status: {} },
    { search: '', status: '' },
    { debounceMs: 300 },
  );
  const [settingsOpen, setSettingsOpen] = useState(false);
  const [selected, setSelected] = useState<Set<number>>(new Set());
  const [installTarget, setInstallTarget] = useState<{ ids?: number[]; allWaiting?: boolean; count: number } | null>(null);
  const [notice, setNotice] = useState('');

  const overview = useQuery({
    queryKey: ['os-deploy', 'overview'],
    queryFn: osDeployApi.overview,
    refetchInterval: 10_000,
  });

  const query = useInfiniteQuery({
    queryKey: ['os-deploy', 'pcs', filters.search, filters.status],
    queryFn: ({ pageParam }) =>
      osDeployApi.list({ search: filters.search || undefined, status: filters.status || undefined, page: pageParam, perPage: PER_PAGE }),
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

  const rows = useMemo(() => query.data?.pages.flatMap((p) => p.data) ?? [], [query.data]);
  const ov = overview.data;
  const counts = ov?.counts ?? {};
  const notReady = (ov?.readiness ?? []).filter((r) => !r.ok && r.key !== 'enabled');
  const refresh = () => qc.invalidateQueries({ queryKey: ['os-deploy'] });

  const toggle = useMutation({
    mutationFn: (enabled: boolean) => osDeployApi.updateSettings({ enabled }),
    onSuccess: refresh,
  });
  const ignore = useMutation({ mutationFn: osDeployApi.ignore, onSuccess: () => { setSelected(new Set()); refresh(); } });
  const wake = useMutation({
    mutationFn: osDeployApi.wake,
    onSuccess: (r) => setNotice(`Power-on signal sent to ${r.sent} PC(s). It only works when Wake-on-LAN is on in their BIOS.`),
  });
  const remove = useMutation({ mutationFn: osDeployApi.remove, onSuccess: refresh });
  const rename = useMutation({
    mutationFn: ({ id, name }: { id: number; name: string }) => osDeployApi.rename(id, name),
    onSuccess: refresh,
    onError: (e) => setNotice(errMsg(e)),
  });

  const selIds = [...selected];
  const allChecked = rows.length > 0 && rows.every((r) => selected.has(r.id));

  return (
    <div className="space-y-4 animate-fade-in">
      <div className="flex items-start justify-between gap-4 flex-wrap">
        <div>
          <h1 className="text-xl font-display font-semibold text-foreground">OS Deployment</h1>
          <p className="text-sm text-muted-foreground mt-1 max-w-3xl">
            New PCs with an empty disk start from the network (PXE), appear here, and get Windows plus the Alpha tracker
            installed with one click. PCs the tracker already knows are never touched.
          </p>
        </div>
        <div className="flex items-center gap-3">
          <label className="flex items-center gap-2 bg-card border border-border rounded-lg px-3 py-2 text-sm">
            <span className="font-medium">Network boot</span>
            <Switch checked={!!ov?.settings.enabled} disabled={toggle.isPending || !ov}
              onCheckedChange={(v) => toggle.mutate(v)} />
            <span className={ov?.settings.enabled ? 'text-success text-xs' : 'text-muted-foreground text-xs'}>
              {ov?.settings.enabled ? 'On' : 'Off'}
            </span>
          </label>
          <button type="button" onClick={() => setSettingsOpen(true)}
            className="inline-flex items-center gap-2 px-3 py-2 rounded-lg border border-border bg-card text-sm">
            <Settings2 className="w-4 h-4" /> Settings
          </button>
        </div>
      </div>

      {/* Readiness */}
      <div className="bg-card rounded-xl border border-border p-4">
        <div className="flex items-center gap-2 mb-3">
          <ServerCog className="w-4 h-4 text-primary" />
          <h2 className="text-sm font-semibold">Server readiness</h2>
          {ov && (notReady.length === 0
            ? <span className="text-xs text-success ml-2">Ready to install</span>
            : <span className="text-xs text-warning ml-2">{notReady.length} item(s) to fix before installing</span>)}
        </div>
        <div className="grid md:grid-cols-2 gap-x-6 gap-y-2">
          {(ov?.readiness ?? []).map((r) => (
            <div key={r.key} className="flex items-start gap-2 text-sm">
              {r.ok ? <CheckCircle2 className="w-4 h-4 text-success mt-0.5 shrink-0" /> : <XCircle className="w-4 h-4 text-destructive mt-0.5 shrink-0" />}
              <div className="min-w-0">
                <div className="text-foreground">{r.label}</div>
                <div className="text-xs text-muted-foreground break-words">{r.detail}</div>
              </div>
            </div>
          ))}
          {overview.isLoading && <Loader2 className="w-4 h-4 animate-spin text-primary" />}
          {overview.isError && <p className="text-sm text-destructive">{errMsg(overview.error)}</p>}
        </div>
        <details className="mt-3 text-xs text-muted-foreground">
          <summary className="cursor-pointer text-primary">How to prepare a new PC (once, in its BIOS)</summary>
          <ol className="list-decimal ml-5 mt-2 space-y-1">
            <li>Connect it with a network cable (Wi-Fi cannot network-boot) and press the power button.</li>
            <li>A new PC with an empty disk starts from the network by itself — Secure Boot can stay on, nothing to change in the BIOS.</li>
            <li>It appears below. With auto-install on it installs by itself; otherwise select it and click Install Windows.</li>
            <li>Only if it does not appear: in its BIOS turn on <b>Network boot / PXE (UEFI IPv4)</b>, or press F12 at power-on and pick &quot;Network / IPv4&quot;.</li>
            <li>A PC whose disk already has data is never erased automatically: click Install, then restart it.</li>
          </ol>
        </details>
      </div>

      <AutoInstallCard overview={ov} onChanged={refresh} />

      <div className="grid grid-cols-2 lg:grid-cols-4 gap-4">
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-warning"><Clock className="w-4 h-4" /><span className="text-xs">Waiting for approval</span></div>
          <p className="text-2xl font-display font-bold mt-1">{counts.waiting ?? 0}</p>
        </div>
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-primary"><MonitorDown className="w-4 h-4" /><span className="text-xs">Installing</span></div>
          <p className="text-2xl font-display font-bold mt-1">{(counts.approved ?? 0) + (counts.installing ?? 0) + (counts.windows_ready ?? 0)}</p>
        </div>
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-success"><CheckCircle2 className="w-4 h-4" /><span className="text-xs">Installed</span></div>
          <p className="text-2xl font-display font-bold mt-1">{counts.installed ?? 0}</p>
        </div>
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-destructive"><XCircle className="w-4 h-4" /><span className="text-xs">Failed</span></div>
          <p className="text-2xl font-display font-bold mt-1">{counts.failed ?? 0}</p>
        </div>
      </div>

      <div className="flex flex-wrap items-center gap-2">
        <button type="button" disabled={!counts.waiting}
          onClick={() => setInstallTarget({ allWaiting: true, count: counts.waiting ?? 0 })}
          className="inline-flex items-center gap-2 px-4 py-2 rounded-lg bg-primary text-primary-foreground text-sm font-medium disabled:opacity-50">
          <PlayCircle className="w-4 h-4" /> Install Windows on all waiting PCs ({counts.waiting ?? 0})
        </button>
        {selIds.length > 0 && (
          <>
            <button type="button" onClick={() => setInstallTarget({ ids: selIds, count: selIds.length })}
              className="inline-flex items-center gap-2 px-3 py-2 rounded-lg border border-primary text-primary text-sm">
              <Download className="w-4 h-4" /> Install on selected ({selIds.length})
            </button>
            <button type="button" onClick={() => wake.mutate(selIds)}
              className="inline-flex items-center gap-2 px-3 py-2 rounded-lg border border-border bg-card text-sm">
              <Power className="w-4 h-4" /> Power on
            </button>
            <button type="button" onClick={() => ignore.mutate(selIds)}
              className="inline-flex items-center gap-2 px-3 py-2 rounded-lg border border-border bg-card text-sm">
              <Ban className="w-4 h-4" /> Ignore
            </button>
          </>
        )}
      </div>
      {notice && (
        <div className="flex items-start gap-2 text-sm bg-muted/40 border border-border rounded-lg px-3 py-2">
          <AlertTriangle className="w-4 h-4 text-warning mt-0.5" />
          <span className="flex-1">{notice}</span>
          <button type="button" className="text-xs text-primary" onClick={() => setNotice('')}>Dismiss</button>
        </div>
      )}

      <div className="flex flex-wrap items-center gap-2">
        <div className="flex items-center bg-card border border-border rounded-lg px-3 py-2 gap-2 w-full sm:max-w-xs">
          <Search className="w-4 h-4 text-muted-foreground" />
          <input value={filters.search} onChange={(e) => setFilters({ search: e.target.value })}
            placeholder="Search MAC, model, serial, IP..."
            className="bg-transparent border-none outline-none text-sm flex-1 text-foreground placeholder:text-muted-foreground" />
        </div>
        {CHIPS.map((c) => (
          <button key={c.key || 'all'} type="button" onClick={() => setFilters({ status: c.key })}
            className={`px-3 py-1.5 rounded-full text-xs font-medium border ${
              filters.status === c.key ? 'bg-primary text-primary-foreground border-primary' : 'bg-card text-muted-foreground border-border hover:bg-muted/40'
            }`}>
            {c.label}
          </button>
        ))}
      </div>

      {query.isError && <p className="text-sm text-destructive">{errMsg(query.error)}</p>}

      <div className="bg-card rounded-xl border border-border overflow-x-auto">
        <table className="w-full min-w-[1000px]">
          <thead>
            <tr className="border-b border-border">
              <th className="px-4 py-3 w-8">
                <input type="checkbox" checked={allChecked}
                  onChange={(e) => setSelected(e.target.checked ? new Set(rows.map((r) => r.id)) : new Set())} />
              </th>
              {['PC (network card)', 'Model', 'Computer name', 'Status', 'Progress', 'Last seen', 'Actions'].map((h) => (
                <th key={h} className="text-left px-4 py-3 text-sm font-semibold text-muted-foreground">{h}</th>
              ))}
            </tr>
          </thead>
          <tbody>
            {rows.map((p) => {
              const st = statusOf(p);
              const stuckBoot = p.status === 'waiting' && (p.stage === 'dhcp' || p.stage === 'tftp')
                && Date.now() - new Date(p.lastSeenAt).getTime() > 90_000;
              return (
                <tr key={p.id} className="border-b border-border last:border-0 hover:bg-muted/30 align-top">
                  <td className="px-4 py-3">
                    <input type="checkbox" checked={selected.has(p.id)} onChange={(e) => {
                      const n = new Set(selected);
                      if (e.target.checked) n.add(p.id); else n.delete(p.id);
                      setSelected(n);
                    }} />
                  </td>
                  <td className="px-4 py-3 text-sm">
                    <div className="font-mono text-foreground">{p.mac}</div>
                    <div className="text-xs text-muted-foreground">
                      {p.ip || 'no IP yet'} · {p.platform === 'pcbios' ? 'Legacy BIOS' : p.platform === 'efi' ? 'UEFI' : '—'}
                    </div>
                  </td>
                  <td className="px-4 py-3 text-sm">
                    <div>{[p.manufacturer, p.product].filter(Boolean).join(' ') || '—'}</div>
                    {p.serial && <div className="text-xs text-muted-foreground">S/N {p.serial}</div>}
                    {p.diskState && (
                      <div className={`text-xs inline-flex items-center gap-1 ${p.diskState === 'data' ? 'text-warning' : p.diskState === 'none' ? 'text-destructive' : 'text-muted-foreground'}`}>
                        <HardDrive className="w-3 h-3" />
                        {p.diskState === 'empty' ? 'Empty disk' : p.diskState === 'data' ? 'Disk has data' : 'No disk found'}
                        {p.diskBytes > 0 && ` · ${Math.round(p.diskBytes / 1e9)} GB`}
                      </div>
                    )}
                  </td>
                  <td className="px-4 py-3 text-sm">
                    <div className="inline-flex items-center gap-1">
                      <span className="font-medium">{p.computerName}</span>
                      <button type="button" title="Change computer name" onClick={() => {
                        const v = window.prompt('Computer name for this PC (max 15 letters, digits or -). Empty = automatic.', p.hostname);
                        if (v !== null) rename.mutate({ id: p.id, name: v });
                      }}>
                        <Pencil className="w-3 h-3 text-muted-foreground" />
                      </button>
                    </div>
                  </td>
                  <td className="px-4 py-3">
                    <span className={`px-2.5 py-1 rounded-full text-xs font-medium ${st.cls}`}>{st.label}</span>
                    {p.autoApproved && p.status !== 'waiting' && <div className="text-[11px] text-muted-foreground mt-1">Started automatically</div>}
                    {p.lastError && <div className="text-[11px] text-destructive mt-1 max-w-[220px] break-words">{p.lastError}</div>}
                    {stuckBoot && (
                      <div className="text-[11px] text-warning mt-1 max-w-[240px]">
                        The PC asked to boot but did not load the boot menu. Turn Secure Boot off in its BIOS.
                      </div>
                    )}
                  </td>
                  <td className="px-4 py-3 text-xs text-muted-foreground max-w-[280px]">
                    {p.activity && (
                      <div className={`font-medium mb-1 inline-flex items-start gap-1 ${TONE[p.activityTone] ?? ''}`}>
                        {p.activityTone === 'active' && <Loader2 className="w-3 h-3 mt-0.5 shrink-0 animate-spin" />}
                        {p.activityTone === 'warn' && <AlertTriangle className="w-3 h-3 mt-0.5 shrink-0" />}
                        {p.activityTone === 'ok' && <CheckCircle2 className="w-3 h-3 mt-0.5 shrink-0" />}
                        <span>{p.activity}</span>
                      </div>
                    )}
                    {p.percent != null && (
                      <div className="h-1.5 w-full max-w-[200px] rounded bg-muted overflow-hidden mb-1">
                        <div className="h-full bg-primary transition-all" style={{ width: `${p.percent}%` }} />
                      </div>
                    )}
                    {p.trackerLastSeenAt && !p.trackerOnline && (
                      <div title={formatDateTime(p.trackerLastSeenAt)}>Tracker last seen {formatRelative(p.trackerLastSeenAt)}</div>
                    )}
                    <div>Step: {STAGE[p.stage]}</div>
                    {p.installStartedAt && <div title={formatDateTime(p.installStartedAt)}>Started {formatRelative(p.installStartedAt)}</div>}
                    {p.installedAt && <div title={formatDateTime(p.installedAt)}>Done {formatRelative(p.installedAt)}</div>}
                  </td>
                  <td className="px-4 py-3 text-sm text-muted-foreground" title={formatDateTime(p.lastSeenAt)}>
                    {formatRelative(p.lastSeenAt)}
                  </td>
                  <td className="px-4 py-3 whitespace-nowrap text-xs space-x-3">
                    <button type="button" className="text-primary inline-flex items-center gap-1"
                      onClick={() => setInstallTarget({ ids: [p.id], count: 1 })}>
                      <Download className="w-3.5 h-3.5" /> {p.status === 'waiting' ? 'Install' : 'Install again'}
                    </button>
                    <button type="button" className="text-muted-foreground inline-flex items-center gap-1" onClick={() => wake.mutate([p.id])}>
                      <Power className="w-3.5 h-3.5" /> Power on
                    </button>
                    {p.status !== 'ignored' && (
                      <button type="button" className="text-muted-foreground inline-flex items-center gap-1" onClick={() => ignore.mutate([p.id])}>
                        <Ban className="w-3.5 h-3.5" /> Ignore
                      </button>
                    )}
                    <button type="button" className="text-muted-foreground inline-flex items-center gap-1"
                      onClick={() => { if (window.confirm('Remove this PC from the list? It reappears if it network-boots again.')) remove.mutate(p.id); }}>
                      <Trash2 className="w-3.5 h-3.5" />
                    </button>
                  </td>
                </tr>
              );
            })}
            {!query.isLoading && rows.length === 0 && (
              <tr>
                <td colSpan={8} className="px-4 py-10 text-center text-sm text-muted-foreground">
                  <MonitorDown className="w-6 h-6 mx-auto mb-2" />
                  No PCs yet. Switch network boot on, then start a new PC from the network — it appears here within seconds.
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>
      {query.isLoading && <div className="flex justify-center py-6"><Loader2 className="w-6 h-6 animate-spin text-primary" /></div>}

      <div ref={sentinelRef} className="h-8 flex items-center justify-center text-xs text-muted-foreground">
        {query.isFetchingNextPage && <Loader2 className="w-4 h-4 animate-spin" />}
        {!query.hasNextPage && rows.length > 0 && `Showing all ${query.data?.pages[0]?.total ?? rows.length}`}
      </div>

      <SettingsDialog open={settingsOpen} onOpenChange={setSettingsOpen} overview={ov} />
      <InstallDialog target={installTarget} onClose={() => setInstallTarget(null)}
        onDone={() => { setSelected(new Set()); refresh(); }} />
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
