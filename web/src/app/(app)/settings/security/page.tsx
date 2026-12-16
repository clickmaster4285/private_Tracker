'use client';

import { Suspense, useEffect, useRef, useState } from 'react';
import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  Clock, KeyRound, Loader2, Lock, MonitorSmartphone, Plus, Search, ShieldCheck, Smartphone, Trash2, Unlock,
} from 'lucide-react';
import { toast } from 'sonner';
import {
  loginSecurityApi,
  type LoginAccount,
  type LoginSecurityResponse,
  type LoginSecuritySettings,
} from '@/lib/api';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Switch } from '@/components/ui/switch';
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle,
} from '@/components/ui/dialog';
import { formatDateTime, formatRelative } from '@/lib/format';

const PER_PAGE = 30;

/** Sign-in log: what each result means, in plain words. */
const RESULT: Record<string, { label: string; cls: string }> = {
  ok: { label: 'Signed in', cls: 'bg-success/15 text-success' },
  ok_2fa: { label: 'Signed in with code', cls: 'bg-success/15 text-success' },
  ok_recovery: { label: 'Signed in with a recovery code', cls: 'bg-warning/15 text-warning' },
  bad_password: { label: 'Wrong password', cls: 'bg-destructive/15 text-destructive' },
  bad_code: { label: 'Wrong code', cls: 'bg-destructive/15 text-destructive' },
  locked: { label: 'Account locked', cls: 'bg-destructive/15 text-destructive' },
  blocked_network: { label: 'PC not allowed', cls: 'bg-destructive/15 text-destructive' },
  unknown_user: { label: 'Unknown e-mail', cls: 'bg-destructive/15 text-destructive' },
  suspended: { label: 'Suspended account', cls: 'bg-destructive/15 text-destructive' },
  twofa_enabled: { label: 'Second factor switched on', cls: 'bg-primary/15 text-primary' },
  twofa_disabled: { label: 'Second factor switched off', cls: 'bg-warning/15 text-warning' },
  twofa_reset: { label: 'Second factor reset', cls: 'bg-warning/15 text-warning' },
  recovery_codes_renewed: { label: 'New recovery codes', cls: 'bg-primary/15 text-primary' },
  unlocked: { label: 'Unlocked by administrator', cls: 'bg-primary/15 text-primary' },
  settings_changed: { label: 'Rules changed', cls: 'bg-primary/15 text-primary' },
};

function useSentinel(hasNext: boolean | undefined, fetching: boolean, fetchNext: () => void) {
  const ref = useRef<HTMLDivElement | null>(null);
  useEffect(() => {
    const el = ref.current;
    if (!el) return;
    const obs = new IntersectionObserver(
      (entries) => {
        if (entries[0]?.isIntersecting && hasNext && !fetching) fetchNext();
      },
      { rootMargin: '300px' },
    );
    obs.observe(el);
    return () => obs.disconnect();
  }, [hasNext, fetching, fetchNext]);
  return ref;
}

function Row({ icon, title, text, children }: { icon: React.ReactNode; title: string; text: React.ReactNode; children: React.ReactNode }) {
  return (
    <div className="flex flex-col md:flex-row md:items-start md:justify-between gap-3 py-4 border-b border-border last:border-0">
      <div className="flex gap-3 max-w-2xl">
        <div className="mt-0.5 text-primary">{icon}</div>
        <div>
          <div className="text-sm font-semibold text-foreground">{title}</div>
          <div className="text-xs text-muted-foreground mt-1 space-y-1">{text}</div>
        </div>
      </div>
      <div className="md:pl-4 shrink-0">{children}</div>
    </div>
  );
}

function NumberBox({ value, onChange, disabled, unit }: { value: number; onChange: (n: number) => void; disabled: boolean; unit: string }) {
  return (
    <div className="flex items-center gap-2">
      <Input type="number" value={Number.isFinite(value) ? value : 0} min={0} disabled={disabled}
        onChange={(e) => onChange(Math.max(0, Math.floor(Number(e.target.value) || 0)))} className="w-24" />
      <span className="text-xs text-muted-foreground">{unit}</span>
    </div>
  );
}

// ─── Rules ──────────────────────────────────────────────────────────────────

function RulesCard({ data }: { data: LoginSecurityResponse }) {
  const qc = useQueryClient();
  const [form, setForm] = useState<LoginSecuritySettings>(data.settings);
  const [newNet, setNewNet] = useState('');
  const [newLabel, setNewLabel] = useState('');
  // A fresh answer from the server (after a save, or another admin's change) replaces the form.
  // eslint-disable-next-line react-hooks/exhaustive-deps -- keyed on the save time, not on object identity
  useEffect(() => setForm(data.settings), [data.updatedAt]);

  const dirty = JSON.stringify(form) !== JSON.stringify(data.settings);
  const canEdit = data.canEdit;
  const set = (patch: Partial<LoginSecuritySettings>) => setForm((f) => ({ ...f, ...patch }));

  const save = useMutation({
    mutationFn: () => loginSecurityApi.save(form),
    onSuccess: (r) => {
      qc.setQueryData(['login-security'], r);
      qc.invalidateQueries({ queryKey: ['login-security-events'] });
      toast.success('Sign-in rules saved');
    },
    onError: (e) => toast.error((e as Error).message || 'Could not save'),
  });

  const addNetwork = (network: string, label: string) => {
    const n = network.trim();
    if (!n) return;
    if (form.networks.some((x) => x.network === n)) return toast.error('That address is already in the list');
    set({ networks: [...form.networks, { network: n, label: label.trim() }] });
    setNewNet('');
    setNewLabel('');
  };
  const yoursListed = data.youAreAtServer || form.networks.some((n) => n.network === data.yourAddress);

  return (
    <div className="bg-card rounded-xl border border-border p-5">
      <div className="flex items-center justify-between gap-3 mb-1">
        <h2 className="text-sm font-semibold text-foreground">Rules for signing in to this console</h2>
        {!canEdit && <span className="text-xs text-muted-foreground">Only the company administrator can change these.</span>}
      </div>

      <Row
        icon={<Smartphone className="w-4 h-4" />}
        title="Second factor for every account"
        text={<>
          <p>After the password, the console asks for a 6-digit code from an authenticator app on the person&apos;s phone. The app needs no internet.</p>
          <p><b>On:</b> nobody signs in without a code; an account that has none sets it up at its next sign-in.</p>
          <p><b>Off:</b> each person decides on My Profile; accounts that set it up are still asked for the code.</p>
          {!data.youHaveTwoFactor && !form.requireTwoFactor && (
            <p className="text-warning">Set it up for your own account first (Settings → My Profile); then you can require it for everybody.</p>
          )}
        </>}
      >
        <Switch checked={form.requireTwoFactor} disabled={!canEdit} onCheckedChange={(v) => set({ requireTwoFactor: v })} />
      </Row>

      <Row
        icon={<Clock className="w-4 h-4" />}
        title="Sign out when nobody is using the console"
        text={<>
          <p>Counted from the last mouse or keyboard use, in any tab. A warning with a 60-second countdown appears first. 0 = never.</p>
          <p>The Control Room and the live-view theater are watch-only screens: while one is open and visible the person counts as present.</p>
        </>}
      >
        <NumberBox value={form.idleMinutes} disabled={!canEdit} unit="minutes" onChange={(n) => set({ idleMinutes: n })} />
      </Row>

      <Row
        icon={<Clock className="w-4 h-4" />}
        title="Longest time signed in"
        text={<p>Even while in use, a sign-in ends after this time and the person signs in again (with the code). A warning appears 5 minutes before. 0 = no limit (then a sign-in lasts until the person signs out or is idle).</p>}
      >
        <NumberBox value={form.maxSessionHours} disabled={!canEdit} unit="hours" onChange={(n) => set({ maxSessionHours: n })} />
      </Row>

      <Row
        icon={<Lock className="w-4 h-4" />}
        title="Lock after wrong attempts"
        text={<p>After this many wrong passwords or codes in a row the account is locked for the time on the right. An administrator can unlock it below. 0 = never lock. A sign-in at the server itself is never locked out.</p>}
      >
        <div className="space-y-2">
          <NumberBox value={form.maxFailedLogins} disabled={!canEdit} unit="wrong tries" onChange={(n) => set({ maxFailedLogins: n })} />
          <NumberBox value={form.lockoutMinutes} disabled={!canEdit} unit="minutes locked" onChange={(n) => set({ lockoutMinutes: n })} />
        </div>
      </Row>

      <Row
        icon={<MonitorSmartphone className="w-4 h-4" />}
        title="Console only: sign in from approved PCs"
        text={<>
          <p><b>On:</b> the console opens only on the PCs / networks in the list. From any other PC the sign-in page refuses, and a signed-in browser moved elsewhere stops working at once.</p>
          <p><b>Off:</b> any PC that reaches the server can open the sign-in page.</p>
          <p>
            The PC you are using now: <code>{data.yourAddress || 'unknown'}</code>
            {data.youAreAtServer && ' (the server itself — always allowed, so a wrong list can be repaired there)'}.
          </p>
        </>}
      >
        <Switch checked={form.consoleOnly} disabled={!canEdit} onCheckedChange={(v) => set({ consoleOnly: v })} />
      </Row>

      <div className="pl-7 pb-2">
        <div className="text-xs font-medium text-foreground mb-2">Approved PCs and networks ({form.networks.length})</div>
        {form.networks.length === 0 && <p className="text-xs text-muted-foreground mb-2">Nothing in the list yet.</p>}
        <div className="space-y-1.5 mb-3">
          {form.networks.map((n) => (
            <div key={n.network} className="flex items-center gap-3 text-sm">
              <code className="w-44 shrink-0">{n.network}</code>
              <span className="flex-1 text-xs text-muted-foreground truncate">
                {n.label || '—'}{n.network === data.yourAddress && ' · this PC'}
              </span>
              {canEdit && (
                <button type="button" title="Remove" className="text-muted-foreground hover:text-destructive"
                  onClick={() => set({ networks: form.networks.filter((x) => x.network !== n.network) })}>
                  <Trash2 className="w-3.5 h-3.5" />
                </button>
              )}
            </div>
          ))}
        </div>
        {canEdit && (
          <div className="flex flex-wrap items-center gap-2">
            <Input value={newNet} onChange={(e) => setNewNet(e.target.value)} placeholder="10.60.10.21  or  10.60.10.0/24" className="w-56" />
            <Input value={newLabel} onChange={(e) => setNewLabel(e.target.value)} placeholder="Name (e.g. Control room PC 1)" className="w-56" />
            <Button type="button" size="sm" variant="outline" onClick={() => addNetwork(newNet, newLabel)}>
              <Plus className="w-3.5 h-3.5 mr-1" /> Add
            </Button>
            {!yoursListed && data.yourAddress && (
              <Button type="button" size="sm" variant="outline" onClick={() => addNetwork(data.yourAddress, 'My PC')}>
                Add this PC ({data.yourAddress})
              </Button>
            )}
          </div>
        )}
        {form.consoleOnly && !yoursListed && (
          <p className="text-xs text-warning mt-2">This PC is not in the list — the server will refuse to save, so you cannot lock yourself out.</p>
        )}
      </div>

      {canEdit && (
        <div className="flex items-center justify-end gap-2 pt-4 border-t border-border">
          <span className="text-xs text-muted-foreground mr-auto">Last changed {formatRelative(data.updatedAt)}</span>
          <Button variant="outline" disabled={!dirty || save.isPending} onClick={() => setForm(data.settings)}>Undo</Button>
          <Button disabled={!dirty || save.isPending} onClick={() => save.mutate()}>
            {save.isPending && <Loader2 className="w-3.5 h-3.5 mr-1.5 animate-spin" />} Save rules
          </Button>
        </div>
      )}
    </div>
  );
}

// ─── Accounts ───────────────────────────────────────────────────────────────

function AccountsCard({ canEdit, search }: { canEdit: boolean; search: string }) {
  const qc = useQueryClient();
  const [reset, setReset] = useState<LoginAccount | null>(null);
  const q = useInfiniteQuery({
    queryKey: ['login-security-accounts', search],
    queryFn: ({ pageParam }) => loginSecurityApi.accounts({ search: search || undefined, page: pageParam, perPage: PER_PAGE }),
    initialPageParam: 1,
    getNextPageParam: (last) => (last.page < last.totalPages ? last.page + 1 : undefined),
    placeholderData: keepPreviousData,
  });
  const sentinel = useSentinel(q.hasNextPage, q.isFetchingNextPage, q.fetchNextPage);
  const rows = q.data?.pages.flatMap((p) => p.data) ?? [];
  const first = q.data?.pages[0];
  const done = () => {
    qc.invalidateQueries({ queryKey: ['login-security-accounts'] });
    qc.invalidateQueries({ queryKey: ['login-security-events'] });
  };
  const resetMut = useMutation({
    mutationFn: (id: string) => loginSecurityApi.resetTwoFactor(id),
    onSuccess: (r) => {
      toast.success(`Second factor removed; ${r.sessionsEnded} open sign-in(s) ended`);
      setReset(null);
      done();
    },
    onError: (e) => toast.error((e as Error).message),
  });
  const unlockMut = useMutation({
    mutationFn: (id: string) => loginSecurityApi.unlock(id),
    onSuccess: () => {
      toast.success('Account unlocked');
      done();
    },
    onError: (e) => toast.error((e as Error).message),
  });

  return (
    <div className="bg-card rounded-xl border border-border">
      <div className="px-5 py-4 border-b border-border">
        <h2 className="text-sm font-semibold text-foreground">Console accounts</h2>
        <p className="text-xs text-muted-foreground mt-1">
          {first ? `${first.withTwoFactor} of ${first.total} account(s) have a second factor.` : ' '}
        </p>
      </div>
      {q.isError && <p className="p-5 text-sm text-destructive">{(q.error as Error).message}</p>}
      <div className="overflow-x-auto">
        <table className="w-full min-w-[720px] text-sm">
          <thead>
            <tr className="border-b border-border text-left text-muted-foreground">
              {['Account', 'Role', 'Second factor', 'Last sign-in', ''].map((h) => <th key={h} className="px-5 py-2.5 font-semibold">{h}</th>)}
            </tr>
          </thead>
          <tbody>
            {rows.map((a) => (
              <tr key={a.id} className="border-b border-border last:border-0">
                <td className="px-5 py-2.5">
                  <div className="font-medium text-foreground">{a.name}</div>
                  <div className="text-xs text-muted-foreground">{a.email}</div>
                </td>
                <td className="px-5 py-2.5 text-muted-foreground">{a.roleName || '—'}</td>
                <td className="px-5 py-2.5">
                  {a.twoFactorEnabled ? (
                    <span className="inline-flex items-center gap-1 text-success text-xs" title={formatDateTime(a.twoFactorSince)}>
                      <ShieldCheck className="w-3.5 h-3.5" /> On
                    </span>
                  ) : <span className="text-xs text-warning">Off — password only</span>}
                  {a.lockedUntil && (
                    <div className="text-xs text-destructive mt-0.5">Locked until {new Date(a.lockedUntil).toLocaleTimeString()}</div>
                  )}
                </td>
                <td className="px-5 py-2.5 text-xs text-muted-foreground" title={formatDateTime(a.lastSignInAt)}>
                  {a.lastSignInAt ? formatRelative(a.lastSignInAt) : 'never'}
                </td>
                <td className="px-5 py-2.5 text-right whitespace-nowrap">
                  {canEdit && a.lockedUntil && (
                    <Button size="sm" variant="outline" className="mr-2" disabled={unlockMut.isPending} onClick={() => unlockMut.mutate(a.id)}>
                      <Unlock className="w-3.5 h-3.5 mr-1" /> Unlock
                    </Button>
                  )}
                  {canEdit && a.twoFactorEnabled && (
                    <Button size="sm" variant="outline" onClick={() => setReset(a)}>
                      <KeyRound className="w-3.5 h-3.5 mr-1" /> Lost phone
                    </Button>
                  )}
                </td>
              </tr>
            ))}
            {!q.isLoading && rows.length === 0 && (
              <tr><td colSpan={5} className="px-5 py-8 text-center text-muted-foreground">No account matches.</td></tr>
            )}
          </tbody>
        </table>
      </div>
      <div ref={sentinel} className="h-8 flex items-center justify-center text-xs text-muted-foreground">
        {(q.isLoading || q.isFetchingNextPage) && <Loader2 className="w-4 h-4 animate-spin" />}
        {!q.hasNextPage && rows.length > 0 && `Showing all ${first?.total ?? rows.length}`}
      </div>

      <Dialog open={!!reset} onOpenChange={(v) => !v && setReset(null)}>
        <DialogContent className="max-w-md">
          <DialogHeader>
            <DialogTitle>Remove the second factor of {reset?.name}?</DialogTitle>
            <DialogDescription>
              Use this when the person lost the phone. Their second factor and recovery codes are deleted and every open
              sign-in of this account ends. Until they set up a new one, the account is protected by the password only —
              with &quot;second factor for every account&quot; on, they must set it up at the next sign-in.
            </DialogDescription>
          </DialogHeader>
          <DialogFooter>
            <Button variant="outline" onClick={() => setReset(null)}>Cancel</Button>
            <Button variant="destructive" disabled={resetMut.isPending} onClick={() => reset && resetMut.mutate(reset.id)}>
              {resetMut.isPending && <Loader2 className="w-3.5 h-3.5 mr-1.5 animate-spin" />} Remove
            </Button>
          </DialogFooter>
        </DialogContent>
      </Dialog>
    </div>
  );
}

// ─── Sign-in log ────────────────────────────────────────────────────────────

function EventsCard({ search, failedOnly, onFailedOnly }: { search: string; failedOnly: boolean; onFailedOnly: (v: boolean) => void }) {
  const q = useInfiniteQuery({
    queryKey: ['login-security-events', search, failedOnly],
    queryFn: ({ pageParam }) =>
      loginSecurityApi.events({ search: search || undefined, result: failedOnly ? 'failed' : undefined, page: pageParam, perPage: PER_PAGE }),
    initialPageParam: 1,
    getNextPageParam: (last) => (last.page < last.totalPages ? last.page + 1 : undefined),
    placeholderData: keepPreviousData,
    refetchInterval: 30_000,
  });
  const sentinel = useSentinel(q.hasNextPage, q.isFetchingNextPage, q.fetchNextPage);
  const rows = q.data?.pages.flatMap((p) => p.data) ?? [];
  const total = q.data?.pages[0]?.total ?? 0;

  return (
    <div className="bg-card rounded-xl border border-border">
      <div className="px-5 py-4 border-b border-border flex flex-wrap items-center justify-between gap-3">
        <div>
          <h2 className="text-sm font-semibold text-foreground">Sign-in log</h2>
          <p className="text-xs text-muted-foreground mt-1">Every attempt to sign in, and every change to an account&apos;s protection. Kept for one year.</p>
        </div>
        <div className="flex gap-1.5">
          {[{ v: false, label: 'Everything' }, { v: true, label: 'Refused only' }].map((c) => (
            <button key={c.label} type="button" onClick={() => onFailedOnly(c.v)}
              className={`px-3 py-1.5 rounded-full text-xs font-medium border ${
                failedOnly === c.v ? 'bg-primary text-primary-foreground border-primary' : 'bg-card text-muted-foreground border-border hover:bg-muted/40'
              }`}>
              {c.label}
            </button>
          ))}
        </div>
      </div>
      {q.isError && <p className="p-5 text-sm text-destructive">{(q.error as Error).message}</p>}
      <div className="overflow-x-auto">
        <table className="w-full min-w-[720px] text-sm">
          <thead>
            <tr className="border-b border-border text-left text-muted-foreground">
              {['When', 'Account', 'What happened', 'From PC'].map((h) => <th key={h} className="px-5 py-2.5 font-semibold">{h}</th>)}
            </tr>
          </thead>
          <tbody>
            {rows.map((e) => {
              const r = RESULT[e.result] ?? { label: e.result, cls: 'bg-muted text-muted-foreground' };
              return (
                <tr key={e.id} className="border-b border-border last:border-0 align-top">
                  <td className="px-5 py-2.5 text-xs text-muted-foreground whitespace-nowrap" title={formatRelative(e.createdAt)}>{formatDateTime(e.createdAt)}</td>
                  <td className="px-5 py-2.5">
                    <div className="text-foreground">{e.userName || e.email || '—'}</div>
                    {e.userName && <div className="text-xs text-muted-foreground">{e.email}</div>}
                  </td>
                  <td className="px-5 py-2.5">
                    <span className={`px-2 py-0.5 rounded-full text-xs font-medium ${r.cls}`}>{r.label}</span>
                    {e.detail && <div className="text-xs text-muted-foreground mt-1 max-w-md break-words">{e.detail}</div>}
                  </td>
                  <td className="px-5 py-2.5 text-xs text-muted-foreground" title={e.userAgent}><code>{e.ipAddress || '—'}</code></td>
                </tr>
              );
            })}
            {!q.isLoading && rows.length === 0 && (
              <tr><td colSpan={4} className="px-5 py-8 text-center text-muted-foreground">Nothing in the log yet.</td></tr>
            )}
          </tbody>
        </table>
      </div>
      <div ref={sentinel} className="h-8 flex items-center justify-center text-xs text-muted-foreground">
        {(q.isLoading || q.isFetchingNextPage) && <Loader2 className="w-4 h-4 animate-spin" />}
        {!q.hasNextPage && rows.length > 0 && `Showing all ${total}`}
      </div>
    </div>
  );
}

// ─── Page ───────────────────────────────────────────────────────────────────

function LoginSecurityInner() {
  const [filters, setFilters] = useUrlQueryState(
    { search: {}, log: {} },
    { search: '', log: '' },
    { debounceMs: 300 },
  );
  const settings = useQuery({ queryKey: ['login-security'], queryFn: loginSecurityApi.get });

  return (
    <div className="space-y-4 animate-fade-in">
      <div>
        <h1 className="text-xl font-display font-semibold text-foreground">Login Security</h1>
        <p className="text-sm text-muted-foreground mt-1">
          Who can sign in to this console, from which PCs, with what proof, and for how long.
        </p>
      </div>

      {settings.isLoading && <div className="flex justify-center py-12"><Loader2 className="w-6 h-6 animate-spin text-primary" /></div>}
      {settings.isError && <p className="text-sm text-destructive">{(settings.error as Error).message}</p>}
      {settings.data && <RulesCard data={settings.data} />}

      <div className="flex items-center bg-card border border-border rounded-lg px-3 py-2 gap-2 w-full sm:max-w-xs">
        <Search className="w-4 h-4 text-muted-foreground" />
        <input value={filters.search} onChange={(e) => setFilters({ search: e.target.value })}
          placeholder="Search name, e-mail or PC address..."
          className="bg-transparent border-none outline-none text-sm flex-1 text-foreground placeholder:text-muted-foreground" />
      </div>

      <AccountsCard canEdit={!!settings.data?.canEdit} search={filters.search} />
      <EventsCard search={filters.search} failedOnly={filters.log === 'failed'} onFailedOnly={(v) => setFilters({ log: v ? 'failed' : '' })} />
    </div>
  );
}

export default function LoginSecurityPage() {
  return (
    <Suspense fallback={<div className="flex justify-center py-16"><Loader2 className="w-6 h-6 animate-spin text-primary" /></div>}>
      <LoginSecurityInner />
    </Suspense>
  );
}
