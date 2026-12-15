'use client';

import { Suspense, useMemo, useState } from 'react';
import {
  Search, Loader2, CheckCircle2, XCircle, AlertTriangle, MonitorDown, Copy, Power,
  HelpCircle, RefreshCw, Download, Clock,
} from 'lucide-react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { toast } from 'sonner';
import {
  Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle,
} from '@/components/ui/dialog';
import { netDeployApi, ApiError, type NetDeployRow } from '@/lib/api';
import { formatRelative } from '@/lib/format';

function errMsg(e: unknown) {
  if (e instanceof ApiError) return e.message;
  return e instanceof Error ? e.message : 'Something went wrong';
}

const STATUS: Record<string, { label: string; cls: string; icon: typeof CheckCircle2 }> = {
  up_to_date: { label: 'Up to date', cls: 'bg-emerald-50 text-emerald-700 border-emerald-200', icon: CheckCircle2 },
  outdated: { label: 'Outdated — update', cls: 'bg-amber-50 text-amber-700 border-amber-200', icon: AlertTriangle },
  installed_unknown: { label: 'Installed (version unknown)', cls: 'bg-amber-50 text-amber-700 border-amber-200', icon: AlertTriangle },
  not_tracked: { label: 'No tracker — install', cls: 'bg-sky-50 text-sky-700 border-sky-200', icon: MonitorDown },
  offline: { label: 'Offline / unreachable', cls: 'bg-slate-100 text-slate-500 border-slate-200', icon: Power },
};

function StatusBadge({ s }: { s: string }) {
  const m = STATUS[s] ?? STATUS.offline;
  const Icon = m.icon;
  return (
    <span className={`inline-flex items-center gap-1 rounded-full border px-2 py-0.5 text-xs font-medium ${m.cls}`}>
      <Icon className="h-3 w-3" /> {m.label}
    </span>
  );
}

function NetDeployInner() {
  const [targets, setTargets] = useState('');
  const [rows, setRows] = useState<NetDeployRow[] | null>(null);
  const [latest, setLatest] = useState('');
  const [online, setOnline] = useState(0);
  const [filter, setFilter] = useState('');
  const [cmdOpen, setCmdOpen] = useState(false);

  const scan = useMutation({
    mutationFn: (t: string) => netDeployApi.scan(t),
    onSuccess: (r) => {
      setRows(r.rows);
      setLatest(r.latestVersion);
      setOnline(r.online);
      if (r.scanned === 0) toast.message('No addresses matched');
      else toast.success(`${r.online} of ${r.scanned} address(es) answered`);
    },
    onError: (e) => toast.error(errMsg(e)),
  });

  const cmd = useQuery({
    queryKey: ['net-deploy-command'],
    queryFn: () => netDeployApi.installCommand(),
    enabled: cmdOpen,
  });

  const shown = useMemo(() => {
    if (!rows) return [];
    const q = filter.trim().toLowerCase();
    if (!q) return rows;
    return rows.filter((r) => r.ip.includes(q) || r.hostname.toLowerCase().includes(q) || (STATUS[r.status]?.label ?? '').toLowerCase().includes(q));
  }, [rows, filter]);

  const counts = useMemo(() => {
    const c = { up: 0, out: 0, none: 0, off: 0 };
    for (const r of rows ?? []) {
      if (r.status === 'up_to_date') c.up++;
      else if (r.status === 'outdated' || r.status === 'installed_unknown') c.out++;
      else if (r.status === 'not_tracked') c.none++;
      else c.off++;
    }
    return c;
  }, [rows]);

  const submit = (e: React.FormEvent) => {
    e.preventDefault();
    if (targets.trim()) scan.mutate(targets.trim());
  };

  return (
    <div className="mx-auto max-w-6xl space-y-6 p-6">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h1 className="text-2xl font-semibold text-slate-900">Network Deploy</h1>
          <p className="mt-1 text-sm text-slate-500">
            Scan a network for PCs and see where the tracker is installed. Outdated or missing ones get a one-line
            install command you run on the PC.
          </p>
        </div>
        <button
          onClick={() => setCmdOpen(true)}
          className="inline-flex items-center gap-2 rounded-lg border border-slate-300 bg-white px-3 py-2 text-sm font-medium text-slate-700 hover:bg-slate-50"
        >
          <Download className="h-4 w-4" /> Install / update command
        </button>
      </div>

      <form onSubmit={submit} className="rounded-xl border border-slate-200 bg-white p-4 shadow-sm">
        <label className="text-sm font-medium text-slate-700">Networks or addresses to scan</label>
        <p className="mt-0.5 text-xs text-slate-500">
          One or more, separated by commas or new lines. Examples:
          <span className="font-mono"> 10.60.20.x</span>,
          <span className="font-mono"> 10.60.20.0/24</span>,
          <span className="font-mono"> 10.60.20.10-50</span>,
          <span className="font-mono"> 10.60.20.11</span>. Office (private) addresses only; up to 1024 per scan.
        </p>
        <div className="mt-2 flex gap-2">
          <textarea
            value={targets}
            onChange={(e) => setTargets(e.target.value)}
            rows={2}
            placeholder="10.60.20.x"
            className="flex-1 rounded-lg border border-slate-300 px-3 py-2 font-mono text-sm focus:border-sky-500 focus:outline-none"
          />
          <button
            type="submit"
            disabled={scan.isPending || !targets.trim()}
            className="inline-flex items-center gap-2 self-start rounded-lg bg-sky-600 px-4 py-2 text-sm font-medium text-white hover:bg-sky-700 disabled:opacity-60"
          >
            {scan.isPending ? <Loader2 className="h-4 w-4 animate-spin" /> : <Search className="h-4 w-4" />}
            Scan
          </button>
        </div>
        {scan.isPending && (
          <p className="mt-2 text-xs text-slate-500">
            Checking each address (about a second each for PCs that are off)…
          </p>
        )}
      </form>

      {rows && (
        <>
          <div className="grid grid-cols-2 gap-3 sm:grid-cols-5">
            {[
              { label: 'Online', value: online, cls: 'text-slate-900' },
              { label: 'Up to date', value: counts.up, cls: 'text-emerald-600' },
              { label: 'Need update', value: counts.out, cls: 'text-amber-600' },
              { label: 'No tracker', value: counts.none, cls: 'text-sky-600' },
              { label: 'Offline', value: counts.off, cls: 'text-slate-400' },
            ].map((t) => (
              <div key={t.label} className="rounded-xl border border-slate-200 bg-white p-3 text-center shadow-sm">
                <div className={`text-2xl font-semibold ${t.cls}`}>{t.value}</div>
                <div className="text-xs text-slate-500">{t.label}</div>
              </div>
            ))}
          </div>

          <div className="rounded-xl border border-slate-200 bg-white shadow-sm">
            <div className="flex items-center justify-between gap-2 border-b border-slate-100 p-3">
              <div className="relative flex-1 max-w-xs">
                <Search className="pointer-events-none absolute left-2.5 top-2.5 h-4 w-4 text-slate-400" />
                <input
                  value={filter}
                  onChange={(e) => setFilter(e.target.value)}
                  placeholder="Filter by IP, name or status"
                  className="w-full rounded-lg border border-slate-300 py-2 pl-8 pr-3 text-sm focus:border-sky-500 focus:outline-none"
                />
              </div>
              <button
                onClick={() => targets.trim() && scan.mutate(targets.trim())}
                disabled={scan.isPending}
                className="inline-flex items-center gap-1.5 rounded-lg border border-slate-300 px-3 py-2 text-sm text-slate-600 hover:bg-slate-50 disabled:opacity-60"
              >
                <RefreshCw className={`h-4 w-4 ${scan.isPending ? 'animate-spin' : ''}`} /> Re-scan
              </button>
            </div>
            <div className="overflow-x-auto">
              <table className="w-full text-sm">
                <thead>
                  <tr className="border-b border-slate-100 text-left text-xs uppercase tracking-wide text-slate-500">
                    <th className="px-3 py-2 font-medium">IP</th>
                    <th className="px-3 py-2 font-medium">PC name</th>
                    <th className="px-3 py-2 font-medium">Status</th>
                    <th className="px-3 py-2 font-medium">Version</th>
                    <th className="px-3 py-2 font-medium">Last seen</th>
                    <th className="px-3 py-2 font-medium">Reachable</th>
                  </tr>
                </thead>
                <tbody>
                  {shown.map((r) => (
                    <tr key={r.ip} className="border-b border-slate-50 last:border-0 hover:bg-slate-50/60">
                      <td className="px-3 py-2 font-mono text-slate-800">{r.ip}</td>
                      <td className="px-3 py-2 text-slate-700">{r.hostname || <span className="text-slate-400">—</span>}</td>
                      <td className="px-3 py-2"><StatusBadge s={r.status} /></td>
                      <td className="px-3 py-2 text-slate-600">
                        {r.version || <span className="text-slate-400">—</span>}
                        {r.status === 'outdated' && r.latestKnown && (
                          <span className="text-slate-400"> → {r.latestKnown}</span>
                        )}
                      </td>
                      <td className="px-3 py-2 text-slate-500">{r.lastSeen ? formatRelative(r.lastSeen) : '—'}</td>
                      <td className="px-3 py-2">
                        {r.reachable ? (
                          <span className="inline-flex items-center gap-1 text-xs text-slate-600">
                            <CheckCircle2 className="h-3.5 w-3.5 text-emerald-500" />
                            {r.pingMs >= 0 ? `${r.pingMs} ms` : 'yes'}
                            {r.fileSharing && <span className="text-slate-400">· sharing</span>}
                          </span>
                        ) : (
                          <span className="inline-flex items-center gap-1 text-xs text-slate-400">
                            <XCircle className="h-3.5 w-3.5" /> off
                          </span>
                        )}
                      </td>
                    </tr>
                  ))}
                  {shown.length === 0 && (
                    <tr>
                      <td colSpan={6} className="px-3 py-10 text-center text-sm text-slate-400">
                        No PCs match.
                      </td>
                    </tr>
                  )}
                </tbody>
              </table>
            </div>
          </div>

          {(counts.out > 0 || counts.none > 0) && (
            <div className="flex items-start gap-2 rounded-lg border border-sky-200 bg-sky-50 p-3 text-sm text-sky-800">
              <HelpCircle className="mt-0.5 h-4 w-4 shrink-0" />
              <div>
                {counts.out + counts.none} PC(s) need the tracker installed or updated. Use
                <button onClick={() => setCmdOpen(true)} className="mx-1 font-medium underline">Install / update command</button>
                and run it on each of those PCs (as administrator). The same line replaces an older tracker.
              </div>
            </div>
          )}
        </>
      )}

      <Dialog open={cmdOpen} onOpenChange={setCmdOpen}>
        <DialogContent className="max-w-xl">
          <DialogHeader>
            <DialogTitle>Install or update command</DialogTitle>
            <DialogDescription>
              Run this on the PC in an <strong>administrator</strong> PowerShell. It downloads this server&apos;s
              installer and installs (or replaces) the tracker silently.
            </DialogDescription>
          </DialogHeader>
          {cmd.isLoading ? (
            <div className="flex items-center gap-2 py-6 text-sm text-slate-500"><Loader2 className="h-4 w-4 animate-spin" /> Loading…</div>
          ) : cmd.data?.available ? (
            <div className="space-y-3">
              <div className="flex items-center gap-2 text-sm text-slate-600">
                <Clock className="h-4 w-4" /> Version on this server: <span className="font-medium">{cmd.data.version || 'unknown'}</span>
              </div>
              <div className="relative">
                <pre className="max-h-48 overflow-auto rounded-lg bg-slate-900 p-3 pr-10 font-mono text-xs leading-relaxed text-slate-100">{cmd.data.powershell}</pre>
                <button
                  onClick={() => { navigator.clipboard.writeText(cmd.data!.powershell); toast.success('Copied'); }}
                  className="absolute right-2 top-2 rounded-md bg-slate-700 p-1.5 text-slate-200 hover:bg-slate-600"
                  title="Copy"
                >
                  <Copy className="h-4 w-4" />
                </button>
              </div>
              <p className="text-xs text-slate-500">{cmd.data.note}</p>
              <div className="text-xs text-slate-500">
                Or download link:{' '}
                <a href={cmd.data.downloadUrl} className="font-mono text-sky-600 underline break-all">{cmd.data.downloadUrl}</a>
              </div>
            </div>
          ) : (
            <div className="flex items-start gap-2 rounded-lg border border-amber-200 bg-amber-50 p-3 text-sm text-amber-800">
              <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0" />
              {cmd.data?.note || 'No Windows installer is published on this server yet.'}
            </div>
          )}
        </DialogContent>
      </Dialog>
    </div>
  );
}

export default function NetDeployPage() {
  return (
    <Suspense fallback={<div className="flex h-64 items-center justify-center"><Loader2 className="h-6 w-6 animate-spin text-slate-400" /></div>}>
      <NetDeployInner />
    </Suspense>
  );
}
