'use client';

import { useMemo, useRef, useState } from 'react';
import Link from 'next/link';
import {
  KeyRound, Upload, Trash2, Loader2, AlertTriangle, CheckCircle2, ChevronRight, Search, Wand2, Link2, Unlink,
  Plus, MoreHorizontal, Monitor, CircleDot, ShieldCheck, Inbox, FileSpreadsheet, X,
} from 'lucide-react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle,
} from '@/components/ui/dialog';
import {
  DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuSeparator, DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu';
import { Skeleton } from '@/components/ui/skeleton';
import { osDeployApi, ApiError, type OsDeployKey, type OsDeployPc } from '@/lib/api';
import { formatDateTime, formatRelative } from '@/lib/format';
import { readSheetRows, sheetText } from '@/components/os-deployment/sheet';
import { statusOf, TONE } from '@/components/os-deployment/status';

function errMsg(e: unknown) {
  if (e instanceof ApiError) return e.message;
  return e instanceof Error ? e.message : 'Something went wrong';
}

type KeyState = 'free' | 'assigned' | 'used';
type Filter = '' | KeyState;

function keyState(k: OsDeployKey): KeyState {
  if (k.usedAt) return 'used';
  return k.pcId ? 'assigned' : 'free';
}

const STATE: Record<KeyState, { label: string; badge: string; dot: string }> = {
  free: { label: 'Available', badge: 'bg-success/10 text-success ring-success/20', dot: 'bg-success' },
  assigned: { label: 'Reserved', badge: 'bg-primary/10 text-primary ring-primary/20', dot: 'bg-primary' },
  used: { label: 'Activated in Setup', badge: 'bg-muted text-muted-foreground ring-border', dot: 'bg-muted-foreground' },
};

/** A PC that still needs a key: not ignored, no key yet, and not already running with the tracker. */
function needsKey(p: OsDeployPc) {
  return p.status !== 'ignored' && p.keyId === 0 && !p.trackerVersion && p.status !== 'installed';
}

const KEY_PATTERN = /[A-Za-z0-9]{5}(?:-[A-Za-z0-9]{5}){4}/g;

// ─── Add keys dialog ─────────────────────────────────────────────────────────

function AddKeysDialog({ open, onOpenChange }: { open: boolean; onOpenChange: (v: boolean) => void }) {
  const qc = useQueryClient();
  const [text, setText] = useState('');
  const [label, setLabel] = useState('');
  const [fileName, setFileName] = useState('');
  const [drag, setDrag] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  const found = useMemo(() => new Set((text.match(KEY_PATTERN) ?? []).map((x) => x.toUpperCase())).size, [text]);

  const reset = () => { setText(''); setLabel(''); setFileName(''); };
  const importKeys = useMutation({
    mutationFn: () => osDeployApi.importKeys(text, label),
    onSuccess: (r) => {
      toast.success(`${r.added} key${r.added === 1 ? '' : 's'} added`, {
        description: r.duplicates ? `${r.duplicates} already in the list were skipped.` : undefined,
      });
      qc.invalidateQueries({ queryKey: ['os-deploy'] });
      reset();
      onOpenChange(false);
    },
    onError: (e) => toast.error(errMsg(e)),
  });

  const readFile = async (f: File | undefined) => {
    if (!f) return;
    if (f.size > 5 * 1024 * 1024) { toast.error('The file is too large (5 MB max).'); return; }
    try {
      setText(/\.(xlsx|xls|ods)$/i.test(f.name) ? sheetText(await readSheetRows(f)) : await f.text());
      setFileName(f.name);
    } catch {
      toast.error('Could not read that file', { description: 'Save it as .xlsx or .csv and try again.' });
    }
  };

  return (
    <Dialog open={open} onOpenChange={(v) => { if (!v) reset(); onOpenChange(v); }}>
      <DialogContent className="max-w-xl">
        <DialogHeader>
          <DialogTitle>Add product keys</DialogTitle>
          <DialogDescription>
            Upload your Excel, CSV or text file, or paste the keys. Every key in the format
            XXXXX-XXXXX-XXXXX-XXXXX-XXXXX is picked up, in any column. Duplicates are skipped.
          </DialogDescription>
        </DialogHeader>

        <button type="button" onClick={() => input.current?.click()}
          onDragOver={(e) => { e.preventDefault(); setDrag(true); }}
          onDragLeave={() => setDrag(false)}
          onDrop={(e) => { e.preventDefault(); setDrag(false); readFile(e.dataTransfer.files?.[0]); }}
          className={`w-full rounded-xl border-2 border-dashed px-6 py-7 text-center transition-colors ${
            drag ? 'border-primary bg-primary/5' : 'border-border hover:border-primary/50 hover:bg-muted/30'}`}>
          <div className="mx-auto w-10 h-10 rounded-full bg-primary/10 flex items-center justify-center mb-2">
            <FileSpreadsheet className="w-5 h-5 text-primary" />
          </div>
          {fileName ? (
            <p className="text-sm font-medium text-foreground">{fileName}</p>
          ) : (
            <p className="text-sm font-medium text-foreground">Drop a file here or <span className="text-primary">browse</span></p>
          )}
          <p className="text-xs text-muted-foreground mt-1">Excel (.xlsx, .xls), CSV or TXT · up to 5 MB</p>
          <input ref={input} type="file" accept=".xlsx,.xls,.ods,.csv,.txt" className="hidden"
            onChange={(e) => { readFile(e.target.files?.[0]); e.target.value = ''; }} />
        </button>

        <div className="space-y-1.5">
          <div className="flex items-center justify-between">
            <span className="text-xs font-medium text-muted-foreground">Or paste keys</span>
            {text && (
              <button type="button" onClick={reset} className="text-xs text-muted-foreground hover:text-foreground inline-flex items-center gap-1">
                <X className="w-3 h-3" /> Clear
              </button>
            )}
          </div>
          <textarea value={text} onChange={(e) => { setText(e.target.value); setFileName(''); }} rows={5}
            placeholder={'XXXXX-XXXXX-XXXXX-XXXXX-XXXXX\nXXXXX-XXXXX-XXXXX-XXXXX-XXXXX'}
            className="w-full bg-background border border-input rounded-lg px-3 py-2 font-mono text-xs focus:outline-none focus:ring-2 focus:ring-ring" />
        </div>

        <label className="space-y-1.5 block">
          <span className="text-xs font-medium text-muted-foreground">Note (optional)</span>
          <input value={label} onChange={(e) => setLabel(e.target.value)} placeholder="e.g. Purchase order 2026-12, Lenovo batch 2"
            className="w-full bg-background border border-input rounded-lg px-3 py-2 text-sm focus:outline-none focus:ring-2 focus:ring-ring" />
        </label>

        <DialogFooter className="items-center sm:justify-between gap-2">
          <span className={`text-sm ${found ? 'text-foreground' : 'text-muted-foreground'}`}>
            <b>{found}</b> key{found === 1 ? '' : 's'} detected
          </span>
          <div className="flex gap-2">
            <button type="button" onClick={() => onOpenChange(false)} className="px-4 py-2 rounded-lg border border-border text-sm hover:bg-muted/40">Cancel</button>
            <button type="button" disabled={found === 0 || importKeys.isPending} onClick={() => importKeys.mutate()}
              className="px-4 py-2 rounded-lg bg-primary text-primary-foreground text-sm font-medium disabled:opacity-50 inline-flex items-center gap-2">
              {importKeys.isPending && <Loader2 className="w-3.5 h-3.5 animate-spin" />}
              Add {found || ''} key{found === 1 ? '' : 's'}
            </button>
          </div>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

// ─── Assign dialog ───────────────────────────────────────────────────────────

function AssignDialog({ keyRow, pcs, onClose }: { keyRow: OsDeployKey | null; pcs: OsDeployPc[]; onClose: () => void }) {
  const qc = useQueryClient();
  const [q, setQ] = useState('');
  const list = useMemo(() => {
    const s = q.trim().toLowerCase();
    return pcs.filter((p) => !s || [p.computerName, p.mac, p.ip, p.staticIp, p.product].some((v) => (v ?? '').toLowerCase().includes(s)));
  }, [pcs, q]);
  const assign = useMutation({
    mutationFn: (pc: OsDeployPc) => osDeployApi.updatePc(pc.id, { keyId: keyRow!.id }),
    onSuccess: (_, pc) => {
      toast.success(`Key reserved for ${pc.computerName}`);
      qc.invalidateQueries({ queryKey: ['os-deploy'] });
      setQ('');
      onClose();
    },
    onError: (e) => toast.error(errMsg(e)),
  });
  return (
    <Dialog open={!!keyRow} onOpenChange={(v) => { if (!v) { setQ(''); onClose(); } }}>
      <DialogContent className="max-w-lg">
        <DialogHeader>
          <DialogTitle>Assign key to a PC</DialogTitle>
          <DialogDescription>
            <span className="font-mono">{keyRow?.key}</span> will be used when Windows is installed on the PC you choose.
          </DialogDescription>
        </DialogHeader>
        <div className="relative">
          <Search className="w-4 h-4 absolute left-3 top-2.5 text-muted-foreground" />
          <input autoFocus value={q} onChange={(e) => setQ(e.target.value)} placeholder="Search by name, MAC or IP"
            className="w-full bg-background border border-input rounded-lg pl-9 pr-3 py-2 text-sm focus:outline-none focus:ring-2 focus:ring-ring" />
        </div>
        <div className="max-h-[320px] overflow-y-auto -mx-1 px-1 space-y-1">
          {list.map((p) => {
            const st = statusOf(p);
            return (
              <button key={p.id} type="button" disabled={assign.isPending} onClick={() => assign.mutate(p)}
                className="w-full flex items-center gap-3 rounded-lg border border-transparent px-3 py-2.5 text-left hover:bg-muted/50 hover:border-border disabled:opacity-50">
                <div className="w-9 h-9 rounded-lg bg-muted flex items-center justify-center shrink-0">
                  <Monitor className="w-4 h-4 text-muted-foreground" />
                </div>
                <div className="min-w-0 flex-1">
                  <div className="text-sm font-medium truncate">{p.computerName}</div>
                  <div className="text-xs text-muted-foreground font-mono truncate">
                    {p.mac}{(p.staticIp || p.ip) && <span className="font-sans"> · {p.staticIp || p.ip}</span>}
                  </div>
                </div>
                <span className={`px-2 py-0.5 rounded-full text-[11px] font-medium whitespace-nowrap ${p.bootSeen ? st.cls : 'bg-muted text-muted-foreground'}`}>
                  {p.bootSeen ? st.label : 'Planned'}
                </span>
              </button>
            );
          })}
          {list.length === 0 && (
            <div className="py-10 text-center text-sm text-muted-foreground">
              {pcs.length === 0 ? 'Every PC already has a key.' : 'No PC matches your search.'}
            </div>
          )}
        </div>
      </DialogContent>
    </Dialog>
  );
}

// ─── Page ────────────────────────────────────────────────────────────────────

function StatCard({ title, value, icon: Icon, tone, hint, loading }: {
  title: string; value?: number; icon: typeof KeyRound; tone: string; hint?: string; loading?: boolean;
}) {
  return (
    <div className="bg-card rounded-xl border border-border p-5 shadow-card hover:shadow-card-hover transition-shadow">
      <div className="flex items-start justify-between">
        <p className="text-sm font-medium text-muted-foreground">{title}</p>
        <div className={`p-2 rounded-lg ${tone}`}><Icon className="w-4 h-4" /></div>
      </div>
      {loading ? <Skeleton className="h-8 w-16 mt-2" /> : (
        <p className="text-3xl font-display font-bold text-foreground mt-1 tabular-nums">{value ?? 0}</p>
      )}
      {hint && <p className="text-xs text-muted-foreground mt-1">{hint}</p>}
    </div>
  );
}

export default function ProductKeysPage() {
  const qc = useQueryClient();
  const [filter, setFilter] = useState<Filter>('');
  const [search, setSearch] = useState('');
  const [addOpen, setAddOpen] = useState(false);
  const [assignKey, setAssignKey] = useState<OsDeployKey | null>(null);

  const keys = useQuery({ queryKey: ['os-deploy', 'keys'], queryFn: osDeployApi.keys, refetchInterval: 5_000 });
  const pcs = useQuery({
    queryKey: ['os-deploy', 'pcs', 'all-for-keys'],
    queryFn: () => osDeployApi.list({ page: 1, perPage: 200 }),
    refetchInterval: 5_000,
  });
  const refresh = () => qc.invalidateQueries({ queryKey: ['os-deploy'] });

  const pcById = useMemo(() => new Map((pcs.data?.data ?? []).map((p) => [p.id, p])), [pcs.data]);
  const waitingPcs = useMemo(() => (pcs.data?.data ?? []).filter(needsKey), [pcs.data]);
  const k = keys.data;
  const loading = keys.isLoading || pcs.isLoading;

  const unassign = useMutation({
    mutationFn: (pcId: number) => osDeployApi.updatePc(pcId, { keyId: 0 }),
    onSuccess: () => { toast.success('Key released back to the pool'); refresh(); },
    onError: (e) => toast.error(errMsg(e)),
  });
  const del = useMutation({
    mutationFn: osDeployApi.deleteKey,
    onSuccess: () => { toast.success('Key removed'); refresh(); },
    onError: (e) => toast.error(errMsg(e)),
  });
  const autoAssign = useMutation({
    mutationFn: async () => {
      const free = (k?.data ?? []).filter((x) => keyState(x) === 'free');
      let n = 0;
      for (const pc of waitingPcs) {
        const key = free[n];
        if (!key) break;
        await osDeployApi.updatePc(pc.id, { keyId: key.id });
        n++;
      }
      return n;
    },
    onSuccess: (n) => { toast.success(`${n} PC${n === 1 ? '' : 's'} received a key`); refresh(); },
    onError: (e) => { toast.error(errMsg(e)); refresh(); },
  });

  const rows = useMemo(() => {
    const q = search.trim().toLowerCase();
    return (k?.data ?? []).filter((x) => {
      if (filter && keyState(x) !== filter) return false;
      if (!q) return true;
      return [x.key, x.label, x.pcName, x.pcMac].some((v) => v.toLowerCase().includes(q));
    });
  }, [k, filter, search]);

  const total = k?.total ?? 0;
  const pct = (n: number) => (total ? (n / total) * 100 : 0);
  const shortage = waitingPcs.length - (k?.free ?? 0);
  const tabs: { f: Filter; label: string; n?: number }[] = [
    { f: '', label: 'All keys', n: k?.total },
    { f: 'free', label: 'Available', n: k?.free },
    { f: 'assigned', label: 'Reserved', n: k?.assigned },
    { f: 'used', label: 'Activated', n: k?.used },
  ];

  return (
    <div className="space-y-6 animate-fade-in">
      {/* Header */}
      <div className="flex items-start justify-between gap-4 flex-wrap">
        <div>
          <nav className="flex items-center gap-1 text-xs text-muted-foreground mb-2">
            <Link href="/os-deployment" className="hover:text-foreground">OS Deployment</Link>
            <ChevronRight className="w-3 h-3" />
            <span className="text-foreground">Product keys</span>
          </nav>
          <div className="flex items-center gap-3">
            <div className="w-10 h-10 rounded-xl bg-primary/10 flex items-center justify-center">
              <KeyRound className="w-5 h-5 text-primary" />
            </div>
            <div>
              <h1 className="text-2xl font-display font-semibold text-foreground leading-tight">Product keys</h1>
              <p className="text-sm text-muted-foreground">Windows licences for the PCs installed from the network</p>
            </div>
          </div>
        </div>
        <div className="flex items-center gap-3">
          <span className="inline-flex items-center gap-2 text-xs text-muted-foreground bg-card border border-border rounded-full px-3 py-1.5">
            <span className="relative flex h-2 w-2">
              <span className="animate-ping absolute inline-flex h-full w-full rounded-full bg-success opacity-60" />
              <span className="relative inline-flex rounded-full h-2 w-2 bg-success" />
            </span>
            Live
            {(keys.isFetching || pcs.isFetching) && <Loader2 className="w-3 h-3 animate-spin" />}
          </span>
          <button type="button" onClick={() => setAddOpen(true)}
            className="inline-flex items-center gap-2 px-4 py-2 rounded-lg bg-primary text-primary-foreground text-sm font-medium shadow-sm hover:opacity-90">
            <Plus className="w-4 h-4" /> Add keys
          </button>
        </div>
      </div>

      {/* Stats */}
      <div className="grid grid-cols-2 lg:grid-cols-4 gap-4">
        <StatCard title="Total keys" value={k?.total} icon={KeyRound} tone="bg-accent text-accent-foreground" loading={loading}
          hint={k?.total ? `${Math.round(pct(k.used))}% already activated` : 'Upload your licence list'} />
        <StatCard title="Available" value={k?.free} icon={CheckCircle2} tone="bg-success/10 text-success" loading={loading}
          hint="Ready for the next PC" />
        <StatCard title="Reserved" value={k?.assigned} icon={Link2} tone="bg-primary/10 text-primary" loading={loading}
          hint="Assigned, waiting for install" />
        <StatCard title="Activated in Setup" value={k?.used} icon={ShieldCheck} tone="bg-muted text-muted-foreground" loading={loading}
          hint="Given to Windows, locked to its PC" />
      </div>

      {/* Pool usage */}
      {total > 0 && (
        <div className="bg-card rounded-xl border border-border p-5 shadow-card">
          <div className="flex items-center justify-between mb-3">
            <h2 className="text-sm font-semibold text-foreground">Licence pool</h2>
            <span className="text-xs text-muted-foreground">{k?.used} activated · {k?.assigned} reserved · {k?.free} available</span>
          </div>
          <div className="h-2.5 w-full rounded-full bg-muted overflow-hidden flex">
            <div className="h-full bg-muted-foreground/60 transition-all" style={{ width: `${pct(k?.used ?? 0)}%` }} />
            <div className="h-full bg-primary transition-all" style={{ width: `${pct(k?.assigned ?? 0)}%` }} />
            <div className="h-full bg-success transition-all" style={{ width: `${pct(k?.free ?? 0)}%` }} />
          </div>
          <div className="flex gap-5 mt-3 text-xs text-muted-foreground">
            {(['used', 'assigned', 'free'] as KeyState[]).map((s) => (
              <span key={s} className="inline-flex items-center gap-1.5">
                <span className={`w-2 h-2 rounded-full ${s === 'used' ? 'bg-muted-foreground/60' : STATE[s].dot}`} />{STATE[s].label}
              </span>
            ))}
          </div>
        </div>
      )}

      {/* PCs without a key */}
      {k && pcs.data && waitingPcs.length > 0 && (shortage > 0 ? (
        <div className="flex items-start gap-3 rounded-xl border border-warning/30 bg-warning/5 p-4">
          <AlertTriangle className="w-5 h-5 text-warning shrink-0 mt-0.5" />
          <div className="text-sm">
            <p className="font-medium text-foreground">Not enough keys</p>
            <p className="text-muted-foreground">
              {waitingPcs.length} PC{waitingPcs.length === 1 ? '' : 's'} still need a key and only {k.free} {k.free === 1 ? 'is' : 'are'} available.
              Add {shortage} more, or those PCs will use the fallback key from Settings.
            </p>
          </div>
          <button type="button" onClick={() => setAddOpen(true)}
            className="ml-auto shrink-0 px-3 py-1.5 rounded-lg border border-border bg-card text-sm hover:bg-muted/40">Add keys</button>
        </div>
      ) : (
        <div className="flex items-center gap-3 rounded-xl border border-primary/20 bg-primary/5 p-4">
          <Wand2 className="w-5 h-5 text-primary shrink-0" />
          <div className="text-sm">
            <p className="font-medium text-foreground">{waitingPcs.length} PC{waitingPcs.length === 1 ? '' : 's'} without a key</p>
            <p className="text-muted-foreground">They take the next available key automatically at install, or you can reserve keys for them now.</p>
          </div>
          <button type="button" disabled={autoAssign.isPending} onClick={() => autoAssign.mutate()}
            className="ml-auto shrink-0 inline-flex items-center gap-2 px-3 py-1.5 rounded-lg bg-primary text-primary-foreground text-sm font-medium disabled:opacity-50">
            {autoAssign.isPending && <Loader2 className="w-3.5 h-3.5 animate-spin" />} Reserve keys now
          </button>
        </div>
      ))}

      {/* Table */}
      <div className="bg-card rounded-xl border border-border shadow-card">
        <div className="flex items-center justify-between gap-3 flex-wrap p-4 border-b border-border">
          <div className="inline-flex p-1 rounded-lg bg-muted/60">
            {tabs.map((t) => (
              <button key={t.label} type="button" onClick={() => setFilter(t.f)}
                className={`px-3 py-1.5 rounded-md text-sm transition-colors ${
                  filter === t.f ? 'bg-card text-foreground shadow-sm font-medium' : 'text-muted-foreground hover:text-foreground'}`}>
                {t.label}
                <span className={`ml-1.5 text-xs tabular-nums ${filter === t.f ? 'text-muted-foreground' : 'opacity-60'}`}>{t.n ?? 0}</span>
              </button>
            ))}
          </div>
          <div className="relative">
            <Search className="w-4 h-4 absolute left-3 top-2.5 text-muted-foreground" />
            <input value={search} onChange={(e) => setSearch(e.target.value)} placeholder="Search key, PC, MAC or note"
              className="bg-background border border-input rounded-lg pl-9 pr-3 py-2 text-sm w-72 focus:outline-none focus:ring-2 focus:ring-ring" />
          </div>
        </div>

        {(keys.isError || pcs.isError) && (
          <p className="px-4 pt-4 text-sm text-destructive">{errMsg(keys.error ?? pcs.error)}</p>
        )}

        <div className="overflow-x-auto">
          <table className="w-full min-w-[960px] text-sm">
            <thead>
              <tr className="border-b border-border bg-muted/30">
                {['Product key', 'Status', 'Assigned PC', 'Installation', 'Note', ''].map((h) => (
                  <th key={h} className="text-left px-4 py-2.5 text-[11px] font-semibold uppercase tracking-wider text-muted-foreground">{h}</th>
                ))}
              </tr>
            </thead>
            <tbody>
              {loading && Array.from({ length: 5 }).map((_, i) => (
                <tr key={i} className="border-b border-border last:border-0">
                  {[180, 110, 150, 200, 90, 24].map((w, j) => (
                    <td key={j} className="px-4 py-4"><Skeleton className="h-4" style={{ width: w }} /></td>
                  ))}
                </tr>
              ))}
              {!loading && rows.map((x) => {
                const s = keyState(x);
                const pc = x.pcId ? pcById.get(x.pcId) : undefined;
                const pst = pc ? statusOf(pc) : null;
                return (
                  <tr key={x.id} className="border-b border-border last:border-0 hover:bg-muted/20 transition-colors">
                    <td className="px-4 py-3.5">
                      <div className="flex items-center gap-2.5">
                        <div className="w-8 h-8 rounded-lg bg-muted flex items-center justify-center shrink-0">
                          <KeyRound className="w-3.5 h-3.5 text-muted-foreground" />
                        </div>
                        <div>
                          <div className="font-mono text-xs text-foreground tracking-wide">{x.key}</div>
                          <div className="text-[11px] text-muted-foreground" title={formatDateTime(x.createdAt)}>Added {formatRelative(x.createdAt)}</div>
                        </div>
                      </div>
                    </td>
                    <td className="px-4 py-3.5">
                      <span className={`inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full text-xs font-medium ring-1 ring-inset ${STATE[s].badge}`}>
                        <span className={`w-1.5 h-1.5 rounded-full ${STATE[s].dot}`} />{STATE[s].label}
                      </span>
                      {x.usedAt && (
                        <div className="text-[11px] text-muted-foreground mt-1" title={formatDateTime(x.usedAt)}>{formatRelative(x.usedAt)}</div>
                      )}
                    </td>
                    <td className="px-4 py-3.5">
                      {x.pcId ? (
                        <div className="flex items-center gap-2.5">
                          <div className="w-8 h-8 rounded-lg bg-primary/10 flex items-center justify-center shrink-0">
                            <Monitor className="w-3.5 h-3.5 text-primary" />
                          </div>
                          <div className="min-w-0">
                            <div className="font-medium text-foreground truncate">{x.pcName}</div>
                            <div className="text-[11px] text-muted-foreground font-mono">
                              {x.pcMac}{pc && (pc.staticIp || pc.ip) && <span className="font-sans"> · {pc.staticIp || pc.ip}</span>}
                            </div>
                          </div>
                        </div>
                      ) : (
                        <span className="text-xs text-muted-foreground">Not assigned</span>
                      )}
                    </td>
                    <td className="px-4 py-3.5 max-w-[300px]">
                      {pc && pst ? (
                        <div className="space-y-1">
                          <span className={`inline-block px-2 py-0.5 rounded-full text-[11px] font-medium ${pc.bootSeen ? pst.cls : 'bg-muted text-muted-foreground'}`}>
                            {pc.bootSeen ? pst.label : 'Planned'}
                          </span>
                          {pc.activity && (
                            <div className={`flex items-start gap-1 text-xs ${TONE[pc.activityTone] ?? 'text-muted-foreground'}`}>
                              {pc.activityTone === 'active'
                                ? <Loader2 className="w-3 h-3 mt-0.5 shrink-0 animate-spin" />
                                : <CircleDot className="w-3 h-3 mt-0.5 shrink-0" />}
                              <span className="leading-snug">{pc.activity}</span>
                            </div>
                          )}
                          {pc.percent != null && (
                            <div className="h-1.5 w-48 rounded-full bg-muted overflow-hidden">
                              <div className="h-full bg-primary transition-all" style={{ width: `${pc.percent}%` }} />
                            </div>
                          )}
                        </div>
                      ) : x.pcId ? (
                        <span className="text-xs text-muted-foreground">PC removed from the list</span>
                      ) : (
                        <span className="text-xs text-muted-foreground">—</span>
                      )}
                    </td>
                    <td className="px-4 py-3.5 text-xs text-muted-foreground max-w-[180px] truncate" title={x.label}>{x.label || '—'}</td>
                    <td className="px-4 py-3.5 text-right">
                      {s !== 'used' ? (
                        <DropdownMenu>
                          <DropdownMenuTrigger asChild>
                            <button type="button" className="p-1.5 rounded-md hover:bg-muted text-muted-foreground" aria-label="Key actions">
                              <MoreHorizontal className="w-4 h-4" />
                            </button>
                          </DropdownMenuTrigger>
                          <DropdownMenuContent align="end" className="w-48">
                            {s === 'free' && (
                              <DropdownMenuItem disabled={waitingPcs.length === 0} onSelect={() => setAssignKey(x)}>
                                <Link2 className="w-4 h-4 mr-2" /> Assign to PC…
                              </DropdownMenuItem>
                            )}
                            {s === 'assigned' && x.pcId && (
                              <DropdownMenuItem onSelect={() => unassign.mutate(x.pcId!)}>
                                <Unlink className="w-4 h-4 mr-2" /> Release key
                              </DropdownMenuItem>
                            )}
                            <DropdownMenuSeparator />
                            <DropdownMenuItem className="text-destructive focus:text-destructive"
                              onSelect={() => { if (window.confirm('Remove this key from the list?')) del.mutate(x.id); }}>
                              <Trash2 className="w-4 h-4 mr-2" /> Remove key
                            </DropdownMenuItem>
                          </DropdownMenuContent>
                        </DropdownMenu>
                      ) : (
                        <span title="Activated keys stay as a record and cannot be changed">
                          <ShieldCheck className="w-4 h-4 text-muted-foreground/60 inline" />
                        </span>
                      )}
                    </td>
                  </tr>
                );
              })}
              {!loading && rows.length === 0 && (
                <tr>
                  <td colSpan={6} className="px-4 py-16">
                    <div className="flex flex-col items-center text-center">
                      <div className="w-12 h-12 rounded-full bg-muted flex items-center justify-center mb-3">
                        <Inbox className="w-5 h-5 text-muted-foreground" />
                      </div>
                      <p className="text-sm font-medium text-foreground">{total === 0 ? 'No product keys yet' : 'No keys match'}</p>
                      <p className="text-sm text-muted-foreground mt-1 max-w-sm">
                        {total === 0
                          ? 'Upload your Excel list of Windows keys. Each new PC then gets its own key during installation.'
                          : 'Try another tab or search term.'}
                      </p>
                      {total === 0 && (
                        <button type="button" onClick={() => setAddOpen(true)}
                          className="mt-4 inline-flex items-center gap-2 px-4 py-2 rounded-lg bg-primary text-primary-foreground text-sm font-medium">
                          <Upload className="w-4 h-4" /> Upload keys
                        </button>
                      )}
                    </div>
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>
        {!loading && rows.length > 0 && (
          <div className="px-4 py-3 border-t border-border text-xs text-muted-foreground">
            Showing {rows.length} of {total} key{total === 1 ? '' : 's'} · Windows activates once the PC can reach Microsoft or your activation server.
          </div>
        )}
      </div>

      <AddKeysDialog open={addOpen} onOpenChange={setAddOpen} />
      <AssignDialog keyRow={assignKey} pcs={waitingPcs} onClose={() => setAssignKey(null)} />
    </div>
  );
}
