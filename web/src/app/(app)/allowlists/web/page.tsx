'use client';

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { motion } from 'framer-motion';
import { AlertTriangle, Globe2, Loader2, Lock, Pencil, Plus, Search, Trash2 } from 'lucide-react';
import {
  keepPreviousData,
  useInfiniteQuery,
  useMutation,
  useQuery,
  useQueryClient,
} from '@tanstack/react-query';
import { toast } from 'sonner';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Switch } from '@/components/ui/switch';
import { Dialog, DialogContent, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/components/ui/select';
import { dlpApi, type AllowHostRow } from '@/lib/api';
import { formatDateTime } from '@/lib/format';
import { useUrlQueryState } from '@/hooks/use-url-query-state';

const PER_PAGE = 30;

/** A 404 means the host row was already removed (stale list) — refresh instead of erroring. */
function isNotFound(err: unknown): boolean {
  return (
    typeof err === 'object' &&
    err !== null &&
    'status' in err &&
    (err as { status?: number }).status === 404
  );
}

function WebAllowListsInner() {
  const qc = useQueryClient();
  const [filters, setFilters] = useUrlQueryState(
    { q: {}, createdBy: {}, enabled: {} },
    { q: '', createdBy: '', enabled: '' },
    { debounceMs: 300 },
  );
  const [dialogOpen, setDialogOpen] = useState(false);
  const [editing, setEditing] = useState<AllowHostRow | null>(null);
  const [host, setHost] = useState('');
  const [note, setNote] = useState('');

  const settings = useQuery({
    queryKey: ['dlp-lockdown'],
    queryFn: () => dlpApi.lockdown.get(),
  });

  const listQuery = useInfiniteQuery({
    queryKey: ['dlp-allow-hosts', filters],
    queryFn: ({ pageParam }) =>
      dlpApi.lockdown.hosts.list({
        q: filters.q || undefined,
        createdBy: filters.createdBy || undefined,
        enabled: filters.enabled || undefined,
        page: pageParam,
        perPage: PER_PAGE,
      }),
    initialPageParam: 1,
    getNextPageParam: (last) =>
      last.page * last.perPage < last.total ? last.page + 1 : undefined,
    placeholderData: keepPreviousData,
  });

  const sentinelRef = useRef<HTMLDivElement | null>(null);
  useEffect(() => {
    const el = sentinelRef.current;
    if (!el) return;
    const obs = new IntersectionObserver(
      (entries) => {
        if (entries[0]?.isIntersecting && listQuery.hasNextPage && !listQuery.isFetchingNextPage) {
          listQuery.fetchNextPage();
        }
      },
      { rootMargin: '200px' },
    );
    obs.observe(el);
    return () => obs.disconnect();
  }, [listQuery.hasNextPage, listQuery.isFetchingNextPage, listQuery.fetchNextPage]);

  const hosts = useMemo(
    () => (listQuery.data?.pages ?? []).flatMap((p) => p.hosts),
    [listQuery.data],
  );
  const total = listQuery.data?.pages[0]?.total ?? 0;

  const creators = useMemo(() => {
    const map = new Map<string, string>();
    for (const h of hosts) {
      if (h.createdBy && h.createdByName) map.set(h.createdBy, h.createdByName);
    }
    return [...map.entries()].sort((a, b) => a[1].localeCompare(b[1]));
  }, [hosts]);

  const openCreate = () => {
    setEditing(null);
    setHost('');
    setNote('');
    setDialogOpen(true);
  };

  const openEdit = (row: AllowHostRow) => {
    setEditing(row);
    setHost(row.host);
    setNote(row.note ?? '');
    setDialogOpen(true);
  };

  const switchMutation = useMutation({
    mutationFn: async (lockdown: boolean) => {
      const res = await dlpApi.lockdown.update({ lockdown });
      const pub = await dlpApi.rules.publish();
      return { res, pub };
    },
    onSuccess: ({ res, pub }) => {
      qc.setQueryData(['dlp-lockdown'], res);
      toast.success(
        res.lockdown ? `Default-deny on · policy v${pub.policyVersion}` : `Open browsing · policy v${pub.policyVersion}`,
        { description: 'Employee PCs will refresh on the next policy poll.' },
      );
    },
    onError: (err: Error) => toast.error('Failed to update', { description: err.message }),
  });

  const saveMutation = useMutation({
    mutationFn: async () => {
      const wasEdit = !!editing;
      if (editing) {
        await dlpApi.lockdown.hosts.update(editing.id, { host, note });
      } else {
        await dlpApi.lockdown.hosts.create({ host, note });
      }
      const pub = await dlpApi.rules.publish();
      return { wasEdit, pub };
    },
    onSuccess: ({ wasEdit, pub }) => {
      qc.invalidateQueries({ queryKey: ['dlp-allow-hosts'] });
      qc.invalidateQueries({ queryKey: ['dlp-lockdown'] });
      setDialogOpen(false);
      toast.success(
        wasEdit ? `Host updated · policy v${pub.policyVersion}` : `Host added · policy v${pub.policyVersion}`,
        { description: 'Employee PCs will refresh on the next policy poll.' },
      );
    },
    onError: (err: Error) => {
      if (isNotFound(err)) {
        qc.invalidateQueries({ queryKey: ['dlp-allow-hosts'] });
        setDialogOpen(false);
        toast.info('That host was already removed', {
          description: 'The list has been refreshed.',
        });
        return;
      }
      toast.error('Save failed', { description: err.message });
    },
  });

  const deleteMutation = useMutation({
    mutationFn: async (id: number) => {
      await dlpApi.lockdown.hosts.remove(id);
      return dlpApi.rules.publish();
    },
    onSuccess: (pub) => {
      qc.invalidateQueries({ queryKey: ['dlp-allow-hosts'] });
      qc.invalidateQueries({ queryKey: ['dlp-lockdown'] });
      toast.success(`Host removed · policy v${pub.policyVersion}`);
    },
    onError: (err: Error) => {
      if (isNotFound(err)) {
        qc.invalidateQueries({ queryKey: ['dlp-allow-hosts'] });
        toast.info('That host was already removed', {
          description: 'The list has been refreshed.',
        });
        return;
      }
      toast.error('Delete failed', { description: err.message });
    },
  });

  // Same as Web Blocker: draft update then auto-publish so agents pick it up.
  const toggleMutation = useMutation({
    mutationFn: async ({ id, enabled }: { id: number; enabled: boolean }) => {
      const row = await dlpApi.lockdown.hosts.update(id, { enabled });
      const pub = await dlpApi.rules.publish();
      return { row, pub };
    },
    onSuccess: ({ row, pub }) => {
      qc.invalidateQueries({ queryKey: ['dlp-allow-hosts'] });
      qc.invalidateQueries({ queryKey: ['dlp-lockdown'] });
      toast.success(
        row.enabled
          ? `Host active · policy v${pub.policyVersion}`
          : `Host inactive · policy v${pub.policyVersion}`,
        { description: 'Employee PCs will refresh on the next policy poll.' },
      );
    },
    onError: (err: Error) => {
      if (isNotFound(err)) {
        // The row was deleted elsewhere — drop the stale toggle and refresh the list.
        qc.invalidateQueries({ queryKey: ['dlp-allow-hosts'] });
        toast.info('That host was already removed', {
          description: 'The list has been refreshed.',
        });
        return;
      }
      toast.error('Failed to update status', { description: err.message });
    },
  });

  return (
    <div className="space-y-4 animate-fade-in">
      <div className="flex items-start justify-between gap-3 flex-wrap">
        <div>
          <h1 className="text-xl font-display font-bold text-foreground flex items-center gap-2">
            <Globe2 className="w-5 h-5 text-primary" />
            Web Allow Lists
          </h1>
          <p className="text-sm text-muted-foreground mt-1">
            After login, Windows PCs block every site by default. Add or toggle hosts here —
            each change publishes automatically (plus platform hosts).
          </p>
        </div>
        <Button onClick={openCreate} className="gradient-primary text-primary-foreground">
          <Plus className="w-4 h-4 mr-1" /> Add host
        </Button>
      </div>

      <div className="bg-card rounded-xl border border-border p-4 shadow-card flex items-start justify-between gap-3 flex-wrap">
        <div className="min-w-0">
          <h2 className="font-display font-bold text-foreground flex items-center gap-2 text-sm">
            <Lock className="w-4 h-4 text-primary" /> Default-deny web
          </h2>
          <p className="text-xs text-muted-foreground mt-0.5">
            Leave On. Turn Off only to open general browsing (publishes immediately).
          </p>
          {(settings.data?.platformAllow?.length ?? 0) > 0 && (
            <div className="flex flex-wrap gap-1 mt-2">
              {settings.data!.platformAllow.map((d) => (
                <code
                  key={d}
                  className="bg-muted px-1.5 py-0.5 rounded text-[10px] text-muted-foreground"
                >
                  {d}
                </code>
              ))}
            </div>
          )}
        </div>
        <label className="inline-flex items-center gap-2 cursor-pointer">
          <Switch
            checked={settings.data?.lockdown ?? false}
            disabled={settings.isLoading || switchMutation.isPending}
            onCheckedChange={(checked) => switchMutation.mutate(checked)}
            aria-label="Toggle default-deny web"
          />
          <span
            className={`text-xs font-medium ${settings.data?.lockdown ? 'text-success' : 'text-muted-foreground'}`}
          >
            {settings.data?.lockdown ? 'On' : 'Off'}
          </span>
        </label>
      </div>

      {settings.data?.lockdown && total === 0 && !listQuery.isLoading && (
        <div className="bg-destructive/10 border border-destructive/30 rounded-xl p-4 flex items-start gap-3">
          <AlertTriangle className="w-5 h-5 text-destructive shrink-0 mt-0.5" />
          <div className="text-sm">
            <p className="font-semibold text-foreground">Default-deny is on with no allowed hosts.</p>
            <p className="text-muted-foreground mt-0.5">
              Every website is blocked on employee PCs and nothing is allowed through. Add the hosts your
              officers need (the platform hosts above are allowed automatically), or turn Default-deny off, so
              legitimate customs software keeps working.
            </p>
          </div>
        </div>
      )}

      <div className="flex flex-wrap items-center gap-2">
        <div className="flex items-center bg-card border border-border rounded-lg px-3 py-2 gap-2 min-w-[14rem] flex-1 max-w-sm">
          <Search className="w-4 h-4 text-muted-foreground shrink-0" />
          <input
            value={filters.q}
            onChange={(e) => setFilters({ q: e.target.value })}
            placeholder="Search hosts or notes…"
            className="bg-transparent border-none outline-none text-sm flex-1 text-foreground placeholder:text-muted-foreground"
          />
        </div>
        <Select
          value={filters.createdBy || '__all__'}
          onValueChange={(v) => setFilters({ createdBy: v === '__all__' ? '' : v })}
        >
          <SelectTrigger className="w-[180px] h-9">
            <SelectValue placeholder="Created by" />
          </SelectTrigger>
          <SelectContent>
            <SelectItem value="__all__">All creators</SelectItem>
            {creators.map(([id, name]) => (
              <SelectItem key={id} value={id}>
                {name}
              </SelectItem>
            ))}
          </SelectContent>
        </Select>
        <Select
          value={filters.enabled || '__all__'}
          onValueChange={(v) => setFilters({ enabled: v === '__all__' ? '' : v })}
        >
          <SelectTrigger className="w-[140px] h-9">
            <SelectValue placeholder="Status" />
          </SelectTrigger>
          <SelectContent>
            <SelectItem value="__all__">All status</SelectItem>
            <SelectItem value="true">Active</SelectItem>
            <SelectItem value="false">Inactive</SelectItem>
          </SelectContent>
        </Select>
        <span className="text-xs text-muted-foreground ml-auto">
          {total} / {settings.data?.maxAllowHosts ?? '—'} hosts
        </span>
      </div>

      {listQuery.isLoading && (
        <div className="flex justify-center py-12">
          <Loader2 className="w-6 h-6 animate-spin text-primary" />
        </div>
      )}
      {listQuery.isError && (
        <p className="text-sm text-destructive">Failed to load web allow list</p>
      )}

      {!listQuery.isLoading && !listQuery.isError && (
        <div className="bg-card rounded-xl border border-border overflow-x-auto shadow-card">
          <table className="w-full min-w-[720px]">
            <thead>
              <tr className="border-b border-border">
                {['Host', 'Note', 'Created by', 'Created', ''].map((h) => (
                  <th
                    key={h || 'actions'}
                    className="text-left px-4 py-3 text-sm font-semibold text-muted-foreground"
                  >
                    {h}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {hosts.length === 0 && (
                <tr>
                  <td colSpan={5} className="px-4 py-10 text-center text-sm text-muted-foreground">
                    No allowed hosts yet. Add a site, then Publish.
                  </td>
                </tr>
              )}
              {hosts.map((row, i) => (
                <motion.tr
                  key={row.id}
                  initial={{ opacity: 0 }}
                  animate={{ opacity: 1 }}
                  transition={{ delay: Math.min(i, 20) * 0.02 }}
                  className="border-b border-border last:border-0 hover:bg-muted/30"
                >
                  <td className="px-4 py-3 font-mono text-sm break-all">{row.host}</td>
                  <td className="px-4 py-3 text-sm text-muted-foreground max-w-[12rem] truncate">
                    {row.note || '—'}
                  </td>
                  <td className="px-4 py-3 text-sm">
                    {row.createdByName || <span className="text-muted-foreground">—</span>}
                  </td>
                  <td className="px-4 py-3 text-xs text-muted-foreground whitespace-nowrap">
                    {formatDateTime(row.createdAt)}
                  </td>
                  <td className="px-4 py-3 text-right whitespace-nowrap">
                    <label className="inline-flex items-center gap-2 cursor-pointer mr-2 align-middle">
                      <Switch
                        checked={row.enabled}
                        disabled={toggleMutation.isPending}
                        onCheckedChange={(checked) =>
                          toggleMutation.mutate({ id: row.id, enabled: checked })
                        }
                        aria-label={row.enabled ? 'Deactivate host' : 'Activate host'}
                      />
                      <span
                        className={`text-xs font-medium ${
                          row.enabled ? 'text-success' : 'text-muted-foreground'
                        }`}
                      >
                        {row.enabled ? 'Active' : 'Inactive'}
                      </span>
                    </label>
                    <Button
                      size="icon"
                      variant="ghost"
                      className="h-8 w-8"
                      onClick={() => openEdit(row)}
                      aria-label="Edit"
                    >
                      <Pencil className="w-4 h-4" />
                    </Button>
                    <Button
                      size="icon"
                      variant="ghost"
                      className="h-8 w-8 text-destructive"
                      disabled={deleteMutation.isPending}
                      onClick={() => {
                        if (confirm(`Remove ${row.host} from the allow list?`)) {
                          deleteMutation.mutate(row.id);
                        }
                      }}
                      aria-label="Delete"
                    >
                      <Trash2 className="w-4 h-4" />
                    </Button>
                  </td>
                </motion.tr>
              ))}
            </tbody>
          </table>
          <div ref={sentinelRef} className="h-8 flex items-center justify-center">
            {listQuery.isFetchingNextPage && (
              <Loader2 className="w-4 h-4 animate-spin text-primary" />
            )}
          </div>
        </div>
      )}

      <Dialog open={dialogOpen} onOpenChange={setDialogOpen}>
        <DialogContent className="sm:max-w-md">
          <DialogHeader>
            <DialogTitle className="font-display">
              {editing ? 'Edit host' : 'Add host'}
            </DialogTitle>
          </DialogHeader>
          <div className="space-y-3 mt-2">
            <div>
              <label className="text-xs font-medium text-muted-foreground">Host</label>
              <Input
                value={host}
                onChange={(e) => setHost(e.target.value)}
                placeholder="contoso.sharepoint.com or 192.168.1.10:3000"
                className="mt-1 font-mono text-sm"
              />
              <p className="mt-1 text-xs text-muted-foreground">
                Opens HTTP (80) and HTTPS (443). For an app on another port, add it after a colon,
                e.g. <span className="font-mono">192.168.1.10:3000</span>.
              </p>
            </div>
            <div>
              <label className="text-xs font-medium text-muted-foreground">Note (optional)</label>
              <Input
                value={note}
                onChange={(e) => setNote(e.target.value)}
                placeholder="Why this site is allowed"
                className="mt-1"
              />
            </div>
            <div className="flex justify-end gap-2 pt-2">
              <Button variant="ghost" onClick={() => setDialogOpen(false)}>
                Cancel
              </Button>
              <Button
                disabled={!host.trim() || saveMutation.isPending}
                onClick={() => saveMutation.mutate()}
              >
                {saveMutation.isPending && <Loader2 className="w-4 h-4 animate-spin mr-1" />}
                Save
              </Button>
            </div>
          </div>
        </DialogContent>
      </Dialog>
    </div>
  );
}

export default function WebAllowListsPage() {
  return (
    <Suspense
      fallback={
        <div className="flex justify-center py-12">
          <Loader2 className="w-6 h-6 animate-spin text-primary" />
        </div>
      }
    >
      <WebAllowListsInner />
    </Suspense>
  );
}
