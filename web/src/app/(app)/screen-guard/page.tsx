'use client';

import { Suspense, useEffect, useMemo, useRef, useState } from 'react';
import { useInfiniteQuery, useMutation, useQuery, useQueryClient, keepPreviousData } from '@tanstack/react-query';
import { toast } from 'sonner';
import Link from 'next/link';
import { AlertTriangle, CheckCircle2, Clock, Loader2, Lock, LockOpen, PhoneCall, WifiOff, ScanEye, ScanFace, ShieldAlert, Smartphone, UserCheck, UserX } from 'lucide-react';
import ActivityFilters from '@/components/journey/ActivityFilters';
import { Dialog, DialogContent, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { useUrlActivityFilter } from '@/hooks/use-url-activity-filter';
import { employeesApi, machinesApi, screenGuardApi, type ScreenGuardEvent, type ScreenGuardLock } from '@/lib/api';

type View = 'alerts' | 'locks' | 'presence' | 'all';

const ALERT_TYPES = 'CAPTURE_ALERT,PERSON_ALERT,WRISTWATCH_ALERT,EARBUDS_ALERT,USB_ALERT';

const VIEW_TYPES: Record<View, string | undefined> = {
  alerts: ALERT_TYPES,
  locks: undefined,
  presence: 'SESSION_START,PERSON_ENTER,PERSON_ABSENT,PERSON_RETURN,SESSION_END',
  all: undefined,
};

const EVENT_LABEL: Record<string, { label: string; className: string }> = {
  CAPTURE_ALERT: { label: 'Capture alert', className: 'bg-red-500/15 text-red-600 dark:text-red-400' },
  PERSON_ALERT: { label: 'Person alert', className: 'bg-red-500/15 text-red-600 dark:text-red-400' },
  WRISTWATCH_ALERT: { label: 'Wristwatch / smartwatch', className: 'bg-cyan-500/15 text-cyan-700 dark:text-cyan-400' },
  EARBUDS_ALERT: { label: 'Earbuds / handsfree', className: 'bg-fuchsia-500/15 text-fuchsia-700 dark:text-fuchsia-400' },
  USB_ALERT: { label: 'USB device', className: 'bg-orange-500/15 text-orange-700 dark:text-orange-400' },
  PERSON_ENTER: { label: 'Employee in front', className: 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-400' },
  PERSON_RETURN: { label: 'Employee returned', className: 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-400' },
  PERSON_ABSENT: { label: 'Employee away', className: 'bg-amber-500/15 text-amber-700 dark:text-amber-400' },
  SESSION_START: { label: 'Session start', className: 'bg-muted text-muted-foreground' },
  SESSION_END: { label: 'Session end', className: 'bg-muted text-muted-foreground' },
};

/** Alert kinds the "Alerts" view can be narrowed to (URL key `kind`). */
const ALERT_KINDS = [
  ['', 'All alerts', ALERT_TYPES],
  ['phone', 'Phone at the screen', 'CAPTURE_ALERT'],
  ['person', 'Person', 'PERSON_ALERT'],
  ['watch', 'Wristwatch / smartwatch', 'WRISTWATCH_ALERT'],
  ['earbuds', 'Earbuds / handsfree', 'EARBUDS_ALERT'],
  ['usb', 'USB device', 'USB_ALERT'],
] as const;

function isAlertEvent(t: string): boolean {
  return t === 'CAPTURE_ALERT' || t === 'PERSON_ALERT' || t === 'WRISTWATCH_ALERT' || t === 'EARBUDS_ALERT' || t === 'USB_ALERT';
}

/** Dialog title for one alert. */
function alertTitle(t: string | undefined): string {
  if (t === 'PERSON_ALERT') return 'Person alert';
  if (t === 'WRISTWATCH_ALERT') return 'Wristwatch / smartwatch alert';
  if (t === 'EARBUDS_ALERT') return 'Earbuds / handsfree alert';
  if (t === 'USB_ALERT') return 'USB device alert';
  return 'Capture alert';
}

/** Label of the first detail cell in the alert dialog. */
function alertBadgeLabel(t: string): string {
  if (t === 'PERSON_ALERT') return 'Reason';
  if (t === 'WRISTWATCH_ALERT' || t === 'EARBUDS_ALERT') return 'Seen';
  if (t === 'USB_ALERT') return 'Device';
  return 'Capture probability';
}

const REASON_LABEL: Record<string, string> = {
  capture: 'Screen capture',
  multiple_persons: 'More than one person',
  unknown_person: 'Not the employee',
  camera_blocked: 'Camera blocked',
  wristwatch: 'Wristwatch',
  earbuds: 'Earbuds',
  usb: 'USB device',
};

/**
 * Short label for an alert: "97%" for a capture, the reason for a person alert,
 * "Watch 87%" / "Earbuds 2 · 91%" for an item alert (payload conf + count from the PC).
 */
function alertBadge(ev: ScreenGuardEvent): string {
  if (ev.eventType === 'WRISTWATCH_ALERT' || ev.eventType === 'EARBUDS_ALERT') {
    const name = ev.eventType === 'WRISTWATCH_ALERT' ? 'Watch' : 'Earbuds';
    const conf = typeof ev.payload?.conf === 'number' ? ev.payload.conf : null;
    const count = typeof ev.payload?.count === 'number' && ev.payload.count > 1 ? ` ${ev.payload.count}` : '';
    return `${name}${count}${conf != null ? ` · ${Math.round(conf * 100)}%` : ''}`;
  }
  if (ev.eventType === 'USB_ALERT') {
    return typeof ev.payload?.device === 'string' && ev.payload.device ? ev.payload.device : 'USB device';
  }
  if (ev.eventType === 'PERSON_ALERT') {
    const reason = typeof ev.payload?.reason === 'string' ? ev.payload.reason : 'multiple_persons';
    const faces = typeof ev.payload?.face_count === 'number' ? ` (${ev.payload.face_count})` : '';
    return (REASON_LABEL[reason] ?? reason) + (reason === 'multiple_persons' ? faces : '');
  }
  return `${Math.round((ev.captureProb ?? 0) * 100)}%`;
}

function hms(seconds: number | null | undefined): string {
  const s = Math.max(0, Math.round(seconds ?? 0));
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  const sec = s % 60;
  return h > 0 ? `${h}h ${m}m` : m > 0 ? `${m}m ${sec}s` : `${sec}s`;
}

function fmtTime(iso: string): string {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString();
}

function Tile({ icon: Icon, label, value, hint }: { icon: typeof Clock; label: string; value: string; hint?: string }) {
  return (
    <div className="rounded-lg border border-border bg-background p-3">
      <div className="flex items-center gap-2 text-xs text-muted-foreground">
        <Icon className="w-4 h-4" />
        {label}
      </div>
      <div className="mt-1 text-xl font-semibold text-foreground">{value}</div>
      {hint && <div className="text-[11px] text-muted-foreground">{hint}</div>}
    </div>
  );
}

/** Which PC(s) the unlock dialog opens: one lock, or every still-locked PC in the current filter. */
type UnlockTarget = { kind: 'one'; lock: ScreenGuardLock } | { kind: 'all'; count: number; employeeId?: string };

/** Admin unlock with an optional message to the employee(s). */
function UnlockDialog({ target, onClose }: { target: UnlockTarget | null; onClose: () => void }) {
  const queryClient = useQueryClient();
  const [note, setNote] = useState('');
  const unlock = useMutation({
    mutationFn: async (t: UnlockTarget) => {
      if (t.kind === 'one') {
        await screenGuardApi.unlock(t.lock.id, note.trim() || undefined);
        return 1;
      }
      return (await screenGuardApi.unlockAll(note.trim() || undefined, t.employeeId)).unlocked;
    },
    onSuccess: (n, t) => {
      toast.success(
        t.kind === 'one'
          ? `Unlock saved for ${t.lock.employeeName || t.lock.employeeId}. The list shows when the PC has received it.`
          : `Unlock saved for ${n} PC(s). The list shows when each PC has received it.`,
      );
      setNote('');
      onClose();
      queryClient.invalidateQueries({ queryKey: ['screen-guard'] });
    },
    onError: (err: Error) => toast.error(err.message || 'Unlock failed'),
  });
  const title =
    target?.kind === 'all'
      ? `Unlock all ${target.count} locked PC(s)?`
      : `Unlock ${target?.lock.employeeName || target?.lock.employeeId}'s PC?`;

  return (
    <Dialog open={!!target} onOpenChange={(o) => !o && onClose()}>
      <DialogContent className="max-w-md">
        <DialogHeader>
          <DialogTitle>{title}</DialogTitle>
        </DialogHeader>
        <p className="text-sm text-muted-foreground">
          The red lock screen on the PC turns into a green &ldquo;This PC has been unlocked&rdquo; screen within a few
          seconds. The unlock is recorded with your name.
        </p>
        <label htmlFor="sg-unlock-message" className="text-sm font-medium">
          Message to the employee <span className="font-normal text-muted-foreground">(optional)</span>
        </label>
        <textarea
          id="sg-unlock-message"
          value={note}
          onChange={(e) => setNote(e.target.value)}
          rows={4}
          maxLength={500}
          placeholder="e.g. Photographing the screen is not allowed. If you need a copy of a document, ask IT. Next time this is reported to HR."
          className="w-full rounded-md border border-border bg-background p-2 text-sm"
        />
        <p className="-mt-1 flex justify-between text-xs text-muted-foreground">
          <span>Shown in large text on the employee&apos;s screen until they press OK.</span>
          <span>{note.length}/500</span>
        </p>
        <div className="flex justify-end gap-2">
          <button type="button" onClick={onClose} className="h-9 rounded-md border border-border px-3 text-sm">
            Cancel
          </button>
          <button
            type="button"
            disabled={unlock.isPending}
            onClick={() => target && unlock.mutate(target)}
            className="inline-flex h-9 items-center gap-1.5 rounded-md bg-emerald-600 px-3 text-sm font-medium text-white hover:bg-emerald-700 disabled:opacity-60"
          >
            {unlock.isPending && <Loader2 className="w-4 h-4 animate-spin" />}
            {target?.kind === 'all' ? `Unlock all (${target.count})` : 'Unlock'}
          </button>
        </div>
      </DialogContent>
    </Dialog>
  );
}

function lockReason(l: ScreenGuardLock): string {
  const label = REASON_LABEL[l.reason] ?? 'Screen capture';
  return l.reason === 'capture' && l.captureProb != null ? `${label} ${Math.round(l.captureProb * 100)}%` : label;
}

/** Which PC the phone-code dialog is for: a listed lock, or a PC the admin picks (lock not uploaded yet). */
type OfflineCodeTarget = { pcId?: string; pcName?: string; lockId?: number; employee?: string };

/**
 * A locked PC with no network shows a request code on its lock screen. The employee reads it by phone;
 * this gives the answer code to read back.
 */
function OfflineCodeDialog({ target, onClose }: { target: OfflineCodeTarget | null; onClose: () => void }) {
  const queryClient = useQueryClient();
  const [pc, setPc] = useState('');
  const [code, setCode] = useState('');
  const [answer, setAnswer] = useState<{ answer: string; pcName: string } | null>(null);
  const open = !!target;
  useEffect(() => {
    if (open) {
      setPc(target?.pcId ?? '');
      setCode('');
      setAnswer(null);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open, target?.pcId, target?.lockId]);
  const machines = useQuery({
    queryKey: ['machines', 'offline-code-picker'],
    queryFn: machinesApi.list,
    enabled: open && !target?.pcId,
    staleTime: 60_000,
  });
  const digits = code.replace(/\D/g, '').slice(0, 8);
  const issue = useMutation({
    mutationFn: () => machinesApi.offlineUnlockCode(pc, digits, target?.lockId),
    onSuccess: (r) => {
      setAnswer(r);
      queryClient.invalidateQueries({ queryKey: ['screen-guard'] });
    },
  });
  const pcs = [...(machines.data?.machines ?? [])].sort((a, b) => a.hostname.localeCompare(b.hostname));
  return (
    <Dialog open={open} onOpenChange={(o) => !o && onClose()}>
      <DialogContent className="max-w-md">
        <DialogHeader>
          <DialogTitle>Unlock a PC that has no network</DialogTitle>
        </DialogHeader>
        <p className="text-sm text-muted-foreground">
          The lock screen of a PC with no network shows a code. Ask the employee to read it to you, type it here, and read
          the answer back. The employee types the answer on the lock screen.
        </p>
        <label className="text-sm font-medium" htmlFor="sg-offline-pc">
          PC
        </label>
        {target?.pcId ? (
          <div id="sg-offline-pc" className="rounded-md border border-border bg-muted px-2 py-1.5 text-sm">
            {target.pcName || 'This PC'}
            {target.employee ? <span className="text-muted-foreground"> · {target.employee}</span> : null}
          </div>
        ) : (
          <select
            id="sg-offline-pc"
            value={pc}
            onChange={(e) => {
              setPc(e.target.value);
              setAnswer(null);
              issue.reset();
            }}
            className="h-9 w-full rounded-md border border-border bg-background px-2 text-sm"
          >
            <option value="">{machines.isLoading ? 'Loading PCs' : 'Choose the PC'}</option>
            {pcs.map((m) => (
              <option key={m.id} value={m.id}>
                {m.hostname}
                {m.online ? '' : ' (offline)'}
              </option>
            ))}
          </select>
        )}
        <label className="text-sm font-medium" htmlFor="sg-offline-code">
          Code on the lock screen
        </label>
        <input
          id="sg-offline-code"
          inputMode="numeric"
          autoComplete="off"
          value={digits.length > 4 ? `${digits.slice(0, 4)}-${digits.slice(4)}` : digits}
          onChange={(e) => {
            setCode(e.target.value);
            setAnswer(null);
            issue.reset();
          }}
          onKeyDown={(e) => {
            if (e.key === 'Enter' && pc && digits.length === 8 && !issue.isPending) issue.mutate();
          }}
          placeholder="0000-0000"
          className="h-11 w-full rounded-md border border-border bg-background px-3 text-center font-mono text-xl tracking-widest"
        />
        {issue.isError && (
          <p className="text-sm font-medium text-red-600 dark:text-red-400">
            {(issue.error as Error).message || 'The code was not accepted.'}
          </p>
        )}
        {answer && (
          <div className="rounded-md border border-emerald-600/40 bg-emerald-600/10 p-3 text-center">
            <div className="text-xs text-muted-foreground">Answer for {answer.pcName}. Read it to the employee:</div>
            <div className="my-1 font-mono text-4xl font-bold tracking-widest text-emerald-700 dark:text-emerald-400">
              {answer.answer}
            </div>
            <div className="text-xs text-muted-foreground">
              It opens this one lock only and is recorded with your name. The web shows the PC as unlocked when its network
              is back.
            </div>
          </div>
        )}
        <div className="flex justify-end gap-2">
          <button type="button" onClick={onClose} className="h-9 rounded-md border border-border px-3 text-sm">
            Close
          </button>
          <button
            type="button"
            disabled={!pc || digits.length !== 8 || issue.isPending}
            onClick={() => issue.mutate()}
            className="inline-flex h-9 items-center gap-1.5 rounded-md bg-emerald-600 px-3 text-sm font-medium text-white hover:bg-emerald-700 disabled:opacity-60"
          >
            {issue.isPending && <Loader2 className="w-4 h-4 animate-spin" />}
            Get answer code
          </button>
        </div>
      </DialogContent>
    </Dialog>
  );
}

function fmtClock(iso: string | null): string {
  if (!iso) return '';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? '' : d.toLocaleTimeString();
}

/** Last time the PC was in contact (its lock check, else its background service). */
function lastContact(l: ScreenGuardLock): string {
  const t = Math.max(Date.parse(l.lastPollAt ?? '') || 0, Date.parse(l.pcLastSeenAt ?? '') || 0);
  return t > 0 ? new Date(t).toLocaleTimeString() : '';
}

/** Did the admin's unlock reach the PC? One line under every lock. */
function DeliveryStatus({ lock: l }: { lock: ScreenGuardLock }) {
  const pc = l.pcName || 'the PC';
  if (l.delivery === 'locked') {
    // Not unlocked yet: warn before the admin clicks, when the PC cannot receive anything.
    const last = lastContact(l);
    const stale = !l.lastPollAt || Date.now() - Date.parse(l.lastPollAt) > 45_000;
    if (l.offlineCodeAt)
      return (
        <div className="flex items-start gap-1 text-xs font-medium text-sky-700 dark:text-sky-400">
          <PhoneCall className="mt-px w-3.5 h-3.5 shrink-0" />
          Phone code given at {fmtClock(l.offlineCodeAt)}. Shown as unlocked here when {pc} reconnects.
        </div>
      );
    if (!stale) return null;
    return (
      <div className="flex items-start gap-1 text-xs font-medium text-amber-700 dark:text-amber-400">
        <WifiOff className="mt-px w-3.5 h-3.5 shrink-0" />
        {pc} is not in contact{last ? ` (last ${last})` : ''}. An unlock will wait until it reconnects.
      </div>
    );
  }
  if (l.delivery === 'applied')
    return (
      <div className="flex items-start gap-1 text-xs font-medium text-emerald-700 dark:text-emerald-400">
        <CheckCircle2 className="mt-px w-3.5 h-3.5 shrink-0" />
        Unlocked on {pc} at {fmtClock(l.appliedAt)}
      </div>
    );
  if (l.delivery === 'delivered')
    return (
      <div className="flex items-start gap-1 text-xs font-medium text-emerald-700 dark:text-emerald-400">
        <CheckCircle2 className="mt-px w-3.5 h-3.5 shrink-0" />
        Delivered to {pc} at {fmtClock(l.deliveredAt)}
      </div>
    );
  if (l.delivery === 'sending')
    return (
      <div className="flex items-start gap-1 text-xs font-medium text-sky-700 dark:text-sky-400">
        <Loader2 className="mt-px w-3.5 h-3.5 shrink-0 animate-spin" />
        Sending to {pc}. It arrives within a few seconds.
      </div>
    );
  const last = lastContact(l);
  return (
    <div className="flex items-start gap-1 text-xs font-medium text-amber-700 dark:text-amber-400">
      <WifiOff className="mt-px w-3.5 h-3.5 shrink-0" />
      Not delivered: {pc} is offline{last ? ` since ${last}` : ''}. It unlocks when it reconnects.
    </div>
  );
}

/** PCs that are locked right now — only an admin can unlock them. */
function LockedPcs({ employeeId }: { employeeId?: string }) {
  const [confirm, setConfirm] = useState<UnlockTarget | null>(null);
  const [phoneCode, setPhoneCode] = useState<OfflineCodeTarget | null>(null);
  const locks = useQuery({
    queryKey: ['screen-guard', 'locks', 'active', employeeId ?? ''],
    queryFn: () => screenGuardApi.locks({ status: 'active', employeeId }),
    // Faster while an unlock is on its way, so "Delivered" shows without a wait.
    refetchInterval: (q) => (q.state.data?.data.some((l) => l.unlockedAt) ? 3_000 : 10_000),
  });
  const rows = locks.data?.data ?? [];
  // Also listed: unlocks the PC has not received yet.
  const locked = rows.filter((l) => !l.unlockedAt).length;
  if (rows.length === 0) return null;

  return (
    <div className="rounded-lg border border-red-500/40 bg-red-500/5 p-3 space-y-2">
      <div className="flex items-center gap-2 text-sm font-semibold text-red-700 dark:text-red-400">
        <Lock className="w-4 h-4" />
        <span className="flex-1">
          Locked PCs ({locked}) — only an admin can unlock
          {rows.length > locked ? ` · ${rows.length - locked} unlock(s) not delivered yet` : ''}
        </span>
        {locked > 1 && (
          <button
            type="button"
            onClick={() => setConfirm({ kind: 'all', count: locked, employeeId })}
            className="inline-flex h-8 items-center gap-1.5 rounded-md bg-emerald-600 px-3 text-sm font-medium text-white hover:bg-emerald-700"
          >
            <LockOpen className="w-4 h-4" />
            Unlock all ({locked})
          </button>
        )}
      </div>
      <div className="space-y-2">
        {rows.map((l) => (
          <div key={l.id} className="flex flex-wrap items-center gap-3 rounded-md border border-border bg-background p-2">
            {l.hasSnapshot ? (
              // eslint-disable-next-line @next/next/no-img-element
              <img src={screenGuardApi.snapshotSrc(l.eventId)} alt="Lock snapshot" className="h-14 w-24 rounded object-cover bg-muted" />
            ) : (
              <div className="h-14 w-24 rounded bg-muted flex items-center justify-center text-[10px] text-muted-foreground">
                snapshot pending
              </div>
            )}
            {l.hasScreen && (
              // eslint-disable-next-line @next/next/no-img-element
              <img src={screenGuardApi.screenSrc(l.eventId)} alt="Screen at lock" className="h-14 w-24 rounded object-cover bg-muted" />
            )}
            <div className="min-w-0 flex-1 text-sm">
              <div className="font-medium truncate">
                {l.employeeName || l.employeeId} <span className="text-muted-foreground font-normal">({l.employeeId})</span>
              </div>
              <div className="text-xs text-muted-foreground">
                Locked {fmtTime(l.lockedAt)}
                {' · '}
                <span className="font-medium text-red-600 dark:text-red-400">{lockReason(l)}</span>
                {l.unlockedAt ? ` · Unlock pressed ${fmtClock(l.unlockedAt)}` : ''}
              </div>
              <DeliveryStatus lock={l} />
            </div>
            {!l.unlockedAt && (
              <div className="flex flex-wrap items-center gap-2">
                <button
                  type="button"
                  onClick={() =>
                    setPhoneCode({ pcId: l.pcId || undefined, pcName: l.pcName, lockId: l.id, employee: l.employeeName || l.employeeId })
                  }
                  title="The PC has no network: give the employee an unlock code by phone"
                  className="inline-flex h-8 items-center gap-1.5 rounded-md border border-border px-3 text-sm font-medium hover:bg-muted"
                >
                  <PhoneCall className="w-4 h-4" />
                  Phone code
                </button>
                <button
                  type="button"
                  onClick={() => setConfirm({ kind: 'one', lock: l })}
                  className="inline-flex h-8 items-center gap-1.5 rounded-md bg-emerald-600 px-3 text-sm font-medium text-white hover:bg-emerald-700"
                >
                  <LockOpen className="w-4 h-4" />
                  Unlock PC
                </button>
              </div>
            )}
          </div>
        ))}
      </div>
      <UnlockDialog target={confirm} onClose={() => setConfirm(null)} />
      <OfflineCodeDialog target={phoneCode} onClose={() => setPhoneCode(null)} />
    </div>
  );
}

/** Every blocked screen in the range (still locked + unlocked history), infinite scroll. */
function BlockedScreens({ base }: { base: { employeeId?: string; from?: string; to?: string } }) {
  const [confirm, setConfirm] = useState<UnlockTarget | null>(null);
  const [open, setOpen] = useState<ScreenGuardLock | null>(null);
  const locks = useInfiniteQuery({
    queryKey: ['screen-guard', 'locks', 'all', base],
    queryFn: ({ pageParam }) =>
      screenGuardApi.locks({ status: 'all', ...base, cursor: pageParam || undefined, limit: 40 }),
    initialPageParam: '',
    getNextPageParam: (last) => (last.hasMore && last.nextCursor ? last.nextCursor : undefined),
    placeholderData: keepPreviousData,
    refetchInterval: 15_000,
  });
  const rows = locks.data?.pages.flatMap((p) => p.data) ?? [];

  const sentinel = useRef<HTMLDivElement>(null);
  const { hasNextPage, isFetchingNextPage, fetchNextPage } = locks;
  useEffect(() => {
    const el = sentinel.current;
    if (!el) return;
    const io = new IntersectionObserver(
      (entries) => {
        if (entries[0]?.isIntersecting && hasNextPage && !isFetchingNextPage) void fetchNextPage();
      },
      { rootMargin: '300px' },
    );
    io.observe(el);
    return () => io.disconnect();
  }, [hasNextPage, isFetchingNextPage, fetchNextPage, rows.length]);

  if (locks.isLoading)
    return (
      <div className="flex justify-center py-10">
        <Loader2 className="w-6 h-6 animate-spin text-primary" />
      </div>
    );
  if (locks.isError)
    return (
      <div className="flex items-center gap-2 rounded-md border border-destructive/40 p-3 text-sm text-destructive">
        <AlertTriangle className="w-4 h-4" />
        {(locks.error as Error)?.message || 'Failed to load blocked screens'}
      </div>
    );
  if (rows.length === 0)
    return <p className="py-10 text-center text-sm text-muted-foreground">No blocked screens in this range.</p>;

  const stillLocked = rows.filter((l) => !l.unlockedAt).length;
  return (
    <>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <p className="text-xs text-muted-foreground">
          {rows.length}
          {hasNextPage ? '+' : ''} blocked screen(s) · {stillLocked} still locked
        </p>
        {stillLocked > 0 && (
          <button
            type="button"
            onClick={() => setConfirm({ kind: 'all', count: stillLocked, employeeId: base.employeeId })}
            className="inline-flex h-8 items-center gap-1.5 rounded-md bg-emerald-600 px-3 text-sm font-medium text-white hover:bg-emerald-700"
          >
            <LockOpen className="w-4 h-4" />
            Unlock all locked ({stillLocked})
          </button>
        )}
      </div>
      <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-4">
        {rows.map((l) => {
          const locked = !l.unlockedAt;
          return (
            <div key={l.id} className={`rounded-lg border overflow-hidden ${locked ? 'border-red-500/60' : 'border-border'}`}>
              <button type="button" onClick={() => setOpen(l)} className="block w-full text-left">
                <AlertImages eventId={l.eventId} hasCamera={l.hasSnapshot} hasScreen={l.hasScreen} />
              </button>
              <div className="p-2 space-y-1">
                <div className="flex items-center justify-between gap-2 text-sm">
                  <span className="font-medium truncate">{l.employeeName || l.employeeId}</span>
                  <span
                    className={`shrink-0 inline-flex items-center gap-1 rounded px-2 py-0.5 text-xs font-medium ${
                      locked
                        ? 'bg-red-500/15 text-red-600 dark:text-red-400'
                        : 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-400'
                    }`}
                  >
                    {locked ? <Lock className="w-3 h-3" /> : <LockOpen className="w-3 h-3" />}
                    {locked ? 'Locked' : 'Unlocked'}
                  </span>
                </div>
                <div className="text-xs font-medium text-red-600 dark:text-red-400">{lockReason(l)}</div>
                <div className="text-xs text-muted-foreground">Locked {fmtTime(l.lockedAt)}</div>
                {l.unlockedAt ? (
                  <div className="text-xs text-muted-foreground">
                    Unlocked {fmtTime(l.unlockedAt)}
                    {l.unlockedBy ? ` by ${l.unlockedBy}` : ''} · after{' '}
                    {hms((Date.parse(l.unlockedAt) - Date.parse(l.lockedAt)) / 1000)}
                    <DeliveryStatus lock={l} />
                  </div>
                ) : (
                  <button
                    type="button"
                    onClick={() => setConfirm({ kind: 'one', lock: l })}
                    className="mt-1 inline-flex h-7 items-center gap-1.5 rounded-md bg-emerald-600 px-2.5 text-xs font-medium text-white hover:bg-emerald-700"
                  >
                    <LockOpen className="w-3.5 h-3.5" />
                    Unlock PC
                  </button>
                )}
                {l.unlockNote && (
                  <div className="text-xs italic text-muted-foreground line-clamp-2">&ldquo;{l.unlockNote}&rdquo;</div>
                )}
              </div>
            </div>
          );
        })}
      </div>
      <div ref={sentinel} />
      {isFetchingNextPage && (
        <div className="flex justify-center py-2 text-xs text-muted-foreground">
          <Loader2 className="w-4 h-4 mr-2 animate-spin" /> Loading more…
        </div>
      )}
      {!hasNextPage && <p className="text-center text-xs text-muted-foreground">Showing all {rows.length}</p>}

      <UnlockDialog target={confirm} onClose={() => setConfirm(null)} />
      <Dialog open={!!open} onOpenChange={(o) => !o && setOpen(null)}>
        <DialogContent className="max-w-[min(96vw,1600px)] max-h-[94vh] overflow-y-auto">
          <DialogHeader>
            <DialogTitle>
              Blocked screen — {open?.employeeName || open?.employeeId} · {open ? fmtTime(open.lockedAt) : ''}
            </DialogTitle>
          </DialogHeader>
          {open && (open.hasSnapshot || open.hasScreen) && (
            <AlertImages eventId={open.eventId} hasCamera={open.hasSnapshot} hasScreen={open.hasScreen} large />
          )}
          {open && (
            <div className="grid grid-cols-2 gap-2 text-sm md:grid-cols-4">
              <div>
                <div className="text-xs text-muted-foreground">Reason</div>
                {lockReason(open)}
              </div>
              <div>
                <div className="text-xs text-muted-foreground">Status</div>
                {open.unlockedAt ? 'Unlocked' : 'Still locked'}
                <DeliveryStatus lock={open} />
              </div>
              <div>
                <div className="text-xs text-muted-foreground">Unlocked</div>
                {open.unlockedAt ? `${fmtTime(open.unlockedAt)}${open.unlockedBy ? ` by ${open.unlockedBy}` : ''}` : '—'}
              </div>
              <div>
                <div className="text-xs text-muted-foreground">Message to employee</div>
                {open.unlockNote || '—'}
              </div>
            </div>
          )}
        </DialogContent>
      </Dialog>
    </>
  );
}

function ScreenGuardInner() {
  // Default All time: alerts are sparse (often none today). Today showed an empty
  // page even when 1400+ historical CAPTURE/PERSON/watch alerts exist.
  const [phoneCode, setPhoneCode] = useState<OfflineCodeTarget | null>(null);
  const { filter, setFilter, extra, setExtra } = useUrlActivityFilter<{ employeeId: string; view: string; kind: string }>(
    { employeeId: {}, view: {}, kind: {} },
    { employeeId: '', view: 'alerts', kind: '' },
    'all',
  );
  const view: View =
    extra.view === 'presence' || extra.view === 'all' || extra.view === 'locks' ? extra.view : 'alerts';
  const kind = ALERT_KINDS.find(([k]) => k === extra.kind) ?? ALERT_KINDS[0];
  const listType = view === 'alerts' ? kind[2] : VIEW_TYPES[view];
  const [open, setOpen] = useState<ScreenGuardEvent | null>(null);

  const employeesQuery = useQuery({
    queryKey: ['employees', 'screen-guard-picker'],
    queryFn: () => employeesApi.list({ page: 1, perPage: 200 }),
  });

  const base = useMemo(
    () => ({
      employeeId: extra.employeeId || undefined,
      from: filter.preset === 'all' ? undefined : filter.dateFrom || undefined,
      to: filter.preset === 'all' ? undefined : filter.dateTo || undefined,
    }),
    [extra.employeeId, filter.preset, filter.dateFrom, filter.dateTo],
  );

  const summary = useQuery({
    queryKey: ['screen-guard', 'summary', base],
    queryFn: () => screenGuardApi.summary(base),
    placeholderData: keepPreviousData,
  });

  const events = useInfiniteQuery({
    queryKey: ['screen-guard', 'events', base, view, listType],
    queryFn: ({ pageParam }) =>
      screenGuardApi.list({ ...base, type: listType, cursor: pageParam || undefined, limit: 40 }),
    initialPageParam: '',
    getNextPageParam: (last) => (last.hasMore && last.nextCursor ? last.nextCursor : undefined),
    placeholderData: keepPreviousData,
    enabled: view !== 'locks',
  });
  const rows = events.data?.pages.flatMap((p) => p.data) ?? [];

  const sentinel = useRef<HTMLDivElement>(null);
  const { hasNextPage, isFetchingNextPage, fetchNextPage } = events;
  useEffect(() => {
    const el = sentinel.current;
    if (!el) return;
    const io = new IntersectionObserver(
      (entries) => {
        if (entries[0]?.isIntersecting && hasNextPage && !isFetchingNextPage) void fetchNextPage();
      },
      { rootMargin: '300px' },
    );
    io.observe(el);
    return () => io.disconnect();
  }, [hasNextPage, isFetchingNextPage, fetchNextPage]);

  const s = summary.data;
  const tracked = (s?.presentTotalS ?? 0) + (s?.absentTotalS ?? 0);

  return (
    <div className="space-y-4 animate-fade-in">
      <div className="bg-card rounded-xl border border-border p-5 space-y-4">
        <div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
          <div className="flex items-center gap-2">
            <ShieldAlert className="w-5 h-5 text-primary" />
            <div>
              <h3 className="font-display font-semibold text-foreground">Screen Capture Guard</h3>
              <p className="text-xs text-muted-foreground">
                The shift webcam watches for a phone aimed at the screen, a wristwatch / smartwatch or earbuds /
                handsfree on the employee, and tracks whether the enrolled employee is in front of the PC. Analysed on
                each PC; alerts arrive here with a camera photo and a screenshot.
              </p>
            </div>
          </div>
          <div className="flex items-center gap-2">
          {extra.employeeId && (
            <Link
              href={`/live-stream?ids=${encodeURIComponent(extra.employeeId)}`}
              className="inline-flex h-9 items-center gap-1.5 rounded-md bg-amber-600 px-3 text-sm font-medium text-white hover:bg-amber-700"
              title="Open the live stream, then press Guard to see the detection boxes live"
            >
              <ScanEye className="w-4 h-4" />
              Watch live detection
            </Link>
          )}
          <select
            value={extra.employeeId}
            onChange={(e) => setExtra({ employeeId: e.target.value })}
            className="h-9 rounded-md border border-border bg-background px-2 text-sm min-w-[12rem]"
          >
            <option value="">All employees</option>
            {(employeesQuery.data?.data ?? []).map((e) => (
              <option key={e.employeeId} value={e.employeeId}>
                {e.name} ({e.employeeId})
              </option>
            ))}
          </select>
          </div>
        </div>

        <LockedPcs employeeId={extra.employeeId || undefined} />

        <div className="-mt-1 flex justify-end">
          <button
            type="button"
            onClick={() => setPhoneCode({})}
            className="inline-flex h-8 items-center gap-1.5 rounded-md border border-border px-3 text-sm hover:bg-muted"
          >
            <PhoneCall className="w-4 h-4" />
            Unlock a PC that has no network
          </button>
        </div>
        <OfflineCodeDialog target={phoneCode} onClose={() => setPhoneCode(null)} />

        <ActivityFilters value={filter} onChange={setFilter} searchShow={false} />

        <div className="grid grid-cols-2 gap-3 md:grid-cols-4">
          <Tile
            icon={Smartphone}
            label="Alerts"
            value={String(s?.alerts ?? 0)}
            hint={s?.lastAlertAt ? `last ${fmtTime(s.lastAlertAt)}` : 'none in range'}
          />
          <Tile
            icon={UserCheck}
            label="In front of PC"
            value={hms(s?.presentTotalS)}
            hint={tracked > 0 ? `${Math.round(((s?.presentTotalS ?? 0) / tracked) * 100)}% of watched time` : undefined}
          />
          <Tile icon={UserX} label="Away" value={hms(s?.absentTotalS)} />
          <Tile icon={ScanFace} label="Sessions" value={String(s?.sessions ?? 0)} hint={`${s?.employees ?? 0} employee(s)`} />
        </div>

        <div className="flex gap-2">
          {(
            [
              ['alerts', 'Alerts'],
              ['locks', 'Blocked screens'],
              ['presence', 'Presence timeline'],
              ['all', 'All events'],
            ] as const
          ).map(([v, label]) => (
            <button
              key={v}
              type="button"
              onClick={() => setExtra({ view: v })}
              className={`h-8 rounded-md px-3 text-sm border ${
                view === v ? 'bg-primary text-primary-foreground border-primary' : 'border-border hover:bg-muted'
              }`}
            >
              {label}
            </button>
          ))}
        </div>

        {view === 'alerts' && (
          <div className="flex flex-wrap gap-1.5">
            {ALERT_KINDS.map(([k, label]) => (
              <button
                key={k || 'all'}
                type="button"
                onClick={() => setExtra({ kind: k })}
                className={`h-7 rounded-full px-3 text-xs border ${
                  kind[0] === k ? 'bg-foreground text-background border-foreground' : 'border-border hover:bg-muted'
                }`}
              >
                {label}
              </button>
            ))}
          </div>
        )}

        {view === 'locks' ? (
          <BlockedScreens base={base} />
        ) : events.isLoading ? (
          <div className="flex justify-center py-10">
            <Loader2 className="w-6 h-6 animate-spin text-primary" />
          </div>
        ) : events.isError ? (
          <div className="flex items-center gap-2 rounded-md border border-destructive/40 p-3 text-sm text-destructive">
            <AlertTriangle className="w-4 h-4" />
            {(events.error as Error)?.message || 'Failed to load events'}
          </div>
        ) : rows.length === 0 ? (
          <p className="py-10 text-center text-sm text-muted-foreground">
            {view === 'alerts' ? 'No alerts in this range.' : 'No events in this range.'}
          </p>
        ) : view === 'alerts' ? (
          <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-3 xl:grid-cols-4">
            {rows.map((ev) => (
              <button
                key={ev.id}
                type="button"
                onClick={() => setOpen(ev)}
                className="text-left rounded-lg border border-border overflow-hidden hover:border-primary transition-colors"
              >
                <AlertImages eventId={ev.id} hasCamera={ev.hasSnapshot} hasScreen={ev.hasScreen} />
                <div className="p-2 space-y-0.5">
                  <div className="flex items-center justify-between text-sm">
                    <span className="font-medium truncate">{ev.employeeName || ev.employeeId}</span>
                    <span
                      className={`font-semibold ${
                        ev.eventType === 'WRISTWATCH_ALERT'
                          ? 'text-cyan-700 dark:text-cyan-400'
                          : ev.eventType === 'EARBUDS_ALERT'
                            ? 'text-fuchsia-700 dark:text-fuchsia-400'
                            : 'text-red-600 dark:text-red-400'
                      }`}
                    >
                      {alertBadge(ev)}
                    </span>
                  </div>
                  <div className="text-xs text-muted-foreground">
                    {EVENT_LABEL[ev.eventType]?.label ?? ev.eventType} · {fmtTime(ev.occurredAt)}
                  </div>
                  <div className="text-xs text-muted-foreground">
                    {ev.personId || 'Not identified'} · in front {hms(ev.frontS)}
                  </div>
                </div>
              </button>
            ))}
          </div>
        ) : (
          <div className="overflow-x-auto rounded-lg border border-border">
            <table className="w-full text-sm">
              <thead className="bg-muted/50 text-xs text-muted-foreground">
                <tr>
                  <th className="px-3 py-2 text-left">Time</th>
                  <th className="px-3 py-2 text-left">Employee</th>
                  <th className="px-3 py-2 text-left">Event</th>
                  <th className="px-3 py-2 text-left">Employee in front</th>
                  <th className="px-3 py-2 text-left">Session present / away</th>
                </tr>
              </thead>
              <tbody>
                {rows.map((ev) => {
                  const meta = EVENT_LABEL[ev.eventType] ?? { label: ev.eventType, className: 'bg-muted' };
                  return (
                    <tr
                      key={ev.id}
                      className={`border-t border-border ${ev.hasSnapshot || ev.hasScreen ? 'cursor-pointer hover:bg-muted/40' : ''}`}
                      onClick={() => (ev.hasSnapshot || ev.hasScreen) && setOpen(ev)}
                    >
                      <td className="px-3 py-2 whitespace-nowrap">{fmtTime(ev.occurredAt)}</td>
                      <td className="px-3 py-2">{ev.employeeName || ev.employeeId}</td>
                      <td className="px-3 py-2">
                        <span className={`rounded px-2 py-0.5 text-xs font-medium ${meta.className}`}>{meta.label}</span>
                        {isAlertEvent(ev.eventType) && (ev.eventType !== 'CAPTURE_ALERT' || ev.captureProb != null) && (
                          <span className="ml-2 text-xs text-muted-foreground">{alertBadge(ev)}</span>
                        )}
                      </td>
                      <td className="px-3 py-2">{ev.frontS != null ? hms(ev.frontS) : '—'}</td>
                      <td className="px-3 py-2 text-muted-foreground">
                        {hms(ev.presentTotalS)} / {hms(ev.absentTotalS)}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )}

        {view !== 'locks' && <div ref={sentinel} />}
        {view !== 'locks' && isFetchingNextPage && (
          <div className="flex justify-center py-2 text-xs text-muted-foreground">
            <Loader2 className="w-4 h-4 mr-2 animate-spin" /> Loading more…
          </div>
        )}
        {view !== 'locks' && !hasNextPage && rows.length > 0 && (
          <p className="text-center text-xs text-muted-foreground">Showing all {rows.length}</p>
        )}
      </div>

      <Dialog open={!!open} onOpenChange={(o) => !o && setOpen(null)}>
        <DialogContent className="max-w-[min(96vw,1600px)] max-h-[94vh] overflow-y-auto">
          <DialogHeader>
            <DialogTitle>
              {alertTitle(open?.eventType)} — {open?.employeeName || open?.employeeId} ·{' '}
              {open ? fmtTime(open.occurredAt) : ''}
            </DialogTitle>
          </DialogHeader>
          {open && (open.hasSnapshot || open.hasScreen) && (
            <AlertImages eventId={open.id} hasCamera={open.hasSnapshot} hasScreen={open.hasScreen} large />
          )}
          {open && (
            <div className="grid grid-cols-2 gap-2 text-sm md:grid-cols-4">
              <div>
                <div className="text-xs text-muted-foreground">
                  {alertBadgeLabel(open.eventType)}
                </div>
                {alertBadge(open)}
              </div>
              <div>
                <div className="text-xs text-muted-foreground">Person</div>
                {open.personId || 'Not identified'}
              </div>
              <div>
                <div className="text-xs text-muted-foreground">Employee in front</div>
                {hms(open.frontS)}
              </div>
              <div>
                <div className="text-xs text-muted-foreground">Away this session</div>
                {hms(open.absentTotalS)}
              </div>
            </div>
          )}
        </DialogContent>
      </Dialog>
    </div>
  );
}

/**
 * Webcam snapshot (annotated detection) + desktop screenshot taken at the same moment, side by side.
 * Cards show both halves; dialogs (large) show both full size, each opening in a new tab.
 */
function AlertImages({
  eventId,
  hasCamera,
  hasScreen,
  large,
}: {
  eventId: string;
  hasCamera: boolean;
  hasScreen?: boolean;
  large?: boolean;
}) {
  const items = [
    { key: 'camera', label: 'Camera', caption: 'Camera capture', has: hasCamera, src: screenGuardApi.snapshotSrc(eventId) },
    { key: 'screen', label: 'Screen', caption: 'Screen at the moment of the alert', has: !!hasScreen, src: screenGuardApi.screenSrc(eventId) },
  ].filter((i) => i.has);
  if (items.length === 0) {
    return (
      <div className="w-full aspect-video bg-muted flex items-center justify-center text-xs text-muted-foreground">
        No snapshot
      </div>
    );
  }
  if (large) {
    // Camera and screen side by side (same moment), the clean camera copy below.
    // Click any picture to open the original file in a new tab.
    const big = [
      ...(hasCamera ? [{ key: 'camera', caption: 'Camera — with detection', src: screenGuardApi.snapshotSrc(eventId), optional: false }] : []),
      ...(hasScreen ? [{ key: 'screen', caption: 'Screen at the moment of the alert', src: screenGuardApi.screenSrc(eventId), optional: false }] : []),
      ...(hasCamera ? [{ key: 'clean', caption: 'Camera — clean picture (evidence)', src: screenGuardApi.cleanSrc(eventId), optional: true }] : []),
    ];
    return (
      <div className="grid gap-4 md:grid-cols-2">
        {big.map((i) => (
          <BigImage key={i.key} caption={i.caption} src={i.src} optional={i.optional} />
        ))}
      </div>
    );
  }
  return (
    <div className={`grid ${items.length > 1 ? 'grid-cols-2 gap-px bg-border' : ''}`}>
      {items.map((i) => (
        <div key={i.key} className="relative">
          {/* eslint-disable-next-line @next/next/no-img-element */}
          <img src={i.src} alt={i.caption} loading="lazy" className="w-full aspect-video object-cover bg-muted" />
          <span className="absolute left-1 top-1 rounded bg-black/60 px-1.5 py-0.5 text-[10px] font-medium text-white">
            {i.label}
          </span>
        </div>
      ))}
    </div>
  );
}

/** One full-width evidence picture; an optional one (clean copy) hides itself when the server has none. */
function BigImage({ caption, src, optional }: { caption: string; src: string; optional: boolean }) {
  const [missing, setMissing] = useState(false);
  if (missing && optional) return null;
  return (
    <figure className="space-y-1">
      <figcaption className="flex items-center justify-between text-xs font-medium text-muted-foreground">
        <span>{caption}</span>
        <a href={src} target="_blank" rel="noreferrer" className="underline">
          Open full size
        </a>
      </figcaption>
      <a href={src} target="_blank" rel="noreferrer">
        {/* eslint-disable-next-line @next/next/no-img-element */}
        <img src={src} alt={caption} onError={() => setMissing(true)} className="w-full rounded-md bg-muted" />
      </a>
    </figure>
  );
}

export default function ScreenGuardPage() {
  return (
    <Suspense
      fallback={
        <div className="flex items-center justify-center min-h-[400px]">
          <Loader2 className="w-8 h-8 animate-spin text-primary" />
        </div>
      }
    >
      <ScreenGuardInner />
    </Suspense>
  );
}
