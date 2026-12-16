'use client';

import { useEffect, useRef, useState } from 'react';
import { usePathname } from 'next/navigation';
import { toast } from 'sonner';
import { authApi, type SessionClock } from '@/lib/api';
import { Button } from '@/components/ui/button';
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle,
} from '@/components/ui/dialog';

/** Seconds before the sign-out at which the warning appears. */
const WARN_SECONDS = 60;
/** How often an active tab tells the server "somebody is here". */
const REPORT_MS = 60_000;
/**
 * Wall screens that are watched, not touched: while one of these is open the person counts
 * as present. (The longest-session limit still applies to them.)
 */
const WATCH_ONLY_PAGES = ['/control-room', '/live-stream/theater'];

function goToLogin(reason: 'idle' | 'expired') {
  if (typeof window === 'undefined' || window.location.pathname.startsWith('/login')) return;
  window.location.replace(`/login?ended=${reason}`);
}

/**
 * Automatic sign-out (Settings → Login Security).
 *
 * The SERVER decides: it ends a session when nobody used the console for the set time, or
 * when the longest session length is reached, and refuses that browser from then on. This
 * component only (1) tells the server when a person really uses the console — mouse or
 * keyboard, not the page's own background refreshes — and (2) shows a warning with a
 * countdown before the server's limit, then leaves to the sign-in page.
 *
 * Every tab asks the server for the time left, so a second tab the person is working in
 * keeps this one alive.
 */
export default function AutoSignOut({ enabled }: { enabled: boolean }) {
  const pathname = usePathname();
  const watchOnly = WATCH_ONLY_PAGES.some((p) => pathname === p || pathname.startsWith(p + '/'));
  const watchOnlyRef = useRef(watchOnly);
  watchOnlyRef.current = watchOnly;

  const lastInput = useRef(Date.now());
  const lastReport = useRef(0);
  /** The server's last answer and when it arrived. */
  const clock = useRef<{ at: number; c: SessionClock } | null>(null);
  const leaving = useRef(false);
  const warnedTotal = useRef(false);
  const [secondsLeft, setSecondsLeft] = useState<number | null>(null);

  useEffect(() => {
    if (!enabled) return;
    let stopped = false;

    const report = async (active: boolean): Promise<SessionClock | null> => {
      try {
        const c = await authApi.activity(active);
        if (!stopped) clock.current = { at: Date.now(), c };
        if (active) lastReport.current = Date.now();
        return c;
      } catch {
        return null; // offline / server restarting: keep the last answer
      }
    };

    const onInput = () => {
      lastInput.current = Date.now();
    };
    const events: (keyof WindowEventMap)[] = ['mousemove', 'mousedown', 'keydown', 'wheel', 'touchstart', 'scroll'];
    events.forEach((e) => window.addEventListener(e, onInput, { passive: true, capture: true }));

    void report(true); // opening the console is activity

    const tick = setInterval(async () => {
      if (stopped || leaving.current) return;
      const now = Date.now();
      if (watchOnlyRef.current && document.visibilityState === 'visible') lastInput.current = now;

      // Somebody used this tab since the last report: tell the server (at most once a
      // minute — or at once while the warning is up, so it goes away).
      const usedSinceReport = lastInput.current > lastReport.current;
      const warning = clock.current !== null && idleLeft(now) <= WARN_SECONDS;
      if (usedSinceReport && (now - lastReport.current >= REPORT_MS || warning)) {
        await report(true);
      } else if (!clock.current || now - clock.current.at >= REPORT_MS) {
        await report(false); // idle tab: only read the time left (another tab may be in use)
      }
      if (stopped || !clock.current) return;

      const total = totalLeft(now);
      if (total !== null) {
        if (total <= 0) return leave('expired');
        if (total <= 300 && !warnedTotal.current) {
          warnedTotal.current = true;
          toast.warning('Your session will end soon', {
            description: 'You are approaching the maximum session length and will be signed out in about 5 minutes. Please save your work. You can sign in again immediately.',
            duration: 30_000,
          });
        }
      }

      const idle = clock.current.c.idleMinutes > 0 ? idleLeft(now) : null;
      if (idle === null) return setSecondsLeft(null);
      if (idle <= 0) {
        // Ask once more before leaving: another tab may have reported activity.
        const fresh = await report(false);
        if (!fresh || fresh.idleSecondsLeft <= 0) return leave('idle');
        return setSecondsLeft(null);
      }
      setSecondsLeft(idle <= WARN_SECONDS ? Math.ceil(idle) : null);
    }, 1000);

    function idleLeft(now: number): number {
      const k = clock.current!;
      return k.c.idleSecondsLeft - (now - k.at) / 1000;
    }
    function totalLeft(now: number): number | null {
      const k = clock.current!;
      return k.c.totalSecondsLeft < 0 ? null : k.c.totalSecondsLeft - (now - k.at) / 1000;
    }
    async function leave(reason: 'idle' | 'expired') {
      if (leaving.current) return;
      leaving.current = true;
      try {
        await authApi.logout();
      } catch {
        // the server has already ended the session
      }
      goToLogin(reason);
    }

    return () => {
      stopped = true;
      clearInterval(tick);
      events.forEach((e) => window.removeEventListener(e, onInput, { capture: true }));
    };
  }, [enabled]);

  const stay = () => {
    lastInput.current = Date.now();
    setSecondsLeft(null);
    authApi.activity(true).then(
      (c) => {
        clock.current = { at: Date.now(), c };
        lastReport.current = Date.now();
      },
      () => undefined,
    );
  };

  return (
    <Dialog open={secondsLeft !== null} onOpenChange={(v) => !v && stay()}>
      <DialogContent className="max-w-sm">
        <DialogHeader>
          <DialogTitle>Session about to time out</DialogTitle>
          <DialogDescription>
            You have been inactive for a while. For your security, you will be signed out in{' '}
            <b className="text-foreground">{secondsLeft ?? 0} second{secondsLeft === 1 ? '' : 's'}</b>.
            Select Stay signed in to continue.
          </DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button onClick={stay} autoFocus>Stay signed in</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
