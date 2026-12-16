'use client';

import { Suspense, useEffect, useRef } from 'react';
import {
  Search, Loader2, ShieldCheck, RefreshCw, RotateCcw, XCircle, CheckCircle2, FolderOpen, MonitorCog, Clock,
} from 'lucide-react';
import { keepPreviousData, useInfiniteQuery, useQuery } from '@tanstack/react-query';
import {
  Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle,
} from '@/components/ui/dialog';
import {
  osUpdatesApi,
  type OsUpdateFile,
  type OsUpdateInstall,
  type OsUpdatePc,
  type OsUpdateState,
} from '@/lib/api';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { formatDateTime, formatRelative } from '@/lib/format';

const PER_PAGE = 30;

function formatBytes(n?: number | null): string {
  if (!n || n <= 0) return '0 B';
  const u = ['B', 'KB', 'MB', 'GB', 'TB'];
  const i = Math.min(u.length - 1, Math.floor(Math.log(n) / Math.log(1024)));
  return `${(n / 1024 ** i).toFixed(i === 0 ? 0 : 1)} ${u[i]}`;
}

const STATE: Record<OsUpdateState, { label: string; cls: string }> = {
  current: { label: 'Up to date', cls: 'bg-success/15 text-success' },
  behind: { label: 'Updating', cls: 'bg-primary/15 text-primary' },
  restart: { label: 'Restart needed', cls: 'bg-warning/15 text-warning' },
  failed: { label: 'Problem', cls: 'bg-destructive/15 text-destructive' },
  never: { label: 'No report yet', cls: 'bg-muted text-muted-foreground' },
};

const CHIPS: { key: string; label: string }[] = [
  { key: '', label: 'All' },
  { key: 'current', label: 'Up to date' },
  { key: 'behind', label: 'Updating' },
  { key: 'restart', label: 'Restart needed' },
  { key: 'failed', label: 'Problem' },
  { key: 'never', label: 'No report yet' },
];

const RESULT: Record<OsUpdateInstall['result'], { label: string; cls: string }> = {
  installed: { label: 'Installed', cls: 'text-success' },
  already_installed: { label: 'Already on the PC', cls: 'text-success' },
  not_applicable: { label: 'Not for this PC', cls: 'text-muted-foreground' },
  failed: { label: 'Failed', cls: 'text-destructive' },
};

/** Whole days since the PC's virus definitions were made; null = unknown. */
function definitionAgeDays(iso: string | null): number | null {
  if (!iso) return null;
  const ms = Date.now() - new Date(iso).getTime();
  return Number.isFinite(ms) ? Math.max(0, Math.floor(ms / 86_400_000)) : null;
}

// ─── Files on the server ────────────────────────────────────────────────────

function SourcePanel({ dir, files, settling, checkEveryMin }: {
  dir: string; files: OsUpdateFile[]; settling: number; checkEveryMin: number;
}) {
  const defender = files.filter((f) => f.kind === 'defender');
  const windows = files.filter((f) => f.kind === 'windows');
  return (
    <div className="bg-card rounded-xl border border-border p-4 space-y-3">
      <div className="flex items-center gap-2 text-sm font-semibold text-foreground">
        <FolderOpen className="w-4 h-4 text-primary" /> Update files on the server
      </div>
      <p className="text-xs text-muted-foreground">
        The PCs have no internet, so they take Windows and antivirus updates from this folder on the server:{' '}
        <code className="break-all">{dir}</code>. Copy Microsoft&apos;s files into it — nothing else is needed. Every PC
        asks for new files every {checkEveryMin} minutes, checks each file and installs it by itself.
      </p>
      <div className="grid md:grid-cols-2 gap-3 text-sm">
        <div className="border border-border rounded-lg p-3">
          <div className="font-medium text-foreground">Antivirus definitions</div>
          <div className="text-xs text-muted-foreground mb-2">
            Folder <code>defender</code> — file <code>mpam-fe.exe</code> from Microsoft (&quot;Microsoft Defender
            Antivirus definition update, 64-bit&quot;). Replace it with a new download as often as you can; daily is best.
          </div>
          {defender.length === 0 ? (
            <p className="text-xs text-warning">No definition file on the server yet.</p>
          ) : defender.map((f) => (
            <div key={f.id} className="flex items-center justify-between gap-3 text-xs py-1">
              <span className="font-mono break-all">{f.name}</span>
              <span className="text-muted-foreground whitespace-nowrap" title={formatDateTime(f.modifiedAt)}>
                {formatBytes(f.size)} · copied {formatRelative(f.modifiedAt)}
              </span>
            </div>
          ))}
        </div>
        <div className="border border-border rounded-lg p-3">
          <div className="font-medium text-foreground">Windows updates</div>
          <div className="text-xs text-muted-foreground mb-2">
            Folder <code>windows</code> — <code>.msu</code> files from the Microsoft Update Catalog. To give a file only to
            PCs on one Windows build, put it in a sub-folder named after the build (for example{' '}
            <code>windows\19045</code>). Windows itself skips an update that does not fit a PC.
          </div>
          {windows.length === 0 ? (
            <p className="text-xs text-muted-foreground">No Windows update file on the server yet.</p>
          ) : (
            <div className="max-h-40 overflow-y-auto">
              {windows.map((f) => (
                <div key={f.id} className="flex items-center justify-between gap-3 text-xs py-1">
                  <span className="break-all">
                    <span className="font-medium text-foreground">{f.kb || 'Update'}</span>{' '}
                    <span className="font-mono text-muted-foreground">{f.name}</span>
                  </span>
                  <span className="text-muted-foreground whitespace-nowrap">
                    {f.build ? `build ${f.build} · ` : ''}{formatBytes(f.size)}
                  </span>
                </div>
              ))}
            </div>
          )}
        </div>
      </div>
      {settling > 0 && (
        <p className="text-xs text-primary inline-flex items-center gap-1">
          <Loader2 className="w-3 h-3 animate-spin" /> {settling} file(s) still being copied — offered to the PCs in about a minute.
        </p>
      )}
    </div>
  );
}

// ─── One PC: what it did with each file ─────────────────────────────────────

function InstallsDialog({ pc, onClose }: { pc: OsUpdatePc | null; onClose: () => void }) {
  const q = useQuery({
    queryKey: ['os-update-installs', pc?.id],
    queryFn: () => osUpdatesApi.installs(pc!.id),
    enabled: !!pc,
  });
  const rows = q.data?.data ?? [];
  return (
    <Dialog open={!!pc} onOpenChange={(v) => !v && onClose()}>
      <DialogContent className="max-w-2xl">
        <DialogHeader>
          <DialogTitle>Updates on {pc?.hostname || pc?.id}</DialogTitle>
          <DialogDescription>
            {pc?.osVersion ? `Windows ${pc.osVersion}` : 'Windows version not reported yet'}
            {pc?.signatureVersion ? ` · antivirus definitions ${pc.signatureVersion}` : ''}
          </DialogDescription>
        </DialogHeader>
        {pc?.lastError && <p className="text-xs text-destructive break-words">{pc.lastError}</p>}
        {pc?.pendingReboot && (
          <p className="text-xs text-warning">
            Windows is waiting for a restart to finish an update. The PC is not restarted automatically — restart it
            between shifts.
          </p>
        )}
        <div className="border border-border rounded-lg max-h-[50vh] overflow-y-auto">
          {q.isLoading && <div className="flex justify-center py-8"><Loader2 className="w-5 h-5 animate-spin text-primary" /></div>}
          {q.isError && <p className="p-4 text-sm text-destructive">{(q.error as Error).message}</p>}
          {!q.isLoading && !q.isError && rows.length === 0 && (
            <p className="p-4 text-sm text-muted-foreground">This PC has not handled any update file yet.</p>
          )}
          <table className="w-full text-sm">
            <tbody>
              {rows.map((r) => {
                const res = RESULT[r.result] ?? RESULT.failed;
                return (
                  <tr key={r.sha256} className="border-b border-border last:border-0 align-top">
                    <td className="px-3 py-2">
                      <div className="font-medium text-foreground">
                        {r.kind === 'defender' ? 'Antivirus definitions' : r.kb || 'Windows update'}
                      </div>
                      <div className="text-[11px] font-mono text-muted-foreground break-all">{r.name}</div>
                    </td>
                    <td className="px-3 py-2">
                      <div className={`text-xs font-medium ${res.cls}`}>{res.label}</div>
                      {r.detail && <div className="text-[11px] text-muted-foreground break-words max-w-[280px]">{r.detail}</div>}
                    </td>
                    <td className="px-3 py-2 text-xs text-muted-foreground whitespace-nowrap" title={formatDateTime(r.updatedAt)}>
                      {formatRelative(r.updatedAt)}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      </DialogContent>
    </Dialog>
  );
}

// ─── Page ───────────────────────────────────────────────────────────────────

function OsUpdatesInner() {
  const [filters, setFilters] = useUrlQueryState(
    { search: {}, state: {}, pc: {} },
    { search: '', state: '', pc: '' },
    { debounceMs: 300 },
  );

  const query = useInfiniteQuery({
    queryKey: ['os-updates', filters.search, filters.state],
    queryFn: ({ pageParam }) =>
      osUpdatesApi.list({ search: filters.search || undefined, state: filters.state || undefined, page: pageParam, perPage: PER_PAGE }),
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
  const source = pages?.[0]?.source;
  const openPc = rows.find((r) => r.id === filters.pc) ?? null;
  const hasDefinitionFile = !!source?.files.some((f) => f.kind === 'defender');

  return (
    <div className="space-y-4 animate-fade-in">
      <div>
        <h1 className="text-xl font-display font-semibold text-foreground">Windows &amp; Antivirus Updates</h1>
        <p className="text-sm text-muted-foreground mt-1">
          Windows updates and Microsoft Defender virus definitions for PCs without internet, served from this server.
        </p>
      </div>

      <div className="grid grid-cols-2 lg:grid-cols-4 gap-4">
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-success"><CheckCircle2 className="w-4 h-4" /><span className="text-xs">Up to date</span></div>
          <p className="text-2xl font-display font-bold text-foreground mt-1">
            {summary?.current ?? 0}<span className="text-sm text-muted-foreground font-normal"> / {summary?.total ?? 0}</span>
          </p>
        </div>
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-primary"><ShieldCheck className="w-4 h-4" /><span className="text-xs">Have the newest definitions</span></div>
          <p className="text-2xl font-display font-bold text-foreground mt-1">
            {summary?.definitionsLatest ?? 0}
            {(summary?.definitionsOld ?? 0) > 0 && (
              <span className="text-sm text-warning font-normal"> · {summary?.definitionsOld} older than 7 days</span>
            )}
          </p>
        </div>
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-warning"><RotateCcw className="w-4 h-4" /><span className="text-xs">Restart needed</span></div>
          <p className="text-2xl font-display font-bold text-foreground mt-1">{summary?.restart ?? 0}</p>
        </div>
        <div className="bg-card rounded-xl border border-border p-4">
          <div className="flex items-center gap-2 text-destructive"><XCircle className="w-4 h-4" /><span className="text-xs">Problem</span></div>
          <p className="text-2xl font-display font-bold text-foreground mt-1">{summary?.failed ?? 0}</p>
        </div>
      </div>

      {source && <SourcePanel dir={source.dir} files={source.files} settling={source.settling} checkEveryMin={source.checkEveryMin} />}

      <div className="flex flex-wrap items-center gap-2">
        <div className="flex items-center bg-card border border-border rounded-lg px-3 py-2 gap-2 w-full sm:max-w-xs">
          <Search className="w-4 h-4 text-muted-foreground" />
          <input value={filters.search} onChange={(e) => setFilters({ search: e.target.value })}
            placeholder="Search PC or employee..."
            className="bg-transparent border-none outline-none text-sm flex-1 text-foreground placeholder:text-muted-foreground" />
        </div>
        {CHIPS.map((c) => (
          <button key={c.key || 'all'} type="button" onClick={() => setFilters({ state: c.key })}
            className={`px-3 py-1.5 rounded-full text-xs font-medium border ${
              filters.state === c.key ? 'bg-primary text-primary-foreground border-primary' : 'bg-card text-muted-foreground border-border hover:bg-muted/40'
            }`}>
            {c.label}
          </button>
        ))}
      </div>

      {query.isLoading && <div className="flex justify-center py-12"><Loader2 className="w-6 h-6 animate-spin text-primary" /></div>}
      {query.isError && <p className="text-sm text-destructive">{(query.error as Error).message || 'Failed to load the PCs'}</p>}

      <div className="bg-card rounded-xl border border-border overflow-x-auto">
        <table className="w-full min-w-[900px]">
          <thead>
            <tr className="border-b border-border">
              {['PC', 'Status', 'Windows', 'Antivirus definitions', 'Windows updates', 'Last report'].map((h) => (
                <th key={h} className="text-left px-4 py-3 text-sm font-semibold text-muted-foreground">{h}</th>
              ))}
            </tr>
          </thead>
          <tbody>
            {rows.map((m) => {
              const st = STATE[m.state] ?? STATE.never;
              const age = definitionAgeDays(m.signatureUpdatedAt);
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
                    {m.state === 'never' && (
                      <div className="text-[11px] text-muted-foreground mt-1 max-w-[220px]">
                        Needs the tracker version that has this feature, and the PC online.
                      </div>
                    )}
                    {m.lastError && (
                      <div className="text-[11px] text-muted-foreground mt-1 max-w-[240px] break-words" title={m.lastError}>
                        {m.lastError.length > 120 ? m.lastError.slice(0, 120) + '…' : m.lastError}
                      </div>
                    )}
                  </td>
                  <td className="px-4 py-3 text-sm text-muted-foreground">{m.osVersion || '—'}</td>
                  <td className="px-4 py-3 text-sm">
                    {m.signatureVersion ? (
                      <>
                        <div className="text-foreground">{m.signatureVersion}</div>
                        <div className={`text-xs ${age !== null && age > 7 ? 'text-warning' : 'text-muted-foreground'}`}
                          title={formatDateTime(m.signatureUpdatedAt)}>
                          {age === null ? 'age unknown' : age === 0 ? 'made today' : `${age} day(s) old`}
                          {hasDefinitionFile && (m.defenderCurrent ? ' · has the server file' : ' · server file not installed yet')}
                        </div>
                      </>
                    ) : '—'}
                  </td>
                  <td className="px-4 py-3 text-sm">
                    <div className="text-foreground">{m.installedUpdates} installed</div>
                    <div className="text-xs text-muted-foreground">
                      {m.pendingUpdates > 0 && <span className="inline-flex items-center gap-1 mr-2"><RefreshCw className="w-3 h-3" /> {m.pendingUpdates} waiting</span>}
                      {m.failedUpdates > 0 && <span className="text-destructive mr-2">{m.failedUpdates} failed</span>}
                      {m.pendingReboot && <span className="text-warning inline-flex items-center gap-1"><Clock className="w-3 h-3" /> restart needed</span>}
                    </div>
                    <button type="button" onClick={() => setFilters({ pc: m.id })} disabled={m.state === 'never'}
                      className="mt-1 text-xs text-primary disabled:text-muted-foreground">
                      Details
                    </button>
                  </td>
                  <td className="px-4 py-3 text-sm text-muted-foreground" title={formatDateTime(m.reportedAt)}>
                    {m.reportedAt ? formatRelative(m.reportedAt) : '—'}
                  </td>
                </tr>
              );
            })}
            {!query.isLoading && rows.length === 0 && (
              <tr>
                <td colSpan={6} className="px-4 py-10 text-center text-sm text-muted-foreground">
                  <MonitorCog className="w-6 h-6 mx-auto mb-2" />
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

      <InstallsDialog pc={openPc} onClose={() => setFilters({ pc: '' })} />
    </div>
  );
}

export default function OsUpdatesPage() {
  return (
    <Suspense fallback={<div className="flex justify-center py-16"><Loader2 className="w-6 h-6 animate-spin text-primary" /></div>}>
      <OsUpdatesInner />
    </Suspense>
  );
}
