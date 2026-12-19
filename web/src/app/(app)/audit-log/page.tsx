'use client'

import { useMemo, useState } from 'react';
import { useQuery, keepPreviousData } from '@tanstack/react-query';
import { Download, RefreshCw, Search, ChevronLeft, ChevronRight } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { auditLogApi, type AuditLogParams, type AuditRow } from '@/lib/api';

const PER_PAGE = 50;

const actionColors: Record<string, string> = {
  login: 'bg-info/15 text-info',
  logout: 'bg-muted text-muted-foreground',
  create: 'bg-success/15 text-success',
  update: 'bg-warning/15 text-warning',
  delete: 'bg-destructive/15 text-destructive',
  export: 'bg-primary/15 text-primary',
  download: 'bg-primary/15 text-primary',
};

const ACTIONS = ['login', 'logout', 'create', 'update', 'delete', 'export', 'download'];

function isoDay(d: Date) {
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
}

function label(s: string) {
  return s.replace(/[-_]/g, ' ').replace(/^\w/, (c) => c.toUpperCase());
}

function describe(r: AuditRow) {
  if (r.source === 'login') {
    return r.detail ? label(r.detail) : 'Sign-in';
  }
  return r.target ? `${r.path}  (${r.target})` : r.path;
}

export default function AuditLogPage() {
  const today = useMemo(() => new Date(), []);
  const [from, setFrom] = useState(isoDay(new Date(today.getTime() - 7 * 86400000)));
  const [to, setTo] = useState(isoDay(today));
  const [category, setCategory] = useState('');
  const [action, setAction] = useState('');
  const [result, setResult] = useState('');
  const [searchInput, setSearchInput] = useState('');
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(1);
  const [exporting, setExporting] = useState(false);
  const [exportError, setExportError] = useState('');

  const params: AuditLogParams = {
    from: from || undefined,
    to: to || undefined,
    category: category || undefined,
    action: action || undefined,
    result: result || undefined,
    search: search || undefined,
  };

  const q = useQuery({
    queryKey: ['audit-log', params, page],
    queryFn: () => auditLogApi.list({ ...params, page, perPage: PER_PAGE }),
    placeholderData: keepPreviousData,
    refetchInterval: 30000,
  });

  const rows = q.data?.data ?? [];
  const totalPages = Math.max(1, q.data?.totalPages ?? 1);
  const categories = q.data?.categories ?? [];

  function update(set: (v: string) => void) {
    return (v: string) => { set(v); setPage(1); };
  }

  async function exportCsv() {
    setExporting(true);
    setExportError('');
    try {
      const res = await auditLogApi.exportCsv(params);
      if (!res.ok) throw new Error(`Export failed (${res.status})`);
      const blob = await res.blob();
      const url = URL.createObjectURL(blob);
      const a = document.createElement('a');
      a.href = url;
      a.download = `audit-log-${from || 'all'}-to-${to || 'now'}.csv`;
      a.click();
      URL.revokeObjectURL(url);
    } catch (e) {
      setExportError(e instanceof Error ? e.message : 'Export failed');
    } finally {
      setExporting(false);
    }
  }

  const fieldCls = 'bg-card border border-border rounded-lg px-3 py-2 text-sm text-foreground';

  return (
    <div className="space-y-4 animate-fade-in">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div className="flex flex-wrap gap-3 items-center">
          <input type="date" value={from} onChange={(e) => update(setFrom)(e.target.value)} className={fieldCls} aria-label="From" />
          <input type="date" value={to} onChange={(e) => update(setTo)(e.target.value)} className={fieldCls} aria-label="To" />
          <select value={category} onChange={(e) => update(setCategory)(e.target.value)} className={fieldCls} aria-label="Area">
            <option value="">All areas</option>
            {categories.map((c) => <option key={c} value={c}>{c === 'auth' ? 'Sign-in & security' : label(c)}</option>)}
          </select>
          <select value={action} onChange={(e) => update(setAction)(e.target.value)} className={fieldCls} aria-label="Action">
            <option value="">All actions</option>
            {ACTIONS.map((a) => <option key={a} value={a}>{label(a)}</option>)}
          </select>
          <select value={result} onChange={(e) => update(setResult)(e.target.value)} className={fieldCls} aria-label="Result">
            <option value="">All results</option>
            <option value="success">Success</option>
            <option value="failure">Failure</option>
          </select>
          <form
            onSubmit={(e) => { e.preventDefault(); setSearch(searchInput.trim()); setPage(1); }}
            className="relative"
          >
            <Search className="w-4 h-4 absolute left-2.5 top-1/2 -translate-y-1/2 text-muted-foreground" />
            <input
              value={searchInput}
              onChange={(e) => setSearchInput(e.target.value)}
              placeholder="Actor, email, IP, path…"
              className={`${fieldCls} pl-8 w-56`}
              aria-label="Search"
            />
          </form>
        </div>
        <div className="flex gap-2">
          <Button variant="outline" size="sm" className="gap-1" onClick={() => q.refetch()} disabled={q.isFetching}>
            <RefreshCw className={`w-4 h-4 ${q.isFetching ? 'animate-spin' : ''}`} /> Refresh
          </Button>
          <Button variant="outline" size="sm" className="gap-1" onClick={exportCsv} disabled={exporting}>
            <Download className="w-4 h-4" /> {exporting ? 'Exporting…' : 'Export CSV'}
          </Button>
        </div>
      </div>

      {exportError && <p className="text-sm text-destructive">{exportError}</p>}
      {q.isError && (
        <p className="text-sm text-destructive">
          Could not load the audit log: {q.error instanceof Error ? q.error.message : 'unknown error'}
        </p>
      )}

      <div className="bg-card rounded-xl border border-border overflow-x-auto">
        <table className="w-full min-w-[900px]">
          <thead>
            <tr className="border-b border-border">
              {['Time', 'Actor', 'Action', 'Area', 'What', 'IP Address', 'Result'].map((h) => (
                <th key={h} className="text-left px-4 py-3 text-sm font-semibold text-muted-foreground">{h}</th>
              ))}
            </tr>
          </thead>
          <tbody>
            {q.isLoading && (
              <tr><td colSpan={7} className="px-4 py-8 text-center text-sm text-muted-foreground">Loading…</td></tr>
            )}
            {!q.isLoading && rows.length === 0 && (
              <tr><td colSpan={7} className="px-4 py-8 text-center text-sm text-muted-foreground">No events in this range.</td></tr>
            )}
            {rows.map((r) => (
              <tr key={`${r.source}-${r.id}`} className="border-b border-border last:border-0 hover:bg-muted/30">
                <td className="px-4 py-3 text-xs font-mono text-muted-foreground whitespace-nowrap">
                  {new Date(r.createdAt).toLocaleString()}
                </td>
                <td className="px-4 py-3 text-sm">
                  <div className="font-medium text-foreground">{r.actorName || r.email || '—'}</div>
                  {r.actorName && r.email && <div className="text-xs text-muted-foreground">{r.email}</div>}
                </td>
                <td className="px-4 py-3">
                  <span className={`px-2.5 py-1 rounded-full text-xs font-medium ${actionColors[r.action] || 'bg-muted text-muted-foreground'}`}>
                    {label(r.action || r.method)}
                  </span>
                </td>
                <td className="px-4 py-3 text-sm text-muted-foreground">{r.category === 'auth' ? 'Sign-in' : label(r.category)}</td>
                <td className="px-4 py-3 text-xs font-mono text-muted-foreground max-w-[380px] truncate" title={describe(r)}>
                  {r.source === 'action' && r.method && <span className="text-foreground mr-1">{r.method}</span>}
                  {describe(r)}
                </td>
                <td className="px-4 py-3 text-xs font-mono text-muted-foreground">{r.ipAddress || '—'}</td>
                <td className="px-4 py-3">
                  <span
                    className={`px-2.5 py-1 rounded-full text-xs font-medium ${r.result === 'success' ? 'bg-success/15 text-success' : 'bg-destructive/15 text-destructive'}`}
                    title={r.status ? `HTTP ${r.status}` : undefined}
                  >
                    {r.result === 'success' ? 'Success' : 'Failure'}
                  </span>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>

      <div className="flex items-center justify-between text-sm text-muted-foreground">
        <span>{q.data ? `${q.data.total.toLocaleString()} events` : ''}</span>
        <div className="flex items-center gap-2">
          <Button variant="outline" size="sm" onClick={() => setPage((p) => Math.max(1, p - 1))} disabled={page <= 1} aria-label="Previous page">
            <ChevronLeft className="w-4 h-4" />
          </Button>
          <span>Page {page} of {totalPages}</span>
          <Button variant="outline" size="sm" onClick={() => setPage((p) => Math.min(totalPages, p + 1))} disabled={page >= totalPages} aria-label="Next page">
            <ChevronRight className="w-4 h-4" />
          </Button>
        </div>
      </div>
    </div>
  );
}
