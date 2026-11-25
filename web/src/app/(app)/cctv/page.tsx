'use client';

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Building2, Cctv, Copy, Edit2, Eye, HardDrive, Layers, Loader2, Plus, Search, Trash2, Video, Wifi,
} from 'lucide-react';
import { CctvLiveTile } from '@/components/control-room/CctvLiveTile';
import { toast } from 'sonner';
import { Dialog, DialogContent, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import {
  AlertDialog, AlertDialogAction, AlertDialogCancel, AlertDialogContent, AlertDialogDescription,
  AlertDialogFooter, AlertDialogHeader, AlertDialogTitle,
} from '@/components/ui/alert-dialog';
import { TimezoneCombobox } from '@/components/TimezoneCombobox';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { formatRelative } from '@/lib/format';
import {
  cctvApi,
  cctvLiveApi,
  type CctvCamera, type CctvCameraPayload, type CctvNvr, type CctvNvrPayload,
  type CctvSite, type CctvSitePayload, type CctvStatus, type CctvVendor,
} from '@/lib/api';

const inputCls = 'w-full border border-border rounded-lg px-3 py-2 text-sm bg-background text-foreground';
const btnPrimary =
  'gradient-primary text-primary-foreground px-3 py-2 rounded-lg text-sm font-medium flex items-center gap-2 hover:opacity-90 transition-opacity disabled:opacity-50';
const iconBtn = 'p-1.5 rounded hover:bg-muted transition-colors disabled:opacity-40';

const VENDOR_LABEL: Record<CctvVendor, string> = { hikvision: 'Hikvision', dahua: 'Dahua', uniview: 'Uniview' };

const STATUS_STYLE: Record<CctvStatus, { label: string; cls: string }> = {
  online: { label: 'Online', cls: 'bg-emerald-500/15 text-emerald-600 dark:text-emerald-400' },
  offline: { label: 'Offline', cls: 'bg-red-500/15 text-red-600 dark:text-red-400' },
  auth_failed: { label: 'Auth failed', cls: 'bg-amber-500/15 text-amber-600 dark:text-amber-400' },
  not_found: { label: 'No stream', cls: 'bg-orange-500/15 text-orange-600 dark:text-orange-400' },
  error: { label: 'Error', cls: 'bg-red-500/15 text-red-600 dark:text-red-400' },
  unknown: { label: 'Not checked', cls: 'bg-muted text-muted-foreground' },
};

function StatusBadge({ status, title }: { status: CctvStatus; title?: string }) {
  const s = STATUS_STYLE[status] ?? STATUS_STYLE.unknown;
  return (
    <span title={title || undefined} className={`inline-flex items-center rounded-full px-2 py-0.5 text-[11px] font-medium ${s.cls}`}>
      {s.label}
    </span>
  );
}

function errMsg(err: unknown) {
  return err instanceof Error ? err.message : String(err);
}

function testToast(name: string, r: { status: CctvStatus; codec?: string; latencyMs: number; error?: string }) {
  if (r.status === 'online') {
    toast.success(`${name}: stream OK`, { description: `${r.codec || 'video'} · ${r.latencyMs} ms` });
  } else {
    toast.error(`${name}: ${STATUS_STYLE[r.status]?.label ?? r.status}`, { description: r.error });
  }
}

export default function CctvPage() {
  return (
    <Suspense
      fallback={
        <div className="flex items-center justify-center min-h-[400px]">
          <Loader2 className="w-8 h-8 animate-spin text-primary" />
        </div>
      }
    >
      <CctvInner />
    </Suspense>
  );
}

function CctvInner() {
  const qc = useQueryClient();
  const [filters, setFilters] = useUrlQueryState(
    { site: {}, nvr: {}, q: {}, status: {} },
    { site: '', nvr: '', q: '', status: '' },
  );
  const siteId = Number(filters.site) || 0;
  const nvrId = Number(filters.nvr) || 0;

  const [searchInput, setSearchInput] = useState(filters.q);
  useEffect(() => setSearchInput(filters.q), [filters.q]);
  useEffect(() => {
    const t = setTimeout(() => {
      if (searchInput !== filters.q) setFilters({ q: searchInput });
    }, 400);
    return () => clearTimeout(t);
  }, [searchInput, filters.q, setFilters]);

  const invalidateAll = () => qc.invalidateQueries({ queryKey: ['cctv'] });

  const summary = useQuery({ queryKey: ['cctv', 'summary'], queryFn: cctvApi.summary, refetchInterval: 30_000 });
  const sitesQ = useQuery({ queryKey: ['cctv', 'sites'], queryFn: cctvApi.listSites });
  const nvrsQ = useQuery({
    queryKey: ['cctv', 'nvrs', siteId],
    queryFn: () => cctvApi.listNvrs(siteId),
    enabled: siteId > 0,
    refetchInterval: 30_000,
  });
  const sites = sitesQ.data?.sites ?? [];
  const nvrs = nvrsQ.data?.nvrs ?? [];
  const selectedSite = sites.find((s) => s.id === siteId);
  const selectedNvr = nvrs.find((n) => n.id === nvrId);

  // Pick the first site once loaded so the page never opens empty.
  useEffect(() => {
    if (!siteId && sites.length > 0) setFilters({ site: String(sites[0].id), nvr: '' });
  }, [siteId, sites, setFilters]);

  const camerasQ = useInfiniteQuery({
    queryKey: ['cctv', 'cameras', siteId, nvrId, filters.status, filters.q],
    queryFn: ({ pageParam }) =>
      cctvApi.listCameras({
        siteId: siteId || undefined, nvrId: nvrId || undefined,
        status: filters.status || undefined, search: filters.q || undefined,
        page: pageParam, perPage: 50,
      }),
    initialPageParam: 1,
    getNextPageParam: (last) => (last.page < last.totalPages ? last.page + 1 : undefined),
    enabled: siteId > 0,
    refetchInterval: 30_000,
  });
  const cameras = camerasQ.data?.pages.flatMap((p) => p.data) ?? [];
  const cameraTotal = camerasQ.data?.pages[0]?.total ?? 0;

  const sentinel = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const el = sentinel.current;
    if (!el) return;
    const io = new IntersectionObserver(
      (entries) => {
        if (entries[0].isIntersecting && camerasQ.hasNextPage && !camerasQ.isFetchingNextPage) camerasQ.fetchNextPage();
      },
      { rootMargin: '300px' },
    );
    io.observe(el);
    return () => io.disconnect();
  }, [camerasQ]);

  // ── Dialog state ──
  const [siteDialog, setSiteDialog] = useState<{ edit?: CctvSite } | null>(null);
  const [nvrDialog, setNvrDialog] = useState<{ edit?: CctvNvr } | null>(null);
  const [camDialog, setCamDialog] = useState<{ edit?: CctvCamera; bulkFor?: number } | null>(null);
  const [preview, setPreview] = useState<CctvCamera | null>(null);
  const [confirm, setConfirm] = useState<{ title: string; body: string; run: () => Promise<unknown> } | null>(null);
  const [testing, setTesting] = useState<string | null>(null);

  const runTest = async (key: string, name: string, fn: () => Promise<{ status: CctvStatus; latencyMs: number; codec?: string; error?: string }>) => {
    setTesting(key);
    try {
      testToast(name, await fn());
      invalidateAll();
    } catch (e) {
      toast.error('Test failed', { description: errMsg(e) });
    } finally {
      setTesting(null);
    }
  };

  const s = summary.data;

  return (
    <div className="space-y-4 animate-fade-in">
      <div className="flex flex-wrap items-end justify-between gap-3">
        <div>
          <h1 className="font-display text-xl font-bold text-foreground flex items-center gap-2">
            <Cctv className="w-5 h-5" /> CCTV — Sites, NVRs &amp; Cameras
          </h1>
          <p className="text-sm text-muted-foreground">
            The server connects to each stream over RTSP (port 554, TCP) to test it and checks every camera in the background.
          </p>
        </div>
      </div>

      <div className="grid grid-cols-3 md:grid-cols-6 gap-3">
        {[
          ['Sites', s?.sites, ''],
          ['NVRs', s?.nvrs, ''],
          ['Cameras', s?.cameras, ''],
          ['Online', s?.online, 'text-emerald-600 dark:text-emerald-400'],
          ['Offline', s?.offline, 'text-red-600 dark:text-red-400'],
          ['Auth failed', s?.authFailed, 'text-amber-600 dark:text-amber-400'],
        ].map(([label, value, cls]) => (
          <div key={label as string} className="bg-card rounded-xl border border-border p-3 shadow-card">
            <p className="text-xs text-muted-foreground">{label}</p>
            <p className={`text-xl font-bold font-display ${cls}`}>{value ?? '—'}</p>
          </div>
        ))}
      </div>

      <div className="grid grid-cols-1 lg:grid-cols-[260px_1fr] gap-4">
        {/* ── Sites ── */}
        <div className="bg-card rounded-xl border border-border shadow-card p-3 space-y-2 h-fit">
          <div className="flex items-center justify-between">
            <h2 className="text-sm font-semibold text-foreground">Sites</h2>
            <button className={btnPrimary + ' !px-2 !py-1 text-xs'} onClick={() => setSiteDialog({})}>
              <Plus className="w-3.5 h-3.5" /> Add
            </button>
          </div>
          {sitesQ.isLoading && <Loader2 className="w-5 h-5 animate-spin text-primary mx-auto" />}
          {sitesQ.error && <p className="text-xs text-destructive">{errMsg(sitesQ.error)}</p>}
          {!sitesQ.isLoading && sites.length === 0 && (
            <p className="text-xs text-muted-foreground py-4 text-center">No sites yet. Add the first location.</p>
          )}
          {sites.map((site) => (
            <div
              key={site.id}
              onClick={() => setFilters({ site: String(site.id), nvr: '' })}
              className={`group cursor-pointer rounded-lg border px-3 py-2 transition-colors ${
                site.id === siteId ? 'border-primary bg-primary/5' : 'border-transparent hover:bg-muted'
              }`}
            >
              <div className="flex items-start justify-between gap-2">
                <div className="min-w-0">
                  <p className="text-sm font-medium text-foreground truncate flex items-center gap-1.5">
                    <Building2 className="w-3.5 h-3.5 shrink-0 text-muted-foreground" /> {site.name}
                  </p>
                  <p className="text-[11px] text-muted-foreground">
                    {site.nvrCount} NVR · {site.onlineCount}/{site.cameraCount} cameras online
                  </p>
                </div>
                <div className="flex opacity-0 group-hover:opacity-100 transition-opacity">
                  <button className={iconBtn} onClick={(e) => { e.stopPropagation(); setSiteDialog({ edit: site }); }}>
                    <Edit2 className="w-3.5 h-3.5 text-muted-foreground" />
                  </button>
                  <button
                    className={iconBtn}
                    onClick={(e) => {
                      e.stopPropagation();
                      setConfirm({
                        title: `Delete site "${site.name}"?`,
                        body: `Its ${site.nvrCount} NVR(s) and ${site.cameraCount} camera(s) are removed too.`,
                        run: async () => {
                          await cctvApi.deleteSite(site.id);
                          if (site.id === siteId) setFilters({ site: '', nvr: '' });
                        },
                      });
                    }}
                  >
                    <Trash2 className="w-3.5 h-3.5 text-destructive" />
                  </button>
                </div>
              </div>
            </div>
          ))}
        </div>

        <div className="space-y-4 min-w-0">
          {/* ── NVRs ── */}
          <div className="bg-card rounded-xl border border-border shadow-card p-3 space-y-3">
            <div className="flex items-center justify-between">
              <h2 className="text-sm font-semibold text-foreground">
                NVRs {selectedSite ? <span className="text-muted-foreground font-normal">· {selectedSite.name}</span> : null}
              </h2>
              <button className={btnPrimary + ' !px-2 !py-1 text-xs'} disabled={!siteId} onClick={() => setNvrDialog({})}>
                <Plus className="w-3.5 h-3.5" /> Add NVR
              </button>
            </div>
            {!siteId && <p className="text-xs text-muted-foreground">Select or add a site first.</p>}
            {nvrsQ.isLoading && siteId > 0 && <Loader2 className="w-5 h-5 animate-spin text-primary" />}
            {siteId > 0 && !nvrsQ.isLoading && nvrs.length === 0 && (
              <p className="text-xs text-muted-foreground">No NVRs at this site yet.</p>
            )}
            <div className="grid grid-cols-1 xl:grid-cols-2 gap-3">
              {nvrs.map((nvr) => (
                <div
                  key={nvr.id}
                  onClick={() => setFilters({ nvr: nvr.id === nvrId ? '' : String(nvr.id) })}
                  className={`cursor-pointer rounded-lg border p-3 transition-colors ${
                    nvr.id === nvrId ? 'border-primary bg-primary/5' : 'border-border hover:bg-muted/50'
                  }`}
                >
                  <div className="flex items-start justify-between gap-2">
                    <div className="min-w-0">
                      <p className="text-sm font-semibold text-foreground flex items-center gap-1.5">
                        <HardDrive className="w-4 h-4 text-muted-foreground" /> {nvr.name}
                        <StatusBadge status={nvr.status} title={nvr.lastError} />
                      </p>
                      <p className="text-xs text-muted-foreground mt-0.5">
                        {nvr.host} · {nvr.status === 'unknown' ? 'URL style not detected yet' : `${VENDOR_LABEL[nvr.vendor] ?? nvr.vendor} URL style`} ·{' '}
                        {nvr.onlineCount}/{nvr.cameraCount} online
                      </p>
                      <p className="text-[11px] text-muted-foreground font-mono truncate mt-0.5" title={nvr.sampleRtspUrl}>
                        {nvr.sampleRtspUrl}
                      </p>
                      {nvr.lastCheckedAt && (
                        <p className="text-[11px] text-muted-foreground">checked {formatRelative(nvr.lastCheckedAt)}</p>
                      )}
                    </div>
                    <div className="flex shrink-0" onClick={(e) => e.stopPropagation()}>
                      <button
                        title="Test connection (channel 1)"
                        className={iconBtn}
                        disabled={testing === `nvr-${nvr.id}`}
                        onClick={() => runTest(`nvr-${nvr.id}`, nvr.name, () => cctvApi.testNvr(nvr.id))}
                      >
                        {testing === `nvr-${nvr.id}` ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <Wifi className="w-3.5 h-3.5 text-muted-foreground" />}
                      </button>
                      <button title="Edit" className={iconBtn} onClick={() => setNvrDialog({ edit: nvr })}>
                        <Edit2 className="w-3.5 h-3.5 text-muted-foreground" />
                      </button>
                      <button
                        title="Delete"
                        className={iconBtn}
                        onClick={() =>
                          setConfirm({
                            title: `Delete NVR "${nvr.name}"?`,
                            body: `Its ${nvr.cameraCount} camera(s) are removed too.`,
                            run: async () => {
                              await cctvApi.deleteNvr(nvr.id);
                              if (nvr.id === nvrId) setFilters({ nvr: '' });
                            },
                          })
                        }
                      >
                        <Trash2 className="w-3.5 h-3.5 text-destructive" />
                      </button>
                    </div>
                  </div>
                </div>
              ))}
            </div>
          </div>

          {/* ── Cameras ── */}
          <div className="bg-card rounded-xl border border-border shadow-card p-3 space-y-3">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <h2 className="text-sm font-semibold text-foreground">
                Cameras{' '}
                <span className="text-muted-foreground font-normal">
                  · {selectedNvr ? selectedNvr.name : selectedSite ? `all NVRs at ${selectedSite.name}` : ''} ({cameraTotal})
                </span>
              </h2>
              <div className="flex flex-wrap items-center gap-2">
                <div className="relative">
                  <Search className="w-3.5 h-3.5 absolute left-2.5 top-1/2 -translate-y-1/2 text-muted-foreground" />
                  <input
                    value={searchInput}
                    onChange={(e) => setSearchInput(e.target.value)}
                    placeholder="Search cameras"
                    className={inputCls + ' !w-48 pl-8 !py-1.5'}
                  />
                </div>
                <select
                  value={filters.status}
                  onChange={(e) => setFilters({ status: e.target.value })}
                  className={inputCls + ' !w-36 !py-1.5'}
                >
                  <option value="">All statuses</option>
                  {(Object.keys(STATUS_STYLE) as CctvStatus[]).map((k) => (
                    <option key={k} value={k}>{STATUS_STYLE[k].label}</option>
                  ))}
                </select>
                <button className={btnPrimary + ' !px-2 !py-1.5 text-xs'} disabled={nvrs.length === 0} onClick={() => setCamDialog({})}>
                  <Plus className="w-3.5 h-3.5" /> Add camera
                </button>
              </div>
            </div>

            <div className="overflow-x-auto">
              <table className="w-full text-sm">
                <thead>
                  <tr className="text-left text-xs text-muted-foreground border-b border-border">
                    <th className="py-2 pr-3 font-medium">Camera</th>
                    <th className="py-2 pr-3 font-medium">NVR / Channel</th>
                    <th className="py-2 pr-3 font-medium">Status</th>
                    <th className="py-2 pr-3 font-medium">RTSP URL</th>
                    <th className="py-2 pr-3 font-medium">Checked</th>
                    <th className="py-2 font-medium text-right">Actions</th>
                  </tr>
                </thead>
                <tbody>
                  {cameras.map((cam) => (
                    <tr key={cam.id} className="border-b border-border/60 hover:bg-muted/40">
                      <td className="py-2 pr-3">
                        <p className="font-medium text-foreground">{cam.name}</p>
                      </td>
                      <td className="py-2 pr-3 text-xs text-muted-foreground">
                        {cam.nvrName}
                        <br />
                        {`ch ${cam.channel} · ${cam.stream}`}
                      </td>
                      <td className="py-2 pr-3">
                        <StatusBadge status={cam.status} title={cam.lastError} />
                        <p className="text-[11px] text-muted-foreground mt-0.5">
                          {[cam.codec, cam.audioCodec, cam.lastLatencyMs != null ? `${cam.lastLatencyMs} ms` : '']
                            .filter(Boolean)
                            .join(' · ')}
                        </p>
                        {cam.status !== 'online' && cam.lastError && (
                          <p className="text-[11px] text-destructive max-w-[220px] truncate" title={cam.lastError}>{cam.lastError}</p>
                        )}
                      </td>
                      <td className="py-2 pr-3 max-w-[280px]">
                        <div className="flex items-center gap-1">
                          <span className="font-mono text-[11px] text-muted-foreground truncate" title={cam.rtspUrl}>
                            {cam.rtspUrl}
                          </span>
                          <button
                            className={iconBtn}
                            title="Copy URL (password masked)"
                            onClick={() => navigator.clipboard.writeText(cam.rtspUrl).then(() => toast.success('URL copied'))}
                          >
                            <Copy className="w-3 h-3 text-muted-foreground" />
                          </button>
                        </div>
                      </td>
                      <td className="py-2 pr-3 text-xs text-muted-foreground whitespace-nowrap">
                        {cam.lastCheckedAt ? formatRelative(cam.lastCheckedAt) : '—'}
                      </td>
                      <td className="py-2 text-right whitespace-nowrap">
                        <button
                          title="Preview live video"
                          className={iconBtn}
                          onClick={() => setPreview(cam)}
                        >
                          <Eye className="w-3.5 h-3.5 text-muted-foreground" />
                        </button>
                        <button
                          title="Test stream"
                          className={iconBtn}
                          disabled={testing === `cam-${cam.id}`}
                          onClick={() => runTest(`cam-${cam.id}`, cam.name, () => cctvApi.testCamera(cam.id))}
                        >
                          {testing === `cam-${cam.id}` ? <Loader2 className="w-3.5 h-3.5 animate-spin" /> : <Wifi className="w-3.5 h-3.5 text-muted-foreground" />}
                        </button>
                        <button title="Edit" className={iconBtn} onClick={() => setCamDialog({ edit: cam })}>
                          <Edit2 className="w-3.5 h-3.5 text-muted-foreground" />
                        </button>
                        <button
                          title="Delete"
                          className={iconBtn}
                          onClick={() =>
                            setConfirm({ title: `Delete camera "${cam.name}"?`, body: 'The camera is removed from this NVR.', run: () => cctvApi.deleteCamera(cam.id) })
                          }
                        >
                          <Trash2 className="w-3.5 h-3.5 text-destructive" />
                        </button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
              {camerasQ.isLoading && siteId > 0 && <Loader2 className="w-5 h-5 animate-spin text-primary mx-auto my-4" />}
              {!camerasQ.isLoading && siteId > 0 && cameras.length === 0 && (
                <p className="text-xs text-muted-foreground text-center py-6">
                  No cameras yet. Use Add camera → Bulk to add a range of NVR channels at once.
                </p>
              )}
              <div ref={sentinel} />
              {camerasQ.isFetchingNextPage && <p className="text-xs text-muted-foreground text-center py-2">Loading more…</p>}
              {!camerasQ.hasNextPage && cameras.length > 0 && (
                <p className="text-xs text-muted-foreground text-center py-2">Showing all {cameraTotal}</p>
              )}
            </div>
          </div>
        </div>
      </div>

      {siteDialog && (
        <SiteDialog
          edit={siteDialog.edit}
          onClose={() => setSiteDialog(null)}
          onSaved={(site) => {
            invalidateAll();
            if (!siteDialog.edit) setFilters({ site: String(site.id), nvr: '' });
          }}
        />
      )}
      {nvrDialog && (
        <NvrDialog
          edit={nvrDialog.edit}
          sites={sites}
          defaultSiteId={siteId}
          onClose={() => setNvrDialog(null)}
          onSaved={(nvr) => {
            invalidateAll();
            if (!nvrDialog.edit) setCamDialog({ bulkFor: nvr.id });
          }}
        />
      )}
      {camDialog && (
        <CameraDialog
          edit={camDialog.edit}
          nvrs={nvrs}
          defaultNvrId={camDialog.bulkFor || nvrId || nvrs[0]?.id || 0}
          defaultMode={camDialog.edit ? 'single' : 'bulk'}
          onClose={() => setCamDialog(null)}
          onSaved={invalidateAll}
        />
      )}
      {preview && <PreviewDialog camera={preview} onClose={() => setPreview(null)} />}

      <AlertDialog open={!!confirm} onOpenChange={(o) => !o && setConfirm(null)}>
        <AlertDialogContent className="bg-card">
          <AlertDialogHeader>
            <AlertDialogTitle>{confirm?.title}</AlertDialogTitle>
            <AlertDialogDescription>{confirm?.body}</AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel>Cancel</AlertDialogCancel>
            <AlertDialogAction
              className="bg-destructive text-destructive-foreground hover:bg-destructive/90"
              onClick={async () => {
                if (!confirm) return;
                try {
                  await confirm.run();
                  toast.success('Deleted');
                  invalidateAll();
                } catch (e) {
                  toast.error('Delete failed', { description: errMsg(e) });
                }
              }}
            >
              Delete
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </div>
  );
}

// ── Dialogs ──────────────────────────────────────────────────────────────

function Field({ label, hint, children }: { label: string; hint?: string; children: React.ReactNode }) {
  return (
    <label className="block space-y-1">
      <span className="text-xs font-medium text-foreground">{label}</span>
      {children}
      {hint && <span className="block text-[11px] text-muted-foreground">{hint}</span>}
    </label>
  );
}

function SiteDialog({ edit, onClose, onSaved }: { edit?: CctvSite; onClose: () => void; onSaved: (s: CctvSite) => void }) {
  const [form, setForm] = useState<CctvSitePayload>({
    name: edit?.name ?? '', address: edit?.address ?? '', timezone: edit ? edit.timezone : 'Asia/Karachi', notes: edit?.notes ?? '',
  });
  const save = useMutation({
    mutationFn: () => (edit ? cctvApi.updateSite(edit.id, form) : cctvApi.createSite(form)),
    onSuccess: (s) => {
      toast.success(edit ? 'Site updated' : 'Site created');
      onSaved(s);
      onClose();
    },
    onError: (e) => toast.error('Could not save site', { description: errMsg(e) }),
  });
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()}>
      <DialogContent className="bg-card">
        <DialogHeader><DialogTitle className="font-display">{edit ? 'Edit site' : 'Add site'}</DialogTitle></DialogHeader>
        <div className="space-y-3">
          <Field label="Name *"><input className={inputCls} value={form.name} onChange={(e) => setForm({ ...form, name: e.target.value })} placeholder="Head office" /></Field>
          <Field label="Address"><input className={inputCls} value={form.address} onChange={(e) => setForm({ ...form, address: e.target.value })} /></Field>
          <Field label="Timezone"><TimezoneCombobox value={form.timezone ?? ''} onChange={(tz) => setForm({ ...form, timezone: tz })} /></Field>
          <Field label="Notes"><textarea className={inputCls} rows={2} value={form.notes} onChange={(e) => setForm({ ...form, notes: e.target.value })} /></Field>
          <button className={btnPrimary + ' w-full justify-center'} disabled={!form.name.trim() || save.isPending} onClick={() => save.mutate()}>
            {save.isPending ? 'Saving…' : 'Save'}
          </button>
        </div>
      </DialogContent>
    </Dialog>
  );
}

function NvrDialog({
  edit, sites, defaultSiteId, onClose, onSaved,
}: { edit?: CctvNvr; sites: CctvSite[]; defaultSiteId: number; onClose: () => void; onSaved: (n: CctvNvr) => void }) {
  const [form, setForm] = useState<CctvNvrPayload>({
    siteId: edit?.siteId ?? defaultSiteId,
    name: edit?.name ?? '',
    host: edit?.host ?? '',
    username: edit?.username ?? 'admin',
    notes: edit?.notes ?? '',
  });
  const [password, setPassword] = useState('');
  const [clearPassword, setClearPassword] = useState(false);

  const save = useMutation({
    mutationFn: () => {
      const body: CctvNvrPayload = { ...form };
      if (clearPassword) body.password = '';
      else if (password || !edit) body.password = password;
      return edit ? cctvApi.updateNvr(edit.id, body) : cctvApi.createNvr(body);
    },
    onSuccess: (n) => {
      if (n.status === 'online') {
        toast.success(edit ? 'NVR updated - connected' : 'NVR added - connected', { description: edit ? undefined : 'Now add its cameras.' });
      } else {
        toast.warning(edit ? 'NVR updated' : 'NVR added', {
          description: `Connection check: ${STATUS_STYLE[n.status]?.label ?? n.status}${n.lastError ? ` (${n.lastError})` : ''}`,
        });
      }
      onSaved(n);
      onClose();
    },
    onError: (e) => toast.error('Could not save NVR', { description: errMsg(e) }),
  });

  return (
    <Dialog open onOpenChange={(o) => !o && !save.isPending && onClose()}>
      <DialogContent className="bg-card max-w-lg max-h-[90vh] overflow-y-auto">
        <DialogHeader><DialogTitle className="font-display">{edit ? 'Edit NVR' : 'Add NVR'}</DialogTitle></DialogHeader>
        <div className="grid grid-cols-2 gap-3">
          <Field label="Site *">
            <select className={inputCls} value={form.siteId} onChange={(e) => setForm({ ...form, siteId: Number(e.target.value) })}>
              {sites.map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}
            </select>
          </Field>
          <Field label="Name *">
            <input className={inputCls} value={form.name} onChange={(e) => setForm({ ...form, name: e.target.value })} placeholder="NVR Ground floor" />
          </Field>
          <div className="col-span-2">
            <Field label="Host / IP *" hint="The server connects on RTSP port 554 over TCP and detects the NVR's URL style (Hikvision, Dahua or Uniview).">
              <input className={inputCls} value={form.host} onChange={(e) => setForm({ ...form, host: e.target.value })} placeholder="192.168.1.64" />
            </Field>
          </div>
          <Field label="Username">
            <input className={inputCls} value={form.username} autoComplete="off" onChange={(e) => setForm({ ...form, username: e.target.value })} />
          </Field>
          <Field label="Password" hint={edit?.hasPassword ? 'Leave empty to keep the saved password' : 'Stored encrypted on the server; never shown again'}>
            <input
              type="password"
              className={inputCls}
              value={password}
              autoComplete="new-password"
              disabled={clearPassword}
              onChange={(e) => setPassword(e.target.value)}
              placeholder={edit?.hasPassword ? '(saved)' : ''}
            />
            {edit?.hasPassword && (
              <span className="flex items-center gap-1.5 text-[11px] text-muted-foreground mt-1">
                <input type="checkbox" checked={clearPassword} onChange={(e) => setClearPassword(e.target.checked)} /> Remove saved password
              </span>
            )}
          </Field>
          <div className="col-span-2">
            <Field label="Notes">
              <textarea className={inputCls} rows={2} value={form.notes} onChange={(e) => setForm({ ...form, notes: e.target.value })} />
            </Field>
          </div>
        </div>
        <button
          className={btnPrimary + ' w-full justify-center mt-2'}
          disabled={!form.name.trim() || !form.host.trim() || !form.siteId || save.isPending}
          onClick={() => save.mutate()}
        >
          {save.isPending ? <><Loader2 className="w-4 h-4 animate-spin" /> Saving and connecting...</> : 'Save'}
        </button>
      </DialogContent>
    </Dialog>
  );
}

type CameraMode = 'bulk' | 'single';

function CameraDialog({
  edit, nvrs, defaultNvrId, defaultMode, onClose, onSaved,
}: {
  edit?: CctvCamera;
  nvrs: CctvNvr[];
  defaultNvrId: number;
  defaultMode: CameraMode;
  onClose: () => void;
  onSaved: () => void;
}) {
  const [mode, setMode] = useState<CameraMode>(edit ? 'single' : defaultMode);
  const [nvrId, setNvrId] = useState(edit?.nvrId ?? defaultNvrId);
  // Cameras always use the NVR's main (full quality) stream.
  const stream = 'main' as const;
  // single
  const [name, setName] = useState(edit?.name ?? '');
  const [channel, setChannel] = useState(edit?.channel ?? 1);
  const [notes, setNotes] = useState(edit?.notes ?? '');
  // bulk
  const [from, setFrom] = useState(1);
  const [to, setTo] = useState(4);

  const nvr = nvrs.find((n) => n.id === nvrId);
  const rangeOk = from >= 1 && to >= from && to <= 256;
  const count = rangeOk ? to - from + 1 : 0;

  const save = useMutation({
    mutationFn: async () => {
      if (mode === 'bulk') {
        const r = await cctvApi.createCamerasBulk({ nvrId, channelFrom: from, channelTo: to, stream });
        if (r.created === 0) return `No new cameras: channels ${from} to ${to} already exist`;
        return `${r.created} camera(s) added${r.skipped ? `, ${r.skipped} already existed` : ''}`;
      }
      const body: CctvCameraPayload = { nvrId, name, channel, stream, notes };
      if (edit) await cctvApi.updateCamera(edit.id, body);
      else await cctvApi.createCamera(body);
      return edit ? 'Camera updated' : 'Camera added';
    },
    onSuccess: (msg) => {
      toast.success(msg);
      onSaved();
      onClose();
    },
    onError: (e) => toast.error('Could not save camera', { description: errMsg(e) }),
  });

  const sampleUrl = (ch: number) => {
    if (!nvr) return '';
    const base = `rtsp://${nvr.host}:554`;
    switch (nvr.vendor) {
      case 'dahua':
        return `${base}/cam/realmonitor?channel=${ch}&subtype=0`;
      case 'uniview':
        return `${base}/unicast/c${ch}/s0/live`;
      default:
        return `${base}/Streaming/Channels/${ch}01`;
    }
  };

  const canSave = !!nvrId && (mode === 'bulk' ? rangeOk : !!name.trim() && channel >= 1 && channel <= 256);
  const modes: { value: CameraMode; label: string; icon: React.ElementType }[] = [
    { value: 'bulk', label: 'Bulk (channel range)', icon: Layers },
    { value: 'single', label: 'Single camera', icon: Video },
  ];

  return (
    <Dialog open onOpenChange={(o) => !o && !save.isPending && onClose()}>
      <DialogContent className="bg-card max-w-lg max-h-[90vh] overflow-y-auto">
        <DialogHeader><DialogTitle className="font-display">{edit ? 'Edit camera' : 'Add cameras'}</DialogTitle></DialogHeader>

        {!edit && (
          <div className="grid grid-cols-2 gap-1 rounded-lg bg-muted p-1" role="tablist">
            {modes.map(({ value, label, icon: Icon }) => (
              <button
                key={value}
                type="button"
                role="tab"
                aria-selected={mode === value}
                onClick={() => setMode(value)}
                className={`flex items-center justify-center gap-1.5 rounded-md px-2 py-1.5 text-xs font-medium transition-colors ${
                  mode === value ? 'bg-card text-foreground shadow-sm' : 'text-muted-foreground hover:text-foreground'
                }`}
              >
                <Icon className="w-3.5 h-3.5" /> {label}
              </button>
            ))}
          </div>
        )}

        <div className="grid grid-cols-2 gap-3">
          <div className="col-span-2">
            <Field label="NVR *">
              <select className={inputCls} value={nvrId} onChange={(e) => setNvrId(Number(e.target.value))}>
                {nvrs.map((n) => <option key={n.id} value={n.id}>{n.name}</option>)}
              </select>
            </Field>
          </div>

          {mode === 'bulk' ? (
            <>
              <Field label="From channel *">
                <input type="number" min={1} max={256} className={inputCls} value={from} onChange={(e) => setFrom(Number(e.target.value))} />
              </Field>
              <Field label="To channel *">
                <input type="number" min={1} max={256} className={inputCls} value={to} onChange={(e) => setTo(Number(e.target.value))} />
              </Field>
              <p className="col-span-2 text-[11px] text-muted-foreground">
                {rangeOk
                  ? `Adds ${count} camera(s) named "${nvr?.name ?? 'NVR'} · Ch ${from}"${to > from ? ` to "Ch ${to}"` : ''}. Channels that already have a camera are skipped.`
                  : 'Enter channels between 1 and 256; To must be the same as or after From.'}
              </p>
            </>
          ) : (
            <>
              <Field label="Camera name *">
                <input className={inputCls} value={name} onChange={(e) => setName(e.target.value)} placeholder="Reception entrance" />
              </Field>
              <Field label="Channel *">
                <input type="number" min={1} max={256} className={inputCls} value={channel} onChange={(e) => setChannel(Number(e.target.value))} />
              </Field>
              <div className="col-span-2">
                <Field label="Notes">
                  <textarea className={inputCls} rows={2} value={notes} onChange={(e) => setNotes(e.target.value)} />
                </Field>
              </div>
            </>
          )}
          {nvr && (
            <p className="col-span-2 text-[11px] font-mono text-muted-foreground break-all">{sampleUrl(mode === 'bulk' ? from : channel)}</p>
          )}
        </div>

        <button className={btnPrimary + ' w-full justify-center mt-2'} disabled={!canSave || save.isPending} onClick={() => save.mutate()}>
          {save.isPending ? 'Saving...' : mode === 'bulk' ? `Add ${count} camera(s)` : 'Save'}
        </button>
      </DialogContent>
    </Dialog>
  );
}

function PreviewDialog({ camera, onClose }: { camera: CctvCamera; onClose: () => void }) {
  // ICE servers (STUN/TURN) for the browser side of the server's RTSP → WebRTC relay.
  const ice = useQuery({ queryKey: ['cctv', 'live-config'], queryFn: cctvLiveApi.config, staleTime: 5 * 60_000 });
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()}>
      <DialogContent className="bg-card max-w-4xl">
        <DialogHeader>
          <DialogTitle className="font-display">
            {camera.name}{' '}
            <span className="text-sm font-normal text-muted-foreground">
              · {camera.nvrName} · ch {camera.channel} {camera.stream}
            </span>
          </DialogTitle>
        </DialogHeader>
        <div className="aspect-video w-full">
          {ice.isLoading ? (
            <div className="h-full flex items-center justify-center bg-black rounded-lg">
              <Loader2 className="w-6 h-6 animate-spin text-white" />
            </div>
          ) : (
            <CctvLiveTile camera={camera} iceServers={ice.data?.iceServers ?? []} />
          )}
        </div>
        <p className="text-[11px] text-muted-foreground">
          The server pulls this camera over RTSP and plays it here (H.264 only; an H.265 main stream
          switches to the sub stream). Closing this window stops the preview.
        </p>
      </DialogContent>
    </Dialog>
  );
}
