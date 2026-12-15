'use client';

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import Link from 'next/link';
import {
  Search, Loader2, CheckCircle2, XCircle, AlertTriangle, MonitorDown, Copy, RefreshCw, Download,
  Clock, Network, Radar, Info, KeyRound, ExternalLink, Cpu, MemoryStick, HardDrive, Users, MapPin,
  Monitor, ShieldCheck, Wifi, Terminal, Square, Eye, EyeOff,
} from 'lucide-react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/components/ui/card';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import { Textarea } from '@/components/ui/textarea';
import { Checkbox } from '@/components/ui/checkbox';
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle,
} from '@/components/ui/dialog';
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@/components/ui/sheet';
import {
  netDeployApi, ApiError, type NetDeployRow, type NetDeployInstallJob,
} from '@/lib/api';
import { formatDateTime, formatRelative } from '@/lib/format';
import { useUrlQueryState } from '@/hooks/use-url-query-state';

function errMsg(e: unknown) {
  if (e instanceof ApiError) return e.message;
  return e instanceof Error ? e.message : 'Something went wrong';
}

// ─── status ──────────────────────────────────────────────────────────────────

type Tone = 'ok' | 'warn' | 'info' | 'muted';
const TONE: Record<Tone, string> = {
  ok: 'border-emerald-500/30 bg-emerald-500/10 text-emerald-700 dark:text-emerald-400',
  warn: 'border-amber-500/30 bg-amber-500/10 text-amber-700 dark:text-amber-400',
  info: 'border-primary/30 bg-primary/10 text-primary',
  muted: 'border-border bg-muted text-muted-foreground',
};

const STATUS: Record<string, { label: string; tone: Tone; icon: typeof CheckCircle2 }> = {
  up_to_date: { label: 'Up to date', tone: 'ok', icon: CheckCircle2 },
  outdated: { label: 'Update needed', tone: 'warn', icon: AlertTriangle },
  installed_unknown: { label: 'Installed (version unknown)', tone: 'warn', icon: AlertTriangle },
  not_tracked: { label: 'No tracker', tone: 'info', icon: MonitorDown },
};

function Pill({ tone, icon: Icon, children }: { tone: Tone; icon?: typeof CheckCircle2; children: React.ReactNode }) {
  return (
    <span className={`inline-flex items-center gap-1 whitespace-nowrap rounded-full border px-2 py-0.5 text-xs font-medium ${TONE[tone]}`}>
      {Icon && <Icon className="h-3 w-3" />} {children}
    </span>
  );
}

function StatusPill({ s }: { s: string }) {
  const m = STATUS[s] ?? STATUS.not_tracked;
  return <Pill tone={m.tone} icon={m.icon}>{m.label}</Pill>;
}

function JobPill({ job }: { job: NetDeployInstallJob }) {
  if (job.status === 'queued' || job.status === 'running') {
    return (
      <span className="inline-flex items-center gap-1 text-xs text-primary">
        <Loader2 className="h-3 w-3 animate-spin" /> {job.status === 'queued' ? 'Waiting…' : 'Installing…'}
      </span>
    );
  }
  if (job.status === 'done') return <Pill tone="ok" icon={CheckCircle2}>Installed</Pill>;
  return <Pill tone="warn" icon={XCircle}>Install failed</Pill>;
}

const FILTERS = [
  { key: '', label: 'All online' },
  { key: 'need', label: 'Need install / update' },
  { key: 'not_tracked', label: 'No tracker' },
  { key: 'outdated', label: 'Update needed' },
  { key: 'up_to_date', label: 'Up to date' },
];

function matchesFilter(r: NetDeployRow, f: string) {
  if (!f) return true;
  if (f === 'need') return r.status !== 'up_to_date';
  if (f === 'outdated') return r.status === 'outdated' || r.status === 'installed_unknown';
  return r.status === f;
}

/** Fill fields an older API build does not send, so the page never reads undefined. */
function normalizeRow(r: NetDeployRow): NetDeployRow {
  const ports = Array.isArray(r.openPorts)
    ? r.openPorts
    : String(r.openPorts ?? '').split(',').map((p) => parseInt(p, 10)).filter((p) => !Number.isNaN(p));
  const has = (p: number) => ports.includes(p);
  const winrm = r.winrm ?? has(5985);
  const remoteMgmt = r.remoteMgmt ?? has(135);
  return {
    ...r,
    openPorts: ports,
    winrm,
    remoteMgmt,
    rdp: r.rdp ?? has(3389),
    fileSharing: r.fileSharing ?? has(445),
    canPush: r.canPush ?? (winrm || remoteMgmt),
    hostname: r.hostname ?? '',
    dnsName: r.dnsName ?? '',
    netbiosName: r.netbiosName ?? '',
    workgroup: r.workgroup ?? '',
    mac: r.mac ?? '',
    netbiosUser: r.netbiosUser ?? '',
    version: r.version ?? '',
    latestKnown: r.latestKnown ?? '',
    tracker: r.tracker ? { ...r.tracker, employees: r.tracker.employees ?? [], allIps: r.tracker.allIps ?? [] } : undefined,
  };
}

function pcName(r: NetDeployRow) {
  return r.hostname || r.netbiosName || r.dnsName || '';
}

// ─── page ────────────────────────────────────────────────────────────────────

function NetDeployInner() {
  const qc = useQueryClient();
  const [url, setUrl] = useUrlQueryState(
    { net: {}, q: {}, show: {} },
    { net: '', q: '', show: '' },
  );
  const [targets, setTargets] = useState(url.net);
  const [qInput, setQInput] = useState(url.q);
  const [rows, setRows] = useState<NetDeployRow[] | null>(null);
  const [latest, setLatest] = useState('');
  const [scanned, setScanned] = useState(0);
  const [cmdOpen, setCmdOpen] = useState(false);
  const [detail, setDetail] = useState<NetDeployRow | null>(null);
  const [installFor, setInstallFor] = useState<NetDeployRow | null>(null);

  // Debounced search → URL.
  useEffect(() => {
    if (qInput === url.q) return;
    const t = setTimeout(() => setUrl({ q: qInput }), 400);
    return () => clearTimeout(t);
  }, [qInput, url.q, setUrl]);

  // Stop: aborting the request closes it, and the server stops probing as soon as it notices.
  // scanAbort always holds the NEWEST scan's controller; a finished scan never clears it (aborting
  // a finished request does nothing), so Stop always reaches the scan that is running.
  const scanAbort = useRef<AbortController | null>(null);
  const userStopped = useRef(false);
  const autoScanned = useRef(false);
  const stopScan = () => {
    userStopped.current = true;
    scanAbort.current?.abort();
  };
  useEffect(() => () => {
    // Leaving the page stops a running scan. (In development React mounts twice; letting the
    // auto-scan run again on the second mount keeps a ?net= link working.)
    scanAbort.current?.abort();
    autoScanned.current = false;
  }, []);

  const scan = useMutation({
    mutationFn: (t: string) => {
      scanAbort.current?.abort(); // a new scan replaces a running one
      const ctrl = new AbortController();
      scanAbort.current = ctrl;
      userStopped.current = false;
      return netDeployApi.scan(t, ctrl.signal);
    },
    onSuccess: (r) => {
      setRows((r.rows ?? []).filter((x) => x.reachable).map(normalizeRow));
      setLatest(r.latestVersion);
      setScanned(r.scanned);
      if (r.online === 0) toast.message(`No PC answered on ${r.scanned} address(es)`);
      else toast.success(`${r.online} PC(s) online out of ${r.scanned} address(es)`);
    },
    onError: (e) => {
      if (e instanceof DOMException && e.name === 'AbortError') {
        // Only say so when the admin pressed Stop, not when a newer scan replaced this one.
        if (userStopped.current) toast.message('Scan stopped');
        return;
      }
      toast.error(errMsg(e));
    },
  });

  // A link with ?net= scans once on open (not again when Scan writes the network into the URL).
  useEffect(() => {
    if (!autoScanned.current && url.net.trim()) {
      autoScanned.current = true;
      scan.mutate(url.net.trim());
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [url.net]);

  const runScan = (t = targets) => {
    const v = t.trim();
    if (!v) return;
    autoScanned.current = true; // the URL change below must not start a second scan
    if (v !== url.net) setUrl({ net: v });
    scan.mutate(v);
  };

  const cmd = useQuery({
    queryKey: ['net-deploy-command'],
    queryFn: () => netDeployApi.installCommand(),
    staleTime: 60_000,
  });

  const jobsQ = useQuery({
    queryKey: ['net-deploy-installs'],
    queryFn: () => netDeployApi.installs(),
    refetchInterval: (q) =>
      q.state.data?.installs.some((j) => j.status === 'queued' || j.status === 'running') ? 3000 : 30000,
  });
  const jobByIp = useMemo(() => {
    const m = new Map<string, NetDeployInstallJob>();
    for (const j of jobsQ.data?.installs ?? []) m.set(j.ip, j);
    return m;
  }, [jobsQ.data]);

  // Tell the admin when a push finishes.
  const seenDone = useRef(new Set<string>());
  useEffect(() => {
    for (const j of jobsQ.data?.installs ?? []) {
      if ((j.status === 'done' || j.status === 'failed') && !seenDone.current.has(j.id)) {
        const first = seenDone.current.size === 0 && !jobsQ.isFetchedAfterMount;
        seenDone.current.add(j.id);
        if (first) continue;
        const name = j.hostname || j.ip;
        if (j.status === 'done') toast.success(`Tracker installed on ${name}`);
        else toast.error(`Install on ${name} failed`, { description: j.message });
      }
    }
  }, [jobsQ.data, jobsQ.isFetchedAfterMount]);

  const shown = useMemo(() => {
    if (!rows) return [];
    const q = url.q.trim().toLowerCase();
    return rows.filter((r) => {
      if (!matchesFilter(r, url.show)) return false;
      if (!q) return true;
      return [r.ip, pcName(r), r.mac, r.workgroup, STATUS[r.status]?.label, ...(r.tracker?.employees ?? [])]
        .some((v) => (v ?? '').toLowerCase().includes(q));
    });
  }, [rows, url.q, url.show]);

  const counts = useMemo(() => {
    const c = { up: 0, out: 0, none: 0 };
    for (const r of rows ?? []) {
      if (r.status === 'up_to_date') c.up++;
      else if (r.status === 'not_tracked') c.none++;
      else c.out++;
    }
    return c;
  }, [rows]);

  const tiles = [
    { label: 'Online PCs', value: rows?.length ?? 0, hint: `of ${scanned} address(es)`, cls: 'text-foreground', show: '' },
    { label: 'Up to date', value: counts.up, hint: latest ? `v${latest}` : '', cls: 'text-emerald-600', show: 'up_to_date' },
    { label: 'Update needed', value: counts.out, hint: '', cls: 'text-amber-600', show: 'outdated' },
    { label: 'No tracker', value: counts.none, hint: '', cls: 'text-primary', show: 'not_tracked' },
  ];

  return (
    <div className="space-y-6 p-6">
      {/* Header */}
      <div className="flex flex-wrap items-start justify-between gap-4">
        <div className="flex items-center gap-3">
          <div className="rounded-lg bg-primary/10 p-2">
            <Network className="h-6 w-6 text-primary" />
          </div>
          <div>
            <h1 className="text-2xl font-semibold">Network Deploy</h1>
            <p className="text-sm text-muted-foreground">
              Find every PC that is switched on in a network, see its details, and install the tracker on it.
            </p>
          </div>
        </div>
        <Button variant="outline" onClick={() => setCmdOpen(true)}>
          <Terminal className="mr-2 h-4 w-4" /> Manual install command
        </Button>
      </div>

      {/* Scan */}
      <Card>
        <CardHeader className="pb-3">
          <CardTitle className="flex items-center gap-2 text-base"><Radar className="h-4 w-4 text-primary" /> Scan a network</CardTitle>
          <CardDescription>
            One or more, separated by commas or new lines — <span className="font-mono">10.60.20.x</span>,{' '}
            <span className="font-mono">10.60.20.0/24</span>, <span className="font-mono">10.60.20.10-50</span> or{' '}
            <span className="font-mono">10.60.20.11</span>. Office addresses only, up to 1024 per scan. Only PCs that
            answer are listed.
          </CardDescription>
        </CardHeader>
        <CardContent>
          <form
            onSubmit={(e) => { e.preventDefault(); runScan(); }}
            className="flex flex-col gap-2 sm:flex-row"
          >
            <Textarea
              value={targets}
              onChange={(e) => setTargets(e.target.value)}
              onKeyDown={(e) => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); runScan(); } }}
              rows={1}
              placeholder="10.60.20.x"
              className="min-h-[40px] flex-1 resize-y font-mono"
            />
            {scan.isPending ? (
              <Button type="button" variant="destructive" onClick={stopScan} className="sm:self-start">
                <Square className="mr-2 h-4 w-4 fill-current" /> Stop
              </Button>
            ) : (
              <Button type="submit" disabled={!targets.trim()} className="sm:self-start">
                <Search className="mr-2 h-4 w-4" /> Scan
              </Button>
            )}
          </form>
          {scan.isPending && (
            <p className="mt-2 flex items-center gap-2 text-xs text-muted-foreground">
              <Loader2 className="h-3.5 w-3.5 animate-spin text-primary" />
              Scanning… a few seconds for one network. Press Stop to cancel.
            </p>
          )}
        </CardContent>
      </Card>

      {rows && (
        <>
          {/* Tiles */}
          <div className="grid grid-cols-2 gap-4 lg:grid-cols-4">
            {tiles.map((t) => (
              <button
                key={t.label}
                onClick={() => setUrl({ show: url.show === t.show ? '' : t.show })}
                className={`rounded-xl border bg-card p-4 text-left shadow-sm transition-colors hover:bg-muted/40 ${
                  url.show === t.show && t.show ? 'border-primary ring-1 ring-primary' : ''
                }`}
              >
                <div className="text-xs font-medium text-muted-foreground">{t.label}</div>
                <div className={`mt-1 text-2xl font-semibold ${t.cls}`}>{t.value}</div>
                {t.hint && <div className="text-xs text-muted-foreground">{t.hint}</div>}
              </button>
            ))}
          </div>

          {/* Table */}
          <Card>
            <CardContent className="p-0">
              <div className="flex flex-wrap items-center gap-2 border-b p-3">
                <div className="relative w-full max-w-xs">
                  <Search className="pointer-events-none absolute left-3 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground" />
                  <Input
                    value={qInput}
                    onChange={(e) => setQInput(e.target.value)}
                    placeholder="Search IP, name, MAC, employee…"
                    className="pl-9"
                  />
                </div>
                <div className="flex flex-wrap gap-1.5">
                  {FILTERS.map((f) => (
                    <button
                      key={f.key}
                      onClick={() => setUrl({ show: f.key })}
                      className={`rounded-full border px-3 py-1 text-xs font-medium transition-colors ${
                        url.show === f.key
                          ? 'border-primary bg-primary text-primary-foreground'
                          : 'bg-background text-muted-foreground hover:bg-muted'
                      }`}
                    >
                      {f.label}
                    </button>
                  ))}
                </div>
                {scan.isPending ? (
                  <Button variant="destructive" size="sm" className="ml-auto" onClick={stopScan}>
                    <Square className="mr-2 h-3.5 w-3.5 fill-current" /> Stop scan
                  </Button>
                ) : (
                  <Button
                    variant="outline" size="sm" className="ml-auto"
                    onClick={() => runScan(url.net || targets)}
                    disabled={!(url.net || targets).trim()}
                  >
                    <RefreshCw className="mr-2 h-4 w-4" /> Re-scan
                  </Button>
                )}
              </div>

              <div className="overflow-x-auto">
                <table className="w-full text-sm">
                  <thead>
                    <tr className="border-b text-left text-xs text-muted-foreground">
                      <th className="px-4 py-3 font-medium">PC</th>
                      <th className="px-4 py-3 font-medium">IP / MAC</th>
                      <th className="px-4 py-3 font-medium">Tracker</th>
                      <th className="px-4 py-3 font-medium">Employees</th>
                      <th className="px-4 py-3 font-medium">Remote access</th>
                      <th className="px-4 py-3 text-right font-medium">Actions</th>
                    </tr>
                  </thead>
                  <tbody className="divide-y">
                    {shown.map((r) => {
                      const job = jobByIp.get(r.ip);
                      const busy = job && (job.status === 'queued' || job.status === 'running');
                      return (
                        <tr key={r.ip} className="hover:bg-muted/40">
                          <td className="px-4 py-3">
                            <button onClick={() => setDetail(r)} className="text-left">
                              <div className="font-medium hover:underline">
                                {pcName(r) || <span className="text-muted-foreground">Unknown name</span>}
                                {r.isServer && <span className="ml-2 align-middle"><Pill tone="info">This server</Pill></span>}
                              </div>
                              <div className="text-xs text-muted-foreground">
                                {r.tracker?.osName || (r.workgroup ? `Workgroup ${r.workgroup}` : 'Click for details')}
                              </div>
                            </button>
                          </td>
                          <td className="px-4 py-3">
                            <div className="font-mono text-xs">{r.ip}</div>
                            <div className="font-mono text-xs text-muted-foreground">{r.mac || '—'}</div>
                          </td>
                          <td className="px-4 py-3">
                            <div className="flex flex-col items-start gap-1">
                              <StatusPill s={r.status} />
                              {r.version && (
                                <span className="text-xs text-muted-foreground">
                                  v{r.version}
                                  {r.status === 'outdated' && r.latestKnown && <> → v{r.latestKnown}</>}
                                  {r.lastSeen && <> · {formatRelative(r.lastSeen)}</>}
                                </span>
                              )}
                              {job && <JobPill job={job} />}
                            </div>
                          </td>
                          <td className="px-4 py-3 text-xs">
                            {r.tracker?.employees.length
                              ? r.tracker.employees.join(', ')
                              : <span className="text-muted-foreground">—</span>}
                          </td>
                          <td className="px-4 py-3">
                            <div className="flex flex-wrap gap-1">
                              {r.winrm && <Pill tone="ok">Remoting</Pill>}
                              {r.remoteMgmt && <Pill tone="ok">Mgmt</Pill>}
                              {r.fileSharing && <Pill tone="muted">Sharing</Pill>}
                              {r.rdp && <Pill tone="muted">RDP</Pill>}
                              {r.networkOnly
                                ? <Pill tone="warn">Firewall blocks all</Pill>
                                : !r.canPush && <Pill tone="muted">No remote access</Pill>}
                            </div>
                            <div className="mt-1 text-xs text-muted-foreground">
                              {r.networkOnly ? 'answers on the LAN only' : r.pingMs >= 0 ? `ping ${r.pingMs} ms` : 'no ping reply'}
                            </div>
                          </td>
                          <td className="px-4 py-3">
                            <div className="flex justify-end gap-2">
                              <Button variant="ghost" size="sm" onClick={() => setDetail(r)}>
                                <Info className="mr-1 h-4 w-4" /> Details
                              </Button>
                              <Button
                                size="sm"
                                variant={r.status === 'up_to_date' ? 'outline' : 'default'}
                                disabled={!!busy || !cmd.data?.available}
                                onClick={() => setInstallFor(r)}
                                title={!cmd.data?.available ? 'No Windows installer on this server' : undefined}
                              >
                                {busy ? <Loader2 className="mr-1 h-4 w-4 animate-spin" /> : <Download className="mr-1 h-4 w-4" />}
                                {r.status === 'up_to_date' ? 'Reinstall' : r.installed ? 'Update' : 'Install'}
                              </Button>
                            </div>
                          </td>
                        </tr>
                      );
                    })}
                    {shown.length === 0 && (
                      <tr>
                        <td colSpan={6} className="px-4 py-12 text-center text-sm text-muted-foreground">
                          {rows.length === 0 ? 'No PC answered in this network.' : 'No PCs match.'}
                        </td>
                      </tr>
                    )}
                  </tbody>
                </table>
              </div>
              {shown.length > 0 && (
                <div className="border-t px-4 py-2 text-xs text-muted-foreground">
                  Showing {shown.length} of {rows.length} online PC(s)
                </div>
              )}
            </CardContent>
          </Card>
        </>
      )}

      {!rows && !scan.isPending && (
        <Card>
          <CardContent className="flex flex-col items-center gap-2 py-14 text-center">
            <Radar className="h-10 w-10 text-muted-foreground/50" />
            <div className="font-medium">Scan a network to start</div>
            <p className="max-w-md text-sm text-muted-foreground">
              Online PCs appear with their name, MAC, workgroup and tracker status. Click a PC for its full details,
              or Install to put the tracker on it.
            </p>
          </CardContent>
        </Card>
      )}

      <PcDetailsSheet
        row={detail}
        job={detail ? jobByIp.get(detail.ip) : undefined}
        onClose={() => setDetail(null)}
        onInstall={(r) => { setDetail(null); setInstallFor(r); }}
        canInstall={!!cmd.data?.available}
      />

      <InstallDialog
        row={installFor}
        deployAdminUser={cmd.data?.deployAdminUser ?? ''}
        deployAdminReady={!!cmd.data?.deployAdminReady}
        version={cmd.data?.version ?? ''}
        onClose={() => setInstallFor(null)}
        onStarted={() => qc.invalidateQueries({ queryKey: ['net-deploy-installs'] })}
        onManual={() => { setInstallFor(null); setCmdOpen(true); }}
      />

      <ManualCommandDialog open={cmdOpen} onOpenChange={setCmdOpen} data={cmd.data} loading={cmd.isLoading} />
    </div>
  );
}

// ─── details ─────────────────────────────────────────────────────────────────

function Field({ label, value, mono }: { label: React.ReactNode; value?: React.ReactNode; mono?: boolean }) {
  return (
    <div className="flex items-start justify-between gap-4 py-1.5 text-sm">
      <span className="shrink-0 text-muted-foreground">{label}</span>
      <span className={`text-right ${mono ? 'font-mono text-xs' : ''}`}>
        {value === undefined || value === null || value === '' ? <span className="text-muted-foreground">—</span> : value}
      </span>
    </div>
  );
}

function Section({ title, icon: Icon, children }: { title: string; icon: typeof Info; children: React.ReactNode }) {
  return (
    <div className="rounded-lg border p-3">
      <div className="mb-1 flex items-center gap-2 text-sm font-semibold">
        <Icon className="h-4 w-4 text-primary" /> {title}
      </div>
      <div className="divide-y">{children}</div>
    </div>
  );
}

const PORT_NAMES: Record<number, string> = {
  135: '135 remote management', 445: '445 file sharing', 3389: '3389 Remote Desktop', 5985: '5985 PowerShell remoting',
};

function PcDetailsSheet({ row: r, job, onClose, onInstall, canInstall }: {
  row: NetDeployRow | null; job?: NetDeployInstallJob; onClose: () => void;
  onInstall: (r: NetDeployRow) => void; canInstall: boolean;
}) {
  const t = r?.tracker;
  const hw = t?.hardware;
  const place = t ? [t.seat, t.room && `Room ${t.room}`, t.floor && `Floor ${t.floor}`].filter(Boolean).join(', ') : '';
  return (
    <Sheet open={!!r} onOpenChange={(v) => { if (!v) onClose(); }}>
      <SheetContent className="w-full overflow-y-auto sm:max-w-lg">
        {r && (
          <>
            <SheetHeader>
              <SheetTitle className="flex items-center gap-2">
                <Monitor className="h-5 w-5 text-primary" /> {pcName(r) || r.ip}
              </SheetTitle>
              <SheetDescription className="flex flex-wrap items-center gap-2">
                <StatusPill s={r.status} /> {job && <JobPill job={job} />}
              </SheetDescription>
            </SheetHeader>

            <div className="mt-4 space-y-3">
              <Section title="Network" icon={Wifi}>
                <Field label="IP address" value={r.ip} mono />
                {t && t.allIps.length > 1 && <Field label="All addresses" value={t.allIps.join(', ')} mono />}
                <Field label="MAC address" value={r.mac} mono />
                <Field label="Computer name (NetBIOS)" value={r.netbiosName} />
                <Field label="DNS name" value={r.dnsName} />
                <Field label="Workgroup / domain" value={r.workgroup} />
                {r.netbiosUser && <Field label="Signed-in user (announced)" value={r.netbiosUser} />}
                <Field
                  label="Ping"
                  value={r.networkOnly ? 'No reply' : r.pingMs >= 0 ? `${r.pingMs} ms` : 'No reply (answered on a port)'}
                />
                {r.networkOnly && (
                  <div className="py-2 text-xs text-amber-700 dark:text-amber-400">
                    This PC is switched on and connected (its network card answered), but its firewall drops ping and
                    every checked port. Its name, workgroup and system details cannot be read, and the tracker cannot be
                    installed over the network until remote management is allowed — use the manual install command on
                    the PC.
                  </div>
                )}
                {r.isServer && <Field label="Note" value="This is the server running Alpha itself" />}
                <Field
                  label="Open ports"
                  value={r.openPorts.length ? r.openPorts.map((p) => PORT_NAMES[p] ?? String(p)).join(', ') : 'none of the checked ports'}
                />
              </Section>

              <Section title="Tracker" icon={ShieldCheck}>
                <Field label="Status" value={STATUS[r.status]?.label} />
                <Field label="Installed version" value={r.version ? `v${r.version}` : ''} />
                <Field label="Version on this server" value={r.latestKnown ? `v${r.latestKnown}` : ''} />
                <Field label="Last seen" value={r.lastSeen ? `${formatRelative(r.lastSeen)} (${formatDateTime(r.lastSeen)})` : ''} />
                {t?.registeredAt && <Field label="Registered" value={formatDateTime(t.registeredAt)} />}
                {job && (
                  <Field
                    label="Last remote install"
                    value={<span>{job.status}{job.method ? ` via ${job.method === 'winrm' ? 'PowerShell remoting' : 'DCOM'}` : ''}{job.message ? ` — ${job.message}` : ''}</span>}
                  />
                )}
              </Section>

              {t ? (
                <>
                  <Section title="System" icon={Cpu}>
                    <Field label="Operating system" value={[t.osName, t.osVersion].filter(Boolean).join(' ')} />
                    <Field label="Maker / model" value={[hw?.manufacturer, hw?.model].filter(Boolean).join(' ')} />
                    <Field label="Serial number" value={hw?.serial} mono />
                    <Field label="Processor" value={hw?.cpu ? `${hw.cpu}${hw.cores ? ` (${hw.cores} cores)` : ''}` : ''} />
                    <Field label={<span className="inline-flex items-center gap-1"><MemoryStick className="h-3.5 w-3.5" /> Memory</span>}
                      value={hw?.ramMb ? `${(hw.ramMb / 1024).toFixed(1)} GB` : ''} />
                    <Field label={<span className="inline-flex items-center gap-1"><HardDrive className="h-3.5 w-3.5" /> Disk</span>}
                      value={hw?.diskGb ? `${hw.diskGb} GB${hw.diskFreeGb !== undefined ? ` (${hw.diskFreeGb} GB free)` : ''}` : ''} />
                  </Section>
                  <Section title="People & place" icon={Users}>
                    <Field label="At the screen" value={t.userAtScreen} />
                    <Field label="Employees" value={t.employees.join(', ')} />
                    <Field label={<span className="inline-flex items-center gap-1"><MapPin className="h-3.5 w-3.5" /> Seat</span>} value={place} />
                  </Section>
                  <Button asChild variant="outline" className="w-full">
                    <Link href={`/device-specs/pcs/${t.machineUuid}`}>
                      <ExternalLink className="mr-2 h-4 w-4" /> Open full PC page
                    </Link>
                  </Button>
                </>
              ) : (
                <div className="flex items-start gap-2 rounded-lg border border-primary/30 bg-primary/5 p-3 text-sm">
                  <Info className="mt-0.5 h-4 w-4 shrink-0 text-primary" />
                  <span>
                    This PC has no tracker reporting to this server, so only what it shows on the network is known.
                    Operating system, hardware, user and employees appear here once the tracker is installed.
                  </span>
                </div>
              )}

              <Button className="w-full" disabled={!canInstall || job?.status === 'running' || job?.status === 'queued'} onClick={() => onInstall(r)}>
                <Download className="mr-2 h-4 w-4" />
                {r.status === 'up_to_date' ? 'Reinstall tracker' : r.installed ? 'Update tracker' : 'Install tracker'}
              </Button>
            </div>
          </>
        )}
      </SheetContent>
    </Sheet>
  );
}

// ─── install ─────────────────────────────────────────────────────────────────

function InstallDialog({ row, deployAdminUser, deployAdminReady, version, onClose, onStarted, onManual }: {
  row: NetDeployRow | null; deployAdminUser: string; deployAdminReady: boolean; version: string;
  onClose: () => void; onStarted: () => void; onManual: () => void;
}) {
  const [useDeploy, setUseDeploy] = useState(false);
  const [user, setUser] = useState('');
  const [password, setPassword] = useState('');
  const [showPassword, setShowPassword] = useState(false);

  useEffect(() => {
    if (row) {
      setUseDeploy(deployAdminReady);
      setUser('');
      setPassword('');
      setShowPassword(false); // always opens hidden
    }
  }, [row, deployAdminReady]);

  const start = useMutation({
    mutationFn: () => netDeployApi.install({
      ip: row!.ip,
      hostname: pcName(row!),
      useDeployAdmin: useDeploy,
      user: useDeploy ? undefined : user.trim(),
      password: useDeploy ? undefined : password,
    }),
    onSuccess: (j) => {
      toast.success(`Installing on ${j.hostname || j.ip}…`, { description: 'This takes a few minutes. The row updates by itself.' });
      setPassword('');
      onStarted();
      onClose();
    },
    onError: (e) => toast.error(errMsg(e)),
  });

  const ready = useDeploy ? deployAdminReady : !!user.trim() && !!password;

  return (
    <Dialog open={!!row} onOpenChange={(v) => { if (!v) onClose(); }}>
      <DialogContent className="max-w-md">
        <DialogHeader>
          <DialogTitle className="flex items-center gap-2"><Download className="h-5 w-5 text-primary" /> Install tracker</DialogTitle>
          <DialogDescription>
            {row && <>On <span className="font-medium text-foreground">{pcName(row) || row.ip}</span> ({row.ip})</>}
            {version && <> — version v{version}</>}. The server starts the installer on the PC over the network; it
            installs silently and replaces an older tracker.
          </DialogDescription>
        </DialogHeader>

        {row && !row.canPush ? (
          <div className="space-y-3">
            <div className="flex items-start gap-2 rounded-lg border border-amber-500/30 bg-amber-500/10 p-3 text-sm text-amber-800 dark:text-amber-300">
              <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0" />
              <span>
                This PC&apos;s firewall blocks remote management (ports 5985 and 135 are closed), so it cannot be installed
                from here. Run the install command on the PC instead.
              </span>
            </div>
            <DialogFooter>
              <Button variant="outline" onClick={onClose}>Close</Button>
              <Button onClick={onManual}><Terminal className="mr-2 h-4 w-4" /> Show install command</Button>
            </DialogFooter>
          </div>
        ) : (
          <form
            onSubmit={(e) => { e.preventDefault(); if (ready) start.mutate(); }}
            className="space-y-4"
          >
            <div className="text-sm font-medium">Administrator account of that PC</div>
            {deployAdminUser && (
              <label className={`flex items-start gap-2 rounded-lg border p-3 text-sm ${deployAdminReady ? '' : 'opacity-60'}`}>
                <Checkbox
                  checked={useDeploy}
                  disabled={!deployAdminReady}
                  onCheckedChange={(v) => setUseDeploy(v === true)}
                  className="mt-0.5"
                />
                <span>
                  Use the OS Deployment account <span className="font-mono">{deployAdminUser}</span>
                  <span className="block text-xs text-muted-foreground">
                    {deployAdminReady
                      ? 'For PCs installed by OS Deployment. The saved password is used.'
                      : 'No password is saved in OS Deployment settings.'}
                  </span>
                </span>
              </label>
            )}
            {!useDeploy && (
              <div className="space-y-3">
                <div className="space-y-1.5">
                  <Label htmlFor="nd-user">User name</Label>
                  <Input id="nd-user" value={user} onChange={(e) => setUser(e.target.value)}
                    placeholder="Administrator or DOMAIN\admin" autoComplete="off" />
                </div>
                <div className="space-y-1.5">
                  <Label htmlFor="nd-pass">Password</Label>
                  <div className="relative">
                    <Input
                      id="nd-pass"
                      type={showPassword ? 'text' : 'password'}
                      value={password}
                      onChange={(e) => setPassword(e.target.value)}
                      autoComplete="new-password"
                      className="pr-10"
                    />
                    <button
                      type="button"
                      onClick={() => setShowPassword((v) => !v)}
                      className="absolute right-2 top-1/2 -translate-y-1/2 rounded p-1 text-muted-foreground hover:text-foreground"
                      aria-label={showPassword ? 'Hide password' : 'Show password'}
                      title={showPassword ? 'Hide password' : 'Show password'}
                    >
                      {showPassword ? <EyeOff className="h-4 w-4" /> : <Eye className="h-4 w-4" />}
                    </button>
                  </div>
                </div>
              </div>
            )}
            <div className="flex items-start gap-2 rounded-lg bg-muted p-3 text-xs text-muted-foreground">
              <KeyRound className="mt-0.5 h-3.5 w-3.5 shrink-0" />
              <span>
                The password is used once for this install and is not saved. A domain admin or the PC&apos;s built-in
                Administrator works; another local admin is blocked by Windows unless remote admin access is allowed on
                that PC.
              </span>
            </div>
            <DialogFooter>
              <Button type="button" variant="ghost" onClick={onManual}>Manual command</Button>
              <Button type="submit" disabled={!ready || start.isPending}>
                {start.isPending ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <Download className="mr-2 h-4 w-4" />}
                Install now
              </Button>
            </DialogFooter>
          </form>
        )}
      </DialogContent>
    </Dialog>
  );
}

// ─── manual command ──────────────────────────────────────────────────────────

function ManualCommandDialog({ open, onOpenChange, data, loading }: {
  open: boolean; onOpenChange: (v: boolean) => void;
  data?: Awaited<ReturnType<typeof netDeployApi.installCommand>>; loading: boolean;
}) {
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent className="max-w-xl">
        <DialogHeader>
          <DialogTitle>Manual install / update command</DialogTitle>
          <DialogDescription>
            For PCs that block remote access. Run this on the PC in an <strong>administrator</strong> PowerShell. It
            downloads this server&apos;s installer and installs (or replaces) the tracker silently.
          </DialogDescription>
        </DialogHeader>
        {loading ? (
          <div className="flex items-center gap-2 py-6 text-sm text-muted-foreground"><Loader2 className="h-4 w-4 animate-spin" /> Loading…</div>
        ) : data?.available ? (
          <div className="space-y-3">
            <div className="flex items-center gap-2 text-sm text-muted-foreground">
              <Clock className="h-4 w-4" /> Version on this server: <span className="font-medium text-foreground">v{data.version || 'unknown'}</span>
            </div>
            <div className="relative">
              <pre className="max-h-48 overflow-auto whitespace-pre-wrap break-all rounded-lg bg-muted p-3 pr-10 font-mono text-xs leading-relaxed">{data.powershell}</pre>
              <Button
                size="icon" variant="ghost" className="absolute right-1 top-1 h-8 w-8"
                onClick={() => { navigator.clipboard.writeText(data.powershell); toast.success('Copied'); }}
                title="Copy"
              >
                <Copy className="h-4 w-4" />
              </Button>
            </div>
            <p className="text-xs text-muted-foreground">{data.note}</p>
            <div className="text-xs text-muted-foreground">
              Download link: <a href={data.downloadUrl} className="break-all font-mono text-primary underline">{data.downloadUrl}</a>
            </div>
          </div>
        ) : (
          <div className="flex items-start gap-2 rounded-lg border border-amber-500/30 bg-amber-500/10 p-3 text-sm text-amber-800 dark:text-amber-300">
            <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0" />
            {data?.note || 'No Windows installer is published on this server yet.'}
          </div>
        )}
      </DialogContent>
    </Dialog>
  );
}

export default function NetDeployPage() {
  return (
    <Suspense fallback={<div className="flex h-64 items-center justify-center"><Loader2 className="h-6 w-6 animate-spin text-primary" /></div>}>
      <NetDeployInner />
    </Suspense>
  );
}
