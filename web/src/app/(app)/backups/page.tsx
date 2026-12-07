'use client';

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import {
  Search, Loader2, HardDrive, CheckCircle2, XCircle, Clock, Database, Play, FolderOpen, Folder,
  File as FileIcon, Download, RotateCcw, ChevronRight, Settings2, ArrowLeft,
} from 'lucide-react';
import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle,
} from '@/components/ui/dialog';
import { Switch } from '@/components/ui/switch';
import {
  backupsApi,
  type BackupEntry,
  type BackupMachine,
  type BackupSettings,
  type BackupSnapshot,
  type BackupStatus,
} from '@/lib/api';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { formatDateTime, formatRelative } from '@/lib/format';

const PER_PAGE = 30;

function formatBytes(n?: number | null): string {
  if (!n || n <= 0) return '0 B';
  const u = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
  const i = Math.min(u.length - 1, Math.floor(Math.log(n) / Math.log(1024)));
  return `${(n / 1024 ** i).toFixed(i === 0 ? 0 : 1)} ${u[i]}`;
}

const STATUS: Record<BackupStatus, { label: string; cls: string }> = {
  ok: { label: 'Backed up', cls: 'bg-success/15 text-success' },
  partial: { label: 'Backed up (some files skipped)', cls: 'bg-warning/15 text-warning' },
  running: { label: 'Backing up…', cls: 'bg-primary/15 text-primary' },
  failed: { label: 'Failed', cls: 'bg-destructive/15 text-destructive' },
  never: { label: 'Never backed up', cls: 'bg-muted text-muted-foreground' },
};

const CHIPS = [
  { key: '', label: 'All' },
  { key: 'ok', label: 'Backed up' },
  { key: 'overdue', label: 'Overdue' },
  { key: 'failed', label: 'Failed' },
  { key: 'running', label: 'Running' },
  { key: 'never', label: 'Never' },
];

// ─── Settings ────────────────────────────────────────────────────────────────

function SettingsDialog({ open, onOpenChange, initial }: {
  open: boolean; onOpenChange: (v: boolean) => void; initial?: BackupSettings;
}) {
  const qc = useQueryClient();
  const [enabled, setEnabled] = useState(false);
  const [interval, setIntervalDays] = useState('7');
  const [keepLast, setKeepLast] = useState('12');
  const [uploadKbps, setUploadKbps] = useState('0');
  const [excludes, setExcludes] = useState('');
  useEffect(() => {
    if (open && initial) {
      setEnabled(initial.enabled);
      setIntervalDays(String(initial.intervalDays));
      setKeepLast(String(initial.keepLast));
      setUploadKbps(String(initial.uploadKbps));
      setExcludes(initial.excludes.join('\n'));
    }
  }, [open, initial]);

  const save = useMutation({
    mutationFn: () =>
      backupsApi.updateSettings({
        enabled,
        intervalDays: Number(interval),
        keepLast: Number(keepLast),
        uploadKbps: Number(uploadKbps) || 0,
        excludes: excludes.split('\n').map((s) => s.trim()).filter(Boolean),
      }),
    onSuccess: () => {
      qc.invalidateQueries({ queryKey: ['backups'] });
      onOpenChange(false);
    },
  });

  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent className="max-w-xl">
        <DialogHeader>
          <DialogTitle>PC Backup settings</DialogTitle>
          <DialogDescription>
            Every PC backs up all its partitions to this server. Only changed data is uploaded after the
            first backup, but each backup can be restored as a complete copy.
          </DialogDescription>
        </DialogHeader>
        <div className="space-y-4 text-sm">
          <label className="flex items-center justify-between gap-4">
            <span>
              <span className="font-medium text-foreground">Back up every PC</span>
              <span className="block text-xs text-muted-foreground">
                Off: no new backups start. Existing backups can still be browsed and restored.
              </span>
            </span>
            <Switch checked={enabled} onCheckedChange={setEnabled} />
          </label>
          <div className="grid grid-cols-3 gap-3">
            <label className="space-y-1">
              <span className="text-xs text-muted-foreground">Every (days)</span>
              <input type="number" min={1} max={365} value={interval} onChange={(e) => setIntervalDays(e.target.value)}
                className="w-full bg-background border border-border rounded-md px-2 py-1.5" />
            </label>
            <label className="space-y-1">
              <span className="text-xs text-muted-foreground">Keep last (backups)</span>
              <input type="number" min={1} max={1000} value={keepLast} onChange={(e) => setKeepLast(e.target.value)}
                className="w-full bg-background border border-border rounded-md px-2 py-1.5" />
            </label>
            <label className="space-y-1">
              <span className="text-xs text-muted-foreground">Upload limit KB/s (0 = none)</span>
              <input type="number" min={0} value={uploadKbps} onChange={(e) => setUploadKbps(e.target.value)}
                className="w-full bg-background border border-border rounded-md px-2 py-1.5" />
            </label>
          </div>
          <label className="block space-y-1">
            <span className="text-xs text-muted-foreground">
              Skip these (one per line). A full path like <code>C:\Windows</code> skips that folder; a name like{' '}
              <code>pagefile.sys</code> or <code>AppData\Local\Temp</code> skips it wherever it appears.
            </span>
            <textarea rows={9} value={excludes} onChange={(e) => setExcludes(e.target.value)}
              className="w-full bg-background border border-border rounded-md px-2 py-1.5 font-mono text-xs" />
          </label>
          <p className="text-xs text-muted-foreground">
            The first backup of a PC uploads all its used disk space, so it can take hours. Scheduled backups wait for
            mains power on laptops. Older backups beyond “keep last” are removed by the server every night.
          </p>
          {save.isError && <p className="text-xs text-destructive">{(save.error as Error).message}</p>}
        </div>
        <DialogFooter>
          <button type="button" onClick={() => onOpenChange(false)} className="px-3 py-1.5 rounded-md text-sm border border-border">
            Cancel
          </button>
          <button type="button" disabled={save.isPending} onClick={() => save.mutate()}
            className="px-3 py-1.5 rounded-md text-sm bg-primary text-primary-foreground disabled:opacity-50">
            {save.isPending ? 'Saving…' : 'Save'}
          </button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

// ─── Restore dialog ─────────────────────────────────────────────────────────

function RestoreDialog({ machine, snapshotId, entry, onClose }: {
  machine: BackupMachine; snapshotId: string; entry: BackupEntry | null; onClose: () => void;
}) {
  const [mode, setMode] = useState<'safe' | 'original' | 'custom'>('safe');
  const [custom, setCustom] = useState('D:\\Restore');
  const [done, setDone] = useState('');
  useEffect(() => { setMode('safe'); setDone(''); }, [entry]);
  const restore = useMutation({
    mutationFn: () =>
      backupsApi.restore(machine.id, {
        snapshotId,
        path: entry!.path,
        type: entry!.type === 'dir' ? 'dir' : 'file',
        target: mode === 'safe' ? '' : mode === 'original' ? 'original' : custom.trim(),
      }),
    onSuccess: () => setDone('Restore sent to the PC. It runs as soon as the PC is online; the PC list shows when it has finished.'),
  });
  return (
    <Dialog open={!!entry} onOpenChange={(v) => !v && onClose()}>
      <DialogContent className="max-w-lg">
        <DialogHeader>
          <DialogTitle>Restore to {machine.hostname}</DialogTitle>
          <DialogDescription className="break-all">{entry?.path}</DialogDescription>
        </DialogHeader>
        {done ? (
          <p className="text-sm text-success">{done}</p>
        ) : (
          <div className="space-y-2 text-sm">
            <label className="flex gap-2 items-start">
              <input type="radio" checked={mode === 'safe'} onChange={() => setMode('safe')} className="mt-1" />
              <span>To a new folder <code>C:\AlphaRestore\&lt;date&gt;</code> — nothing on the PC is overwritten (recommended)</span>
            </label>
            <label className="flex gap-2 items-start">
              <input type="radio" checked={mode === 'original'} onChange={() => setMode('original')} className="mt-1" />
              <span>Back to where it was — <b className="text-destructive">overwrites the current files</b></span>
            </label>
            <label className="flex gap-2 items-start">
              <input type="radio" checked={mode === 'custom'} onChange={() => setMode('custom')} className="mt-1" />
              <span className="flex-1">
                To this folder on the PC
                <input value={custom} onChange={(e) => setCustom(e.target.value)} disabled={mode !== 'custom'}
                  className="mt-1 w-full bg-background border border-border rounded-md px-2 py-1 font-mono text-xs" />
              </span>
            </label>
            {restore.isError && <p className="text-xs text-destructive">{(restore.error as Error).message}</p>}
          </div>
        )}
        <DialogFooter>
          <button type="button" onClick={onClose} className="px-3 py-1.5 rounded-md text-sm border border-border">
            {done ? 'Close' : 'Cancel'}
          </button>
          {!done && (
            <button type="button" disabled={restore.isPending}
              onClick={() => {
                if (mode === 'original' && !window.confirm('Overwrite the current files on the PC with the backup copy?')) return;
                restore.mutate();
              }}
              className="px-3 py-1.5 rounded-md text-sm bg-primary text-primary-foreground disabled:opacity-50">
              {restore.isPending ? 'Sending…' : 'Restore'}
            </button>
          )}
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

// ─── Snapshots + browser ────────────────────────────────────────────────────

function Browser({ machine, snapshot, onBack }: { machine: BackupMachine; snapshot: BackupSnapshot; onBack: () => void }) {
  const [path, setPath] = useState('/');
  const [restoreEntry, setRestoreEntry] = useState<BackupEntry | null>(null);
  const q = useQuery({
    queryKey: ['backup-ls', machine.id, snapshot.snapshotId, path],
    queryFn: () => backupsApi.browse(machine.id, snapshot.snapshotId, path),
  });
  const crumbs = path === '/' ? [] : path.split('/').filter(Boolean);
  const entries = useMemo(
    () => [...(q.data?.entries ?? [])].sort((a, b) =>
      a.type === b.type ? a.name.localeCompare(b.name) : a.type === 'dir' ? -1 : 1),
    [q.data],
  );
  return (
    <div className="space-y-3">
      <div className="flex items-center gap-2 text-sm flex-wrap">
        <button type="button" onClick={onBack} className="inline-flex items-center gap-1 text-primary">
          <ArrowLeft className="w-4 h-4" /> Backups
        </button>
        <span className="text-muted-foreground">·</span>
        <button type="button" onClick={() => setPath('/')} className="font-medium">
          {formatDateTime(snapshot.endedAt)}
        </button>
        {crumbs.map((c, i) => (
          <span key={i} className="inline-flex items-center gap-1">
            <ChevronRight className="w-3 h-3 text-muted-foreground" />
            <button type="button" onClick={() => setPath('/' + crumbs.slice(0, i + 1).join('/'))}>
              {i === 0 ? `${c}:` : c}
            </button>
          </span>
        ))}
      </div>
      <div className="border border-border rounded-lg max-h-[55vh] overflow-y-auto">
        {q.isLoading && <div className="flex justify-center py-8"><Loader2 className="w-5 h-5 animate-spin text-primary" /></div>}
        {q.isError && <p className="p-4 text-sm text-destructive">{(q.error as Error).message}</p>}
        {!q.isLoading && !q.isError && entries.length === 0 && (
          <p className="p-4 text-sm text-muted-foreground">This folder is empty in the backup.</p>
        )}
        <table className="w-full text-sm">
          <tbody>
            {entries.map((e) => (
              <tr key={e.path} className="border-b border-border last:border-0 hover:bg-muted/30">
                <td className="px-3 py-2">
                  {e.type === 'dir' ? (
                    <button type="button" onClick={() => setPath(e.path)} className="inline-flex items-center gap-2 text-left">
                      <Folder className="w-4 h-4 text-primary" /> {path === '/' ? `${e.name}: drive` : e.name}
                    </button>
                  ) : (
                    <span className="inline-flex items-center gap-2"><FileIcon className="w-4 h-4 text-muted-foreground" /> {e.name}</span>
                  )}
                </td>
                <td className="px-3 py-2 text-xs text-muted-foreground whitespace-nowrap">{e.type === 'dir' ? '' : formatBytes(e.size)}</td>
                <td className="px-3 py-2 text-xs text-muted-foreground whitespace-nowrap">{e.mtime ? formatDateTime(e.mtime) : ''}</td>
                <td className="px-3 py-2 text-right whitespace-nowrap">
                  {path !== '/' && (
                    <>
                      <a href={backupsApi.downloadUrl(machine.id, snapshot.snapshotId, e.path, e.type === 'dir')}
                        className="inline-flex items-center gap-1 text-xs text-primary mr-3"
                        title={e.type === 'dir' ? 'Download this folder as a .zip' : 'Download this file'}>
                        <Download className="w-3.5 h-3.5" /> {e.type === 'dir' ? 'Zip' : 'Download'}
                      </a>
                      <button type="button" onClick={() => setRestoreEntry(e)} className="inline-flex items-center gap-1 text-xs text-primary">
                        <RotateCcw className="w-3.5 h-3.5" /> Restore to PC
                      </button>
                    </>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <RestoreDialog machine={machine} snapshotId={snapshot.snapshotId} entry={restoreEntry} onClose={() => setRestoreEntry(null)} />
    </div>
  );
}

function SnapshotsDialog({ machine, onClose }: { machine: BackupMachine | null; onClose: () => void }) {
  const [open, setOpen] = useState<BackupSnapshot | null>(null);
  useEffect(() => setOpen(null), [machine?.id]);
  const q = useInfiniteQuery({
    queryKey: ['backup-snapshots', machine?.id],
    enabled: !!machine,
    queryFn: ({ pageParam }) => backupsApi.snapshots(machine!.id, { page: pageParam, perPage: 30 }),
    initialPageParam: 1,
    getNextPageParam: (last) => (last.page < last.totalPages ? last.page + 1 : undefined),
  });
  const rows = q.data?.pages.flatMap((p) => p.data) ?? [];
  return (
    <Dialog open={!!machine} onOpenChange={(v) => !v && onClose()}>
      <DialogContent className="max-w-4xl">
        <DialogHeader>
          <DialogTitle>Backups of {machine?.hostname}</DialogTitle>
          <DialogDescription>
            Each backup is a complete copy of the PC at that time. Open one to download files or restore them to the PC.
          </DialogDescription>
        </DialogHeader>
        {machine && open ? (
          <Browser machine={machine} snapshot={open} onBack={() => setOpen(null)} />
        ) : (
          <div className="max-h-[60vh] overflow-y-auto border border-border rounded-lg">
            <table className="w-full text-sm">
              <thead>
                <tr className="border-b border-border">
                  {['Finished', 'Result', 'Uploaded', 'Backup size', 'Files', ''].map((h) => (
                    <th key={h} className="text-left px-3 py-2 text-xs font-semibold text-muted-foreground">{h}</th>
                  ))}
                </tr>
              </thead>
              <tbody>
                {rows.map((s) => (
                  <tr key={s.id} className="border-b border-border last:border-0 hover:bg-muted/30">
                    <td className="px-3 py-2" title={`Started ${formatDateTime(s.startedAt)}`}>{formatDateTime(s.endedAt)}</td>
                    <td className="px-3 py-2">
                      <span className={`px-2 py-0.5 rounded-full text-xs ${STATUS[s.status].cls}`}>{STATUS[s.status].label}</span>
                      {s.error && <div className="text-[11px] text-muted-foreground mt-1 max-w-[260px] break-words">{s.error}</div>}
                    </td>
                    <td className="px-3 py-2" title="New data sent to the server by this backup">{formatBytes(s.bytesAdded)}</td>
                    <td className="px-3 py-2">{formatBytes(s.bytesTotal)}</td>
                    <td className="px-3 py-2 text-xs text-muted-foreground">
                      {s.filesTotal.toLocaleString()} ({s.filesNew.toLocaleString()} new, {s.filesChanged.toLocaleString()} changed)
                    </td>
                    <td className="px-3 py-2 text-right">
                      {s.status !== 'failed' && (
                        <button type="button" onClick={() => setOpen(s)} className="inline-flex items-center gap-1 text-xs text-primary">
                          <FolderOpen className="w-3.5 h-3.5" /> Browse
                        </button>
                      )}
                    </td>
                  </tr>
                ))}
                {!q.isLoading && rows.length === 0 && (
                  <tr><td colSpan={6} className="px-3 py-8 text-center text-muted-foreground">No backup has finished on this PC yet.</td></tr>
                )}
              </tbody>
            </table>
            {q.hasNextPage && (
              <button type="button" onClick={() => q.fetchNextPage()} className="w-full py-2 text-xs text-primary">
                {q.isFetchingNextPage ? 'Loading…' : 'Load older backups'}
              </button>
            )}
          </div>
        )}
      </DialogContent>
    </Dialog>
  );
}

// ─── Page ────────────────────────────────────────────────────────────────────

function BackupNowButton({ m }: { m: BackupMachine }) {
  const qc = useQueryClient();
  const run = useMutation({
    mutationFn: () => backupsApi.backupNow(m.id),
    onSuccess: () => qc.invalidateQueries({ queryKey: ['backups'] }),
  });
  const busy = m.lastStatus === 'running' || m.pendingCommand === 'backup_now' || run.isPending;
  return (
    <button type="button" disabled={busy} onClick={() => run.mutate()}
      title={m.online ? 'Start a backup on this PC now' : 'The PC is offline — the backup starts when it comes online'}
      className="inline-flex items-center gap-1 text-xs text-primary disabled:text-muted-foreground mr-3">
      <Play className="w-3.5 h-3.5" /> {m.pendingCommand === 'backup_now' ? 'Queued' : 'Backup now'}
    </button>
  );
}

function BackupsInner() {
  const [filters, setFilters] = useUrlQueryState(
    { search: {}, status: {}, pc: {} },
    { search: '', status: '', pc: '' },
    { debounceMs: 300 },
  );
  const [settingsOpen, setSettingsOpen] = useState(false);

  const query = useInfiniteQuery({
    queryKey: ['backups', filters.search, filters.status],
    queryFn: ({ pageParam }) =>
      backupsApi.list({ search: filters.search || undefined, status: filters.status || undefined, page: pageParam, perPage: PER_PAGE }),
    initialPageParam: 1,
    getNextPageParam: (last) => (last.page < last.totalPages ? last.page + 1 : undefined),
    placeholderData: keepPreviousData,
    refetchInterval: 30_000,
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

  const pages = query.data?.pages;
  const rows = pages?.flatMap((p) => p.data) ?? [];
  const summary = pages?.[0]?.summary;
  const settings = pages?.[0]?.settings;
  const openMachine = rows.find((r) => r.id === filters.pc) ?? null;

  return (
    <div className="space-y-4 animate-fade-in">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-display font-semibold text-foreground">PC Backups</h1>
          <p className="text-sm text-muted-foreground mt-1">
            {settings?.enabled
              ? `Every PC backs up all its drives to this server every ${settings.intervalDays} day(s). After the first backup only changes are uploaded.`
              : 'Backups are switched off. Turn them on in Settings.'}
          </p>
        </div>
        <button type="button" onClick={() => setSettingsOpen(true)}
          className="inline-flex items-center gap-2 px-3 py-2 rounded-lg border border-border bg-card text-sm">
          <Settings2 className="w-4 h-4" /> Settings
        </button>
      </div>

      <div className="grid grid-cols-2 lg:grid-cols-4 gap-4">
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-success"><CheckCircle2 className="w-4 h-4" /><span className="text-xs">Backed up</span></div>
          <p className="text-2xl font-display font-bold text-foreground mt-1">
            {summary?.ok ?? 0}<span className="text-sm text-muted-foreground font-normal"> / {summary?.total ?? 0}</span>
          </p>
        </div>
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-warning"><Clock className="w-4 h-4" /><span className="text-xs">Overdue</span></div>
          <p className="text-2xl font-display font-bold text-foreground mt-1">{summary?.overdue ?? 0}</p>
        </div>
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-destructive"><XCircle className="w-4 h-4" /><span className="text-xs">Last backup failed</span></div>
          <p className="text-2xl font-display font-bold text-foreground mt-1">{summary?.failed ?? 0}</p>
        </div>
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-primary"><Database className="w-4 h-4" /><span className="text-xs">Space used on the server</span></div>
          <p className="text-2xl font-display font-bold text-foreground mt-1">{formatBytes(summary?.repoBytes)}</p>
        </div>
      </div>

      <div className="flex flex-wrap items-center gap-2">
        <div className="flex items-center bg-card border border-border rounded-lg px-3 py-2 gap-2 w-full sm:max-w-xs">
          <Search className="w-4 h-4 text-muted-foreground" />
          <input value={filters.search} onChange={(e) => setFilters({ search: e.target.value })}
            placeholder="Search PC or employee..."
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

      {query.isLoading && <div className="flex justify-center py-12"><Loader2 className="w-6 h-6 animate-spin text-primary" /></div>}
      {query.isError && <p className="text-sm text-destructive">Failed to load PC backups</p>}

      <div className="bg-card rounded-xl border border-border overflow-x-auto">
        <table className="w-full min-w-[900px]">
          <thead>
            <tr className="border-b border-border">
              {['PC', 'Status', 'Last backup', 'Backup size', 'Space on server', 'Backups kept', 'Actions'].map((h) => (
                <th key={h} className="text-left px-4 py-3 text-sm font-semibold text-muted-foreground">{h}</th>
              ))}
            </tr>
          </thead>
          <tbody>
            {rows.map((m) => {
              const st = STATUS[m.lastStatus] ?? STATUS.never;
              return (
                <tr key={m.id} className="border-b border-border last:border-0 hover:bg-muted/30 align-top">
                  <td className="px-4 py-3 text-sm">
                    <div className="font-medium text-foreground inline-flex items-center gap-2">
                      <span className={`w-2 h-2 rounded-full ${m.online ? 'bg-success' : 'bg-muted-foreground/40'}`} />
                      {m.hostname || m.id}
                    </div>
                    {m.employees.length > 0 && <div className="text-xs text-muted-foreground">{m.employees.join(', ')}</div>}
                  </td>
                  <td className="px-4 py-3">
                    <span className={`px-2.5 py-1 rounded-full text-xs font-medium ${st.cls}`}>{st.label}</span>
                    {m.overdue && m.lastStatus !== 'never' && (
                      <div className="flex items-center gap-1 text-xs text-warning mt-1"><Clock className="w-3 h-3" /> Overdue</div>
                    )}
                    {m.lastError && (
                      <div className="text-[11px] text-muted-foreground mt-1 max-w-[240px] break-words" title={m.lastError}>
                        {m.lastError.length > 120 ? m.lastError.slice(0, 120) + '…' : m.lastError}
                      </div>
                    )}
                    {m.pendingCommand === 'backup_restore' && <div className="text-xs text-primary mt-1">Restore waiting for the PC…</div>}
                  </td>
                  <td className="px-4 py-3 text-sm text-muted-foreground" title={formatDateTime(m.lastBackupAt)}>
                    {m.lastBackupAt ? formatRelative(m.lastBackupAt) : '—'}
                  </td>
                  <td className="px-4 py-3 text-sm">{m.totalBytes ? formatBytes(m.totalBytes) : '—'}</td>
                  <td className="px-4 py-3 text-sm">{m.repoBytes ? formatBytes(m.repoBytes) : '—'}</td>
                  <td className="px-4 py-3 text-sm">{m.snapshotCount}</td>
                  <td className="px-4 py-3 whitespace-nowrap">
                    <BackupNowButton m={m} />
                    <button type="button" onClick={() => setFilters({ pc: m.id })} disabled={m.snapshotCount === 0}
                      className="inline-flex items-center gap-1 text-xs text-primary disabled:text-muted-foreground">
                      <FolderOpen className="w-3.5 h-3.5" /> Browse & restore
                    </button>
                  </td>
                </tr>
              );
            })}
            {!query.isLoading && rows.length === 0 && (
              <tr>
                <td colSpan={7} className="px-4 py-10 text-center text-sm text-muted-foreground">
                  <HardDrive className="w-6 h-6 mx-auto mb-2" />
                  No PC matches. PCs appear here once the tracker is installed and registered.
                </td>
              </tr>
            )}
          </tbody>
        </table>
      </div>

      <div ref={sentinelRef} className="h-8 flex items-center justify-center text-xs text-muted-foreground">
        {query.isFetchingNextPage && <Loader2 className="w-4 h-4 animate-spin" />}
        {!query.hasNextPage && rows.length > 0 && `Showing all ${pages?.[0]?.total ?? rows.length}`}
      </div>

      <SettingsDialog open={settingsOpen} onOpenChange={setSettingsOpen} initial={settings} />
      <SnapshotsDialog machine={openMachine} onClose={() => setFilters({ pc: '' })} />
    </div>
  );
}

export default function BackupsPage() {
  return (
    <Suspense fallback={<div className="flex justify-center py-16"><Loader2 className="w-6 h-6 animate-spin text-primary" /></div>}>
      <BackupsInner />
    </Suspense>
  );
}
