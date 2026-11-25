'use client';

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Building2, Cctv, Copy, Edit2, Eye, HardDrive, Loader2, Plus, Radar, Search, Trash2, Wifi,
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
  type CctvCamera, type CctvCameraPayload, type CctvNvr, type CctvNvrPayload, type CctvScanResult,
  type CctvSite, type CctvSitePayload, type CctvStatus, type CctvVendor,
} from '@/lib/api';

const inputCls = 'w-full border border-border rounded-lg px-3 py-2 text-sm bg-background text-foreground';
const btnPrimary =
  'gradient-primary text-primary-foreground px-3 py-2 rounded-lg text-sm font-medium flex items-center gap-2 hover:opacity-90 transition-opacity disabled:opacity-50';
const iconBtn = 'p-1.5 rounded hover:bg-muted transition-colors disabled:opacity-40';

const VENDORS: { value: CctvVendor; label: string; hint: string }[] = [
  { value: 'hikvision', label: 'Hikvision', hint: '/Streaming/Channels/101 (ch 1 main), 102 (sub)' },
  { value: 'dahua', label: 'Dahua', hint: '/cam/realmonitor?channel=1&subtype=0' },
  { value: 'uniview', label: 'Uniview', hint: '/unicast/c1/s0/live' },
  { value: 'generic', label: 'Generic / other', hint: 'Path template with {channel} {channel2} {subtype} {streamno} {stream}' },
];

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
  const [camDialog, setCamDialog] = useState<{ edit?: CctvCamera } | null>(null);
  const [scanFor, setScanFor] = useState<CctvNvr | null>(null);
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
            The server connects to each stream over RTSP to test it and checks every enabled camera in the background.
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
                  } ${nvr.enabled ? '' : 'opacity-60'}`}
                >
                  <div className="flex items-start justify-between gap-2">
                    <div className="min-w-0">
                      <p className="text-sm font-semibold text-foreground flex items-center gap-1.5">
                        <HardDrive className="w-4 h-4 text-muted-foreground" /> {nvr.name}
                        <StatusBadge status={nvr.status} title={nvr.lastError} />
                        {!nvr.enabled && <span className="text-[11px] text-muted-foreground">disabled</span>}
                      </p>
                      <p className="text-xs text-muted-foreground mt-0.5">
                        {VENDORS.find((v) => v.value === nvr.vendor)?.label} · {nvr.host}:{nvr.rtspPort} · {nvr.channelCount} ch ·{' '}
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
                      <button title="Scan channels" className={iconBtn} onClick={() => setScanFor(nvr)}>
                        <Radar className="w-3.5 h-3.5 text-muted-foreground" />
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
                    <tr key={cam.id} className={`border-b border-border/60 hover:bg-muted/40 ${cam.enabled ? '' : 'opacity-60'}`}>
                      <td className="py-2 pr-3">
                        <p className="font-medium text-foreground">{cam.name}</p>
                        {!cam.enabled && <p className="text-[11px] text-muted-foreground">disabled</p>}
                      </td>
                      <td className="py-2 pr-3 text-xs text-muted-foreground">
                        {cam.nvrName}
                        <br />
                        {cam.urlOverride ? 'custom URL' : `ch ${cam.channel} · ${cam.stream}`}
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
                          title={cam.enabled ? 'Preview live video' : 'Enable the camera to preview it'}
                          className={iconBtn}
                          disabled={!cam.enabled}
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
                  No cameras. Use <Radar className="inline w-3 h-3" /> Scan channels on an NVR to add them automatically, or Add camera.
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
            if (!nvrDialog.edit) setScanFor(nvr);
          }}
        />
      )}
      {camDialog && (
        <CameraDialog
          edit={camDialog.edit}
          nvrs={nvrs}
          defaultNvrId={nvrId || nvrs[0]?.id || 0}
          onClose={() => setCamDialog(null)}
          onSaved={invalidateAll}
        />
      )}
      {preview && <PreviewDialog camera={preview} onClose={() => setPreview(null)} />}
      {scanFor && <ScanDialog nvr={scanFor} onClose={() => setScanFor(null)} onDone={invalidateAll} />}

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
    name: edit?.name ?? '', address: edit?.address ?? '', timezone: edit?.timezone ?? '', notes: edit?.notes ?? '',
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
    vendor: edit?.vendor ?? 'hikvision',
    host: edit?.host ?? '',
    rtspPort: edit?.rtspPort ?? 554,
    httpPort: edit?.httpPort ?? 80,
    username: edit?.username ?? 'admin',
    channelCount: edit?.channelCount ?? 16,
    pathTemplate: edit?.pathTemplate ?? '',
    transport: edit?.transport ?? 'tcp',
    enabled: edit?.enabled ?? true,
    notes: edit?.notes ?? '',
  });
  const [password, setPassword] = useState('');
  const [clearPassword, setClearPassword] = useState(false);
  const vendor = VENDORS.find((v) => v.value === form.vendor);

  const save = useMutation({
    mutationFn: () => {
      const body: CctvNvrPayload = { ...form };
      if (clearPassword) body.password = '';
      else if (password || !edit) body.password = password;
      return edit ? cctvApi.updateNvr(edit.id, body) : cctvApi.createNvr(body);
    },
    onSuccess: (n) => {
      toast.success(edit ? 'NVR updated' : 'NVR added — scan its channels to add cameras');
      onSaved(n);
      onClose();
    },
    onError: (e) => toast.error('Could not save NVR', { description: errMsg(e) }),
  });

  const num = (v: string) => (v === '' ? undefined : Number(v));
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()}>
      <DialogContent className="bg-card max-w-xl max-h-[90vh] overflow-y-auto">
        <DialogHeader><DialogTitle className="font-display">{edit ? 'Edit NVR' : 'Add NVR'}</DialogTitle></DialogHeader>
        <div className="grid grid-cols-2 gap-3">
          <Field label="Site *">
            <select className={inputCls} value={form.siteId} onChange={(e) => setForm({ ...form, siteId: Number(e.target.value) })}>
              {sites.map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}
            </select>
          </Field>
          <Field label="Name *"><input className={inputCls} value={form.name} onChange={(e) => setForm({ ...form, name: e.target.value })} placeholder="NVR Ground floor" /></Field>
          <Field label="Vendor" hint={vendor?.hint}>
            <select className={inputCls} value={form.vendor} onChange={(e) => setForm({ ...form, vendor: e.target.value as CctvVendor })}>
              {VENDORS.map((v) => <option key={v.value} value={v.value}>{v.label}</option>)}
            </select>
          </Field>
          <Field label="Host / IP *"><input className={inputCls} value={form.host} onChange={(e) => setForm({ ...form, host: e.target.value })} placeholder="192.168.1.64" /></Field>
          {form.vendor === 'generic' && (
            <div className="col-span-2">
              <Field label="Path template *" hint="Example: /live/ch{channel2}_{subtype} → /live/ch01_0">
                <input className={inputCls + ' font-mono'} value={form.pathTemplate} onChange={(e) => setForm({ ...form, pathTemplate: e.target.value })} placeholder="/live/ch{channel}" />
              </Field>
            </div>
          )}
          <Field label="RTSP port"><input type="number" className={inputCls} value={form.rtspPort ?? ''} onChange={(e) => setForm({ ...form, rtspPort: num(e.target.value) })} /></Field>
          <Field label="HTTP port"><input type="number" className={inputCls} value={form.httpPort ?? ''} onChange={(e) => setForm({ ...form, httpPort: num(e.target.value) })} /></Field>
          <Field label="Username"><input className={inputCls} value={form.username} autoComplete="off" onChange={(e) => setForm({ ...form, username: e.target.value })} /></Field>
          <Field label="Password" hint={edit?.hasPassword ? 'Leave empty to keep the saved password' : 'Stored encrypted on the server; never shown again'}>
            <input type="password" className={inputCls} value={password} autoComplete="new-password" disabled={clearPassword} onChange={(e) => setPassword(e.target.value)} placeholder={edit?.hasPassword ? '•••••••• (saved)' : ''} />
            {edit?.hasPassword && (
              <span className="flex items-center gap-1.5 text-[11px] text-muted-foreground mt-1">
                <input type="checkbox" checked={clearPassword} onChange={(e) => setClearPassword(e.target.checked)} /> Remove saved password
              </span>
            )}
          </Field>
          <Field label="Channels"><input type="number" min={1} max={256} className={inputCls} value={form.channelCount ?? ''} onChange={(e) => setForm({ ...form, channelCount: num(e.target.value) })} /></Field>
          <Field label="Transport" hint="How viewers pull the stream (probes always use TCP)">
            <select className={inputCls} value={form.transport} onChange={(e) => setForm({ ...form, transport: e.target.value as 'tcp' | 'udp' })}>
              <option value="tcp">TCP (recommended)</option>
              <option value="udp">UDP</option>
            </select>
          </Field>
          <div className="col-span-2">
            <Field label="Notes"><textarea className={inputCls} rows={2} value={form.notes} onChange={(e) => setForm({ ...form, notes: e.target.value })} /></Field>
          </div>
          <label className="col-span-2 flex items-center gap-2 text-sm text-foreground">
            <input type="checkbox" checked={form.enabled} onChange={(e) => setForm({ ...form, enabled: e.target.checked })} /> Enabled (include in health checks)
          </label>
        </div>
        <button
          className={btnPrimary + ' w-full justify-center mt-2'}
          disabled={!form.name.trim() || !form.host.trim() || !form.siteId || save.isPending}
          onClick={() => save.mutate()}
        >
          {save.isPending ? 'Saving…' : 'Save'}
        </button>
      </DialogContent>
    </Dialog>
  );
}

function CameraDialog({
  edit, nvrs, defaultNvrId, onClose, onSaved,
}: { edit?: CctvCamera; nvrs: CctvNvr[]; defaultNvrId: number; onClose: () => void; onSaved: () => void }) {
  const [form, setForm] = useState<CctvCameraPayload>({
    nvrId: edit?.nvrId ?? defaultNvrId,
    name: edit?.name ?? '',
    channel: edit?.channel ?? 1,
    stream: edit?.stream ?? 'main',
    rtspUrl: edit?.urlOverride ?? '',
    username: edit?.username ?? '',
    enabled: edit?.enabled ?? true,
    notes: edit?.notes ?? '',
  });
  const [useOverride, setUseOverride] = useState(!!edit?.urlOverride);
  const [ownCreds, setOwnCreds] = useState(!!edit?.username || !!edit?.hasPassword);
  const [password, setPassword] = useState('');

  const save = useMutation({
    mutationFn: () => {
      const body: CctvCameraPayload = { ...form, rtspUrl: useOverride ? form.rtspUrl : '' };
      if (!ownCreds) {
        body.username = '';
        if (edit?.hasPassword) body.password = '';
      } else if (password || !edit) {
        body.password = password;
      }
      return edit ? cctvApi.updateCamera(edit.id, body) : cctvApi.createCamera(body);
    },
    onSuccess: () => {
      toast.success(edit ? 'Camera updated' : 'Camera added');
      onSaved();
      onClose();
    },
    onError: (e) => toast.error('Could not save camera', { description: errMsg(e) }),
  });

  const nvr = nvrs.find((n) => n.id === form.nvrId);
  const preview = useMemo(() => {
    if (useOverride || !nvr) return '';
    const sub = form.stream === 'sub';
    const ch = form.channel || 1;
    const base = `rtsp://${nvr.host}:${nvr.rtspPort}`;
    switch (nvr.vendor) {
      case 'hikvision': return `${base}/Streaming/Channels/${ch}0${sub ? 2 : 1}`;
      case 'dahua': return `${base}/cam/realmonitor?channel=${ch}&subtype=${sub ? 1 : 0}`;
      case 'uniview': return `${base}/unicast/c${ch}/s${sub ? 1 : 0}/live`;
      default: {
        const p = nvr.pathTemplate
          .replaceAll('{channel}', String(ch)).replaceAll('{channel2}', String(ch).padStart(2, '0'))
          .replaceAll('{subtype}', sub ? '1' : '0').replaceAll('{streamno}', sub ? '2' : '1').replaceAll('{stream}', form.stream);
        return base + (p.startsWith('/') ? p : '/' + p);
      }
    }
  }, [nvr, form.channel, form.stream, useOverride]);

  return (
    <Dialog open onOpenChange={(o) => !o && onClose()}>
      <DialogContent className="bg-card max-w-xl max-h-[90vh] overflow-y-auto">
        <DialogHeader><DialogTitle className="font-display">{edit ? 'Edit camera' : 'Add camera'}</DialogTitle></DialogHeader>
        <div className="grid grid-cols-2 gap-3">
          <Field label="NVR *">
            <select className={inputCls} value={form.nvrId} onChange={(e) => setForm({ ...form, nvrId: Number(e.target.value) })}>
              {nvrs.map((n) => <option key={n.id} value={n.id}>{n.name}</option>)}
            </select>
          </Field>
          <Field label="Name *"><input className={inputCls} value={form.name} onChange={(e) => setForm({ ...form, name: e.target.value })} placeholder="Reception entrance" /></Field>
          <Field label="Channel"><input type="number" min={1} max={256} className={inputCls} value={form.channel} onChange={(e) => setForm({ ...form, channel: Number(e.target.value) })} /></Field>
          <Field label="Stream">
            <select className={inputCls} value={form.stream} onChange={(e) => setForm({ ...form, stream: e.target.value as 'main' | 'sub' })}>
              <option value="main">Main (full quality)</option>
              <option value="sub">Sub (low bandwidth)</option>
            </select>
          </Field>
          <label className="col-span-2 flex items-center gap-2 text-sm text-foreground">
            <input type="checkbox" checked={useOverride} onChange={(e) => setUseOverride(e.target.checked)} /> Use a custom RTSP URL (direct IP camera)
          </label>
          {useOverride ? (
            <div className="col-span-2">
              <Field label="RTSP URL" hint="A user:password@ in the URL is moved into the encrypted credentials.">
                <input className={inputCls + ' font-mono'} value={form.rtspUrl} onChange={(e) => setForm({ ...form, rtspUrl: e.target.value })} placeholder="rtsp://192.168.1.80:554/stream1" />
              </Field>
            </div>
          ) : (
            <p className="col-span-2 text-[11px] font-mono text-muted-foreground break-all">{preview}</p>
          )}
          <label className="col-span-2 flex items-center gap-2 text-sm text-foreground">
            <input type="checkbox" checked={ownCreds} onChange={(e) => setOwnCreds(e.target.checked)} /> Use its own username / password (otherwise the NVR&apos;s)
          </label>
          {ownCreds && (
            <>
              <Field label="Username"><input className={inputCls} autoComplete="off" value={form.username} onChange={(e) => setForm({ ...form, username: e.target.value })} /></Field>
              <Field label="Password" hint={edit?.hasPassword ? 'Leave empty to keep the saved password' : undefined}>
                <input type="password" className={inputCls} autoComplete="new-password" value={password} onChange={(e) => setPassword(e.target.value)} placeholder={edit?.hasPassword ? '•••••••• (saved)' : ''} />
              </Field>
            </>
          )}
          <div className="col-span-2">
            <Field label="Notes"><textarea className={inputCls} rows={2} value={form.notes} onChange={(e) => setForm({ ...form, notes: e.target.value })} /></Field>
          </div>
          <label className="col-span-2 flex items-center gap-2 text-sm text-foreground">
            <input type="checkbox" checked={form.enabled} onChange={(e) => setForm({ ...form, enabled: e.target.checked })} /> Enabled (include in health checks)
          </label>
        </div>
        <button
          className={btnPrimary + ' w-full justify-center mt-2'}
          disabled={!form.name.trim() || !form.nvrId || (useOverride && !form.rtspUrl?.trim()) || save.isPending}
          onClick={() => save.mutate()}
        >
          {save.isPending ? 'Saving…' : 'Save'}
        </button>
      </DialogContent>
    </Dialog>
  );
}

function ScanDialog({ nvr, onClose, onDone }: { nvr: CctvNvr; onClose: () => void; onDone: () => void }) {
  const [stream, setStream] = useState<'main' | 'sub'>('main');
  const [createMissing, setCreateMissing] = useState(true);
  const [result, setResult] = useState<CctvScanResult | null>(null);
  const scan = useMutation({
    mutationFn: () => cctvApi.scanNvr(nvr.id, { stream, createMissing }),
    onSuccess: (r) => {
      setResult(r);
      onDone();
      toast.success(`${r.online} of ${r.channels.length} channels streaming`, { description: r.created ? `${r.created} camera(s) added` : undefined });
    },
    onError: (e) => toast.error('Scan failed', { description: errMsg(e) }),
  });
  return (
    <Dialog open onOpenChange={(o) => !o && !scan.isPending && onClose()}>
      <DialogContent className="bg-card max-w-lg max-h-[90vh] overflow-y-auto">
        <DialogHeader><DialogTitle className="font-display">Scan channels · {nvr.name}</DialogTitle></DialogHeader>
        <p className="text-xs text-muted-foreground">
          The server opens RTSP to channels 1–{nvr.channelCount} on {nvr.host}:{nvr.rtspPort}. If channel 1 rejects the
          password the scan stops, so the NVR account is not locked out.
        </p>
        <div className="flex flex-wrap items-center gap-3">
          <select className={inputCls + ' !w-40'} value={stream} onChange={(e) => setStream(e.target.value as 'main' | 'sub')} disabled={scan.isPending}>
            <option value="main">Main stream</option>
            <option value="sub">Sub stream</option>
          </select>
          <label className="flex items-center gap-2 text-sm text-foreground">
            <input type="checkbox" checked={createMissing} onChange={(e) => setCreateMissing(e.target.checked)} disabled={scan.isPending} /> Add a camera for every channel found
          </label>
        </div>
        <button className={btnPrimary + ' w-full justify-center'} disabled={scan.isPending} onClick={() => scan.mutate()}>
          {scan.isPending ? <><Loader2 className="w-4 h-4 animate-spin" /> Scanning…</> : <><Radar className="w-4 h-4" /> Start scan</>}
        </button>
        {result && (
          <div className="max-h-72 overflow-y-auto border border-border rounded-lg">
            <table className="w-full text-xs">
              <tbody>
                {result.channels.map((ch) => (
                  <tr key={ch.channel} className="border-b border-border/60">
                    <td className="px-2 py-1.5 font-medium">Ch {ch.channel}</td>
                    <td className="px-2 py-1.5"><StatusBadge status={ch.status} title={ch.error} /></td>
                    <td className="px-2 py-1.5 text-muted-foreground">
                      {ch.status === 'online' ? `${ch.codec ?? ''} · ${ch.latencyMs} ms` : ch.error}
                    </td>
                    <td className="px-2 py-1.5 text-right text-muted-foreground">
                      {ch.created ? 'added' : ch.cameraId ? 'exists' : ''}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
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
              · {camera.nvrName} · {camera.urlOverride ? 'custom URL' : `ch ${camera.channel} ${camera.stream}`}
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
