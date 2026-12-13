'use client';

import { Suspense, useCallback, useEffect, useMemo, useState } from 'react';
import Link from 'next/link';
import { ChevronRight, Laptop, Loader2, RefreshCw, Search } from 'lucide-react';
import { toast } from 'sonner';
import { Button } from '@/components/ui/button';
import { Card, CardContent } from '@/components/ui/card';
import { Input } from '@/components/ui/input';
import { machinesApi, type Machine } from '@/lib/api';
import { formatDateTime } from '@/lib/format';
import { useMachineEvents } from '@/lib/useMachineEvents';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { LiveBadge, OnlineBadge, errMsg } from '@/components/pcs/PcParts';
import { RestrictionsChip } from '@/components/pcs/Restrictions';

function normalizeMac(s: string): string {
  return s.replace(/[^a-fA-F0-9]/g, '').toLowerCase();
}

function matchesSearch(m: Machine, q: string): boolean {
  const needle = q.trim().toLowerCase();
  if (!needle) return true;
  const macNeedle = normalizeMac(needle);
  const hay = [
    m.hostname,
    m.machineId,
    m.osName,
    m.osVersion,
    m.clientVersion,
    m.hardware?.manufacturer,
    m.hardware?.model,
    m.pcStatus?.userAtScreen,
    ...(m.ipAddresses ?? []),
    ...(m.assignments ?? []).flatMap((a) => [a.employeeId, a.employeeName, a.windowsUser]),
  ]
    .filter(Boolean)
    .join(' ')
    .toLowerCase();
  if (hay.includes(needle)) return true;
  if (macNeedle.length >= 4 && normalizeMac(m.macAddress || '').includes(macNeedle)) return true;
  return false;
}

function PcsPageInner() {
  const [machines, setMachines] = useState<Machine[]>([]);
  const [loading, setLoading] = useState(true);
  const [filters, setFilters] = useUrlQueryState({ q: {} }, { q: '' });
  const [searchInput, setSearchInput] = useState(filters.q);

  useEffect(() => {
    const t = setTimeout(() => {
      if (searchInput !== filters.q) setFilters({ q: searchInput });
    }, 300);
    return () => clearTimeout(t);
  }, [searchInput, filters.q, setFilters]);

  useEffect(() => {
    setSearchInput(filters.q);
  }, [filters.q]);

  const load = useCallback(async (quiet = false) => {
    if (!quiet) setLoading(true);
    try {
      const res = await machinesApi.list();
      setMachines(res.machines ?? []);
    } catch (e) {
      if (!quiet) toast.error(errMsg(e));
    } finally {
      if (!quiet) setLoading(false);
    }
  }, []);

  useEffect(() => {
    load();
    // Real-time updates arrive over the WebSocket; this slow refresh only keeps the
    // Online/Offline badges honest when a PC silently disappears.
    const t = setInterval(() => load(true), 30_000);
    return () => clearInterval(t);
  }, [load]);

  const live = useMachineEvents(() => load(true));

  const filtered = useMemo(
    () => machines.filter((m) => matchesSearch(m, filters.q)),
    [machines, filters.q],
  );

  return (
    <div className="space-y-6 p-6">
      <div className="flex items-start justify-between gap-4">
        <div className="flex items-center gap-3">
          <div className="rounded-lg bg-primary/10 p-2">
            <Laptop className="h-6 w-6 text-primary" />
          </div>
          <div>
            <h1 className="text-2xl font-semibold">PCs &amp; Windows accounts</h1>
            <p className="text-sm text-muted-foreground">
              PCs register themselves when Alpha Tracker is installed. Open a PC to assign employees, manage
              its administrator and see what is happening on it.
            </p>
          </div>
        </div>
        <div className="flex items-center gap-2">
          <LiveBadge live={live} />
          <Button variant="outline" size="sm" onClick={() => load()} disabled={loading}>
            <RefreshCw className={`mr-2 h-4 w-4 ${loading ? 'animate-spin' : ''}`} /> Refresh
          </Button>
        </div>
      </div>

      <div className="relative max-w-md">
        <Search className="pointer-events-none absolute left-3 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground" />
        <Input
          value={searchInput}
          onChange={(e) => setSearchInput(e.target.value)}
          placeholder="Search hostname, IP, MAC, employee…"
          className="pl-9"
          aria-label="Search PCs"
        />
      </div>

      {loading && machines.length === 0 ? (
        <div className="flex min-h-[300px] items-center justify-center">
          <Loader2 className="h-8 w-8 animate-spin text-primary" />
        </div>
      ) : machines.length === 0 ? (
        <Card>
          <CardContent className="py-12 text-center text-sm text-muted-foreground">
            No PCs yet. Install Alpha Tracker (with the DLP service) on a PC — it appears here within seconds.
          </CardContent>
        </Card>
      ) : filtered.length === 0 ? (
        <Card>
          <CardContent className="py-12 text-center text-sm text-muted-foreground">
            No PCs match “{filters.q.trim()}”.
          </CardContent>
        </Card>
      ) : (
        <Card>
          <CardContent className="p-0">
            <div className="overflow-x-auto">
              <table className="w-full text-sm">
                <thead>
                  <tr className="border-b text-left text-xs text-muted-foreground">
                    <th className="px-4 py-3 font-medium">PC</th>
                    <th className="px-4 py-3 font-medium">IP address</th>
                    <th className="px-4 py-3 font-medium">MAC address</th>
                    <th className="px-4 py-3 font-medium">Status</th>
                    <th className="px-4 py-3 font-medium">At the screen</th>
                    <th className="px-4 py-3 font-medium">Employees</th>
                    <th className="px-4 py-3 font-medium">Version</th>
                    <th className="px-4 py-3 font-medium">Last seen</th>
                    <th className="px-4 py-3" />
                  </tr>
                </thead>
                <tbody className="divide-y">
                  {filtered.map((m) => {
                    const liveAssign = m.assignments.filter((a) => a.status !== 'removing');
                    const screen = m.online ? m.pcStatus?.userAtScreen : '';
                    return (
                      <tr key={m.id} className="hover:bg-muted/40">
                        <td className="px-4 py-3">
                          <Link href={`/device-specs/pcs/${m.id}`} className="font-medium hover:underline">
                            {m.hostname || m.machineId}
                          </Link>
                          <div className="text-xs text-muted-foreground">
                            {[m.hardware?.manufacturer, m.hardware?.model].filter(Boolean).join(' ')}
                          </div>
                        </td>
                        <td className="px-4 py-3 font-mono text-xs">{m.ipAddresses.join(', ') || '—'}</td>
                        <td className="px-4 py-3 font-mono text-xs whitespace-nowrap">
                          {m.macAddress || '—'}
                        </td>
                        <td className="px-4 py-3">
                          <OnlineBadge online={m.online} />
                          {m.lastUninstall?.status === 'applied' && (
                            <span
                              className="ml-2 rounded bg-destructive/10 px-1.5 py-0.5 text-xs font-medium text-destructive"
                              title={m.lastUninstall.user?.startsWith('local:')
                                ? `Uninstalled on the PC by ${m.lastUninstall.user.slice(6)}`
                                : 'Removed from the web'}
                            >
                              Tracker removed
                            </span>
                          )}
                        </td>
                        <td className="px-4 py-3">
                          {screen ? (
                            <>
                              {screen}
                              {m.pcStatus?.userAtScreenIsEmployee && (
                                <span className="ml-1 text-xs text-muted-foreground">(employee)</span>
                              )}
                              {m.pcStatus?.restrictionsPaused === 'tracking_stopped' && (
                                <div className="text-xs text-amber-600">no restrictions — removed by an admin</div>
                              )}
                              {m.pcStatus?.restrictionsPaused === 'admin_console' && (
                                <div className="text-xs text-muted-foreground">no restrictions — Windows administrator</div>
                              )}
                            </>
                          ) : (
                            <span className="text-muted-foreground">—</span>
                          )}
                        </td>
                        <td className="px-4 py-3">
                          {liveAssign.length === 0 ? (
                            <span className="text-muted-foreground">none</span>
                          ) : (
                            <div className="flex max-w-[380px] flex-wrap gap-1.5">
                              {liveAssign.map((a) => (
                                <RestrictionsChip key={a.employeeId} machine={m} assignment={a} onChanged={() => load(true)} />
                              ))}
                            </div>
                          )}
                        </td>
                        <td className="px-4 py-3 text-xs">{m.clientVersion || '—'}</td>
                        <td className="px-4 py-3 text-xs">{formatDateTime(m.lastSeenAt)}</td>
                        <td className="px-4 py-3 text-right">
                          <Link href={`/device-specs/pcs/${m.id}`}>
                            <Button variant="ghost" size="sm">
                              Manage <ChevronRight className="ml-1 h-4 w-4" />
                            </Button>
                          </Link>
                        </td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
            {filters.q.trim() ? (
              <div className="border-t px-4 py-2 text-xs text-muted-foreground">
                Showing {filtered.length} of {machines.length}
              </div>
            ) : null}
          </CardContent>
        </Card>
      )}
    </div>
  );
}

export default function PcsPage() {
  return (
    <Suspense
      fallback={
        <div className="flex min-h-[300px] items-center justify-center p-6">
          <Loader2 className="h-8 w-8 animate-spin text-primary" />
        </div>
      }
    >
      <PcsPageInner />
    </Suspense>
  );
}
