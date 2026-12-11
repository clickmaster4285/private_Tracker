'use client';

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { useRouter } from 'next/navigation';
import { useInfiniteQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { ArrowLeft, Loader2, LogOut, Monitor, Search, ShieldCheck, Users } from 'lucide-react';
import { toast } from 'sonner';
import { sessionsApi, type WebSession } from '@/lib/api';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { formatDateTime, formatRelative } from '@/lib/format';
import { Dialog, DialogContent, DialogHeader, DialogTitle } from '@/components/ui/dialog';

const PAGE_SIZE = 25;

/** "Chrome on Windows" from a user-agent string (display only). */
function describeAgent(ua: string): string {
  if (!ua) return 'Unknown browser';
  const browser =
    /Edg\//.test(ua) ? 'Edge'
    : /OPR\//.test(ua) ? 'Opera'
    : /Firefox\//.test(ua) ? 'Firefox'
    : /Chrome\//.test(ua) ? 'Chrome'
    : /Safari\//.test(ua) ? 'Safari'
    : 'Browser';
  const os =
    /Windows/.test(ua) ? 'Windows'
    : /Android/.test(ua) ? 'Android'
    : /iPhone|iPad/.test(ua) ? 'iOS'
    : /Mac OS X/.test(ua) ? 'macOS'
    : /Linux/.test(ua) ? 'Linux'
    : '';
  return os ? `${browser} on ${os}` : browser;
}

type Confirm =
  | { kind: 'session'; session: WebSession }
  | { kind: 'user'; session: WebSession };

function SessionsInner() {
  const router = useRouter();
  const qc = useQueryClient();
  const sentinelRef = useRef<HTMLDivElement | null>(null);

  const [url, setUrl] = useUrlQueryState({ q: {}, status: {} }, { q: '', status: 'all' });
  const status = url.status === 'online' ? 'online' : 'all';
  const [searchInput, setSearchInput] = useState(url.q);
  useEffect(() => { setSearchInput(url.q); }, [url.q]);
  useEffect(() => {
    const t = setTimeout(() => {
      if (searchInput !== url.q) setUrl({ q: searchInput });
    }, 400);
    return () => clearTimeout(t);
  }, [searchInput, url.q, setUrl]);

  const query = useInfiniteQuery({
    queryKey: ['web-sessions', { search: url.q, status }],
    initialPageParam: 1,
    queryFn: ({ pageParam }) =>
      sessionsApi.list({ page: pageParam as number, perPage: PAGE_SIZE, search: url.q, status }),
    getNextPageParam: (last) => (last.page < last.totalPages ? last.page + 1 : undefined),
    // Online dots + last-seen stay fresh while the page is open.
    refetchInterval: 15_000,
  });

  const sessions = useMemo(() => query.data?.pages.flatMap((p) => p.data) ?? [], [query.data]);
  const total = query.data?.pages[0]?.total ?? 0;
  const onlineCount = query.data?.pages[0]?.onlineCount ?? 0;

  useEffect(() => {
    const el = sentinelRef.current;
    if (!el) return;
    const observer = new IntersectionObserver(
      (entries) => {
        if (entries[0].isIntersecting && query.hasNextPage && !query.isFetchingNextPage) {
          query.fetchNextPage();
        }
      },
      { rootMargin: '300px' },
    );
    observer.observe(el);
    return () => observer.disconnect();
  }, [query.hasNextPage, query.isFetchingNextPage, query.fetchNextPage]);

  const [confirm, setConfirm] = useState<Confirm | null>(null);

  const revoke = useMutation({
    mutationFn: (c: Confirm) =>
      c.kind === 'session' ? sessionsApi.revoke(c.session.id) : sessionsApi.revokeUser(c.session.userId),
    onSuccess: (resp, c) => {
      toast.success(
        c.kind === 'session'
          ? `${c.session.userName} was logged out`
          : `${c.session.userName} was logged out of ${resp.revoked} session${resp.revoked === 1 ? '' : 's'}`,
        { description: 'Their open browser tabs go to the sign-in page right away.' },
      );
      setConfirm(null);
      qc.invalidateQueries({ queryKey: ['web-sessions'] });
    },
    onError: (e: Error) => toast.error('Could not log out', { description: e.message }),
  });

  return (
    <div className="w-full animate-fade-in space-y-6">
      <div>
        {/* Hidden for now (2026-12-11): the General settings page is hidden from the menu.
        <button
          onClick={() => router.push('/settings')}
          className="flex items-center gap-2 text-sm text-primary hover:underline mb-3"
        >
          <ArrowLeft className="w-4 h-4" /> Back to Settings
        </button>
        */}
        <h2 className="font-display font-bold text-xl text-foreground">Active Sessions</h2>
        <p className="text-sm text-muted-foreground mt-1 max-w-3xl">
          Everyone signed in to this dashboard, one row per browser. Logging a session out ends
          it immediately — its open tabs go to the sign-in page.
        </p>
      </div>

      <div className="grid grid-cols-2 sm:grid-cols-3 gap-4 max-w-xl">
        <div className="rounded-xl border border-border bg-card p-4">
          <p className="text-xs text-muted-foreground">Signed-in sessions</p>
          <p className="text-2xl font-bold text-foreground mt-1">{status === 'all' ? total : '—'}</p>
        </div>
        <div className="rounded-xl border border-border bg-card p-4">
          <p className="text-xs text-muted-foreground">Online now</p>
          <p className="text-2xl font-bold text-success mt-1">{onlineCount}</p>
        </div>
      </div>

      <div className="flex flex-col sm:flex-row gap-3 sm:items-center">
        <div className="relative flex-1 max-w-md">
          <Search className="w-4 h-4 absolute left-3 top-1/2 -translate-y-1/2 text-muted-foreground" />
          <input
            value={searchInput}
            onChange={(e) => setSearchInput(e.target.value)}
            placeholder="Search name, email or IP…"
            className="w-full pl-9 pr-3 py-2 rounded-lg border border-border bg-background text-sm"
          />
        </div>
        <div className="inline-flex rounded-lg border border-border p-0.5 bg-muted/30">
          {(['all', 'online'] as const).map((s) => (
            <button
              key={s}
              type="button"
              onClick={() => setUrl({ status: s === 'all' ? '' : s })}
              className={`px-3 py-1.5 rounded-md text-xs font-medium transition-colors ${
                status === s ? 'bg-card text-foreground shadow-sm' : 'text-muted-foreground hover:text-foreground'
              }`}
            >
              {s === 'all' ? 'All signed in' : 'Online now'}
            </button>
          ))}
        </div>
      </div>

      {query.isLoading ? (
        <div className="flex items-center justify-center min-h-[300px]">
          <Loader2 className="w-7 h-7 animate-spin text-primary" />
        </div>
      ) : query.error ? (
        <p className="text-sm text-destructive">{(query.error as Error).message}</p>
      ) : (
        <>
          <div className="rounded-xl border border-border bg-card overflow-hidden">
            <div className="overflow-x-auto">
              <table className="w-full text-sm">
                <thead>
                  <tr className="border-b border-border bg-muted/30 text-left">
                    {['User', 'Role', 'Browser', 'IP address', 'Signed in', 'Last active', ''].map((h, i) => (
                      <th
                        key={i}
                        className={`px-4 py-3 text-xs font-semibold uppercase tracking-wide text-muted-foreground ${i === 6 ? 'text-right' : ''}`}
                      >
                        {h}
                      </th>
                    ))}
                  </tr>
                </thead>
                <tbody>
                  {sessions.map((s) => (
                    <tr key={s.id} className="border-b border-border/60 last:border-0 hover:bg-muted/20 transition-colors">
                      <td className="px-4 py-3">
                        <div className="flex items-center gap-2.5">
                          <span
                            title={s.online ? 'Online now' : 'No open tab'}
                            className={`w-2 h-2 rounded-full shrink-0 ${s.online ? 'bg-success' : 'bg-muted-foreground/30'}`}
                          />
                          <div className="min-w-0">
                            <p className="font-medium text-foreground truncate">
                              {s.userName}
                              {s.isCurrent && (
                                <span className="ml-2 text-[10px] uppercase tracking-wide px-1.5 py-0.5 rounded bg-primary/10 text-primary">
                                  You
                                </span>
                              )}
                            </p>
                            <p className="text-xs text-muted-foreground truncate">{s.userEmail}</p>
                          </div>
                        </div>
                      </td>
                      <td className="px-4 py-3">
                        <span
                          className={`inline-flex items-center gap-1 px-2 py-0.5 rounded-full text-xs font-medium ${
                            s.isAdmin ? 'bg-success/10 text-success' : 'bg-primary/10 text-primary'
                          }`}
                        >
                          {s.isAdmin && <ShieldCheck className="w-3 h-3" />}
                          {s.roleName || '—'}
                        </span>
                      </td>
                      <td className="px-4 py-3 text-muted-foreground" title={s.userAgent}>
                        <span className="inline-flex items-center gap-1.5">
                          <Monitor className="w-3.5 h-3.5" /> {describeAgent(s.userAgent)}
                        </span>
                      </td>
                      <td className="px-4 py-3 text-muted-foreground font-mono text-xs">{s.ipAddress || '—'}</td>
                      <td className="px-4 py-3 text-muted-foreground">{formatDateTime(s.createdAt)}</td>
                      <td className="px-4 py-3 text-muted-foreground">
                        {s.online ? <span className="text-success">Now</span> : formatRelative(s.lastSeenAt)}
                      </td>
                      <td className="px-4 py-3">
                        <div className="flex justify-end gap-2">
                          <button
                            type="button"
                            disabled={s.isCurrent}
                            title={s.isCurrent ? 'This is your own session — use Log out in the top bar' : 'Log out this browser'}
                            onClick={() => setConfirm({ kind: 'session', session: s })}
                            className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg border border-destructive/30 text-destructive text-xs font-medium hover:bg-destructive/10 transition-colors disabled:opacity-40 disabled:pointer-events-none"
                          >
                            <LogOut className="w-3.5 h-3.5" /> Log out
                          </button>
                          <button
                            type="button"
                            title="Log out every browser of this user"
                            onClick={() => setConfirm({ kind: 'user', session: s })}
                            className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg border border-border text-xs font-medium text-foreground hover:bg-muted transition-colors"
                          >
                            <Users className="w-3.5 h-3.5" /> All devices
                          </button>
                        </div>
                      </td>
                    </tr>
                  ))}
                  {sessions.length === 0 && (
                    <tr>
                      <td colSpan={7} className="px-4 py-12 text-center text-sm text-muted-foreground">
                        {status === 'online' ? 'Nobody has the dashboard open right now.' : 'No signed-in sessions match.'}
                      </td>
                    </tr>
                  )}
                </tbody>
              </table>
            </div>
          </div>
          <div ref={sentinelRef} />
          {query.isFetchingNextPage && (
            <div className="flex items-center justify-center gap-2 text-sm text-muted-foreground py-3">
              <Loader2 className="w-4 h-4 animate-spin" /> Loading more…
            </div>
          )}
          {!query.hasNextPage && sessions.length > 0 && (
            <p className="text-center text-xs text-muted-foreground">Showing all {sessions.length}</p>
          )}
        </>
      )}

      <Dialog open={!!confirm} onOpenChange={(o) => !o && !revoke.isPending && setConfirm(null)}>
        <DialogContent className="max-w-md">
          <DialogHeader>
            <DialogTitle>
              {confirm?.kind === 'user' ? `Log out ${confirm.session.userName} everywhere?` : `Log out ${confirm?.session.userName}?`}
            </DialogTitle>
          </DialogHeader>
          <p className="text-sm text-muted-foreground">
            {confirm?.kind === 'user'
              ? 'Every browser this user is signed in on is logged out now (your own current session is kept).'
              : `This browser (${describeAgent(confirm?.session.userAgent ?? '')}, ${confirm?.session.ipAddress || 'unknown IP'}) is logged out now.`}{' '}
            They can sign in again with their password — suspend the account in User Management to stop that.
          </p>
          <div className="flex justify-end gap-3 mt-4">
            <button
              type="button"
              disabled={revoke.isPending}
              onClick={() => setConfirm(null)}
              className="px-4 py-2 rounded-lg border border-border text-sm font-medium hover:bg-muted"
            >
              Cancel
            </button>
            <button
              type="button"
              disabled={revoke.isPending}
              onClick={() => confirm && revoke.mutate(confirm)}
              className="px-4 py-2 rounded-lg bg-destructive text-destructive-foreground text-sm font-medium hover:opacity-90 inline-flex items-center gap-2"
            >
              {revoke.isPending && <Loader2 className="w-4 h-4 animate-spin" />}
              Log out
            </button>
          </div>
        </DialogContent>
      </Dialog>
    </div>
  );
}

export default function ActiveSessionsPage() {
  return (
    <Suspense
      fallback={
        <div className="flex items-center justify-center min-h-[300px]">
          <Loader2 className="w-7 h-7 animate-spin text-primary" />
        </div>
      }
    >
      <SessionsInner />
    </Suspense>
  );
}
