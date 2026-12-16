'use client';

import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Clock, Copy, Eye, EyeOff, KeyRound, Loader2, Lock, QrCode, ShieldCheck, ShieldOff, Smartphone } from 'lucide-react';
import { toast } from 'sonner';
import { twoFactorApi, type TwoFactorSetupInfo } from '@/lib/api';
import { Badge } from '@/components/ui/badge';
import { Button } from '@/components/ui/button';
import { Input } from '@/components/ui/input';
import { Label } from '@/components/ui/label';
import {
  Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle,
} from '@/components/ui/dialog';
import { formatDateTime } from '@/lib/format';
import { QRCodeSVG } from 'qrcode.react';

type Step =
  | { kind: 'closed' }
  | { kind: 'password'; purpose: 'setup' | 'disable' | 'codes' }
  | { kind: 'scan'; setup: TwoFactorSetupInfo }
  | { kind: 'codes'; codes: string[] };

function copy(text: string, what: string) {
  navigator.clipboard?.writeText(text).then(
    () => toast.success(`${what} copied`),
    () => toast.error('Could not copy. Please write it down.'),
  );
}

/** The set-up key in groups of four, as authenticator apps show it. */
export function groupKey(secret: string): string {
  return secret.replace(/(.{4})/g, '$1 ').trim();
}

/**
 * The signed-in user's own second factor: a 6-digit code from a phone authenticator app,
 * asked after the password at every sign-in. Works with no internet.
 */
export default function TwoFactorCard() {
  const qc = useQueryClient();
  const status = useQuery({ queryKey: ['two-factor'], queryFn: twoFactorApi.status });
  const [step, setStep] = useState<Step>({ kind: 'closed' });
  const [password, setPassword] = useState('');
  const [code, setCode] = useState('');
  const [showPw, setShowPw] = useState(false);

  const close = () => {
    setStep({ kind: 'closed' });
    setPassword('');
    setCode('');
    setShowPw(false);
  };
  const fail = (e: unknown) => toast.error((e as Error).message || 'That did not work');
  const refresh = () => qc.invalidateQueries({ queryKey: ['two-factor'] });

  const enabled = !!status.data?.enabled;
  const required = !!status.data?.required;

  // Password (and, when a second factor exists, a current code) confirm every change.
  const confirm = useMutation({
    mutationFn: async (purpose: 'setup' | 'disable' | 'codes') => {
      if (purpose === 'setup') return { purpose, setup: await twoFactorApi.setup(password, enabled ? code : undefined) } as const;
      if (purpose === 'disable') {
        await twoFactorApi.disable(password, code);
        return { purpose } as const;
      }
      return { purpose, codes: (await twoFactorApi.renewRecoveryCodes(password, code)).recoveryCodes } as const;
    },
    onSuccess: (r) => {
      setPassword('');
      setCode('');
      if (r.purpose === 'setup') setStep({ kind: 'scan', setup: r.setup });
      else if (r.purpose === 'codes') {
        setStep({ kind: 'codes', codes: r.codes });
        refresh();
      } else {
        toast.success('Second factor switched off');
        close();
        refresh();
      }
    },
    onError: fail,
  });

  const enable = useMutation({
    mutationFn: () => twoFactorApi.enable(code),
    onSuccess: (r) => {
      setCode('');
      setStep({ kind: 'codes', codes: r.recoveryCodes });
      refresh();
    },
    onError: fail,
  });

  return (
    <section className="bg-card rounded-2xl border border-border p-5 space-y-4">
      <header className="flex flex-col sm:flex-row sm:items-start sm:justify-between gap-3">
        <div>
          <h2 className="text-sm font-semibold text-foreground flex items-center gap-2">
            <Smartphone className="w-4 h-4 text-muted-foreground" /> Second factor (authenticator app)
          </h2>
          <p className="text-xs text-muted-foreground mt-1 max-w-2xl">
            After your password, the console asks for a 6-digit code from an app on your phone (Google Authenticator,
            Microsoft Authenticator or similar). Somebody who learns your password still cannot sign in. The app needs no
            internet.
          </p>
        </div>
        {status.isLoading ? <Loader2 className="w-4 h-4 animate-spin text-muted-foreground" /> : enabled ? (
          <Badge variant="secondary" className="bg-success/10 text-success border-success/30 self-start">
            <ShieldCheck className="w-3 h-3 mr-1" /> On
          </Badge>
        ) : (
          <Badge variant="secondary" className="bg-warning/10 text-warning border-warning/30 self-start">
            <ShieldOff className="w-3 h-3 mr-1" /> Off
          </Badge>
        )}
      </header>

      {status.isError && <p className="text-xs text-destructive">{(status.error as Error).message}</p>}

      {status.data && (
        <>
          {enabled ? (
            <p className="text-xs text-muted-foreground">
              On since {formatDateTime(status.data.enabledAt)}.{' '}
              <span className={status.data.recoveryCodesLeft <= 3 ? 'text-warning' : ''}>
                {status.data.recoveryCodesLeft} recovery code(s) left
              </span>
              {status.data.recoveryCodesLeft <= 3 && '. Generate a new set before they run out.'}
            </p>
          ) : (
            <p className="text-xs text-muted-foreground">
              {required
                ? 'The administrator requires a second factor for every account: you will be asked to set it up at your next sign-in.'
                : 'Your account is protected by the password only.'}
            </p>
          )}
          <div className="flex flex-wrap gap-2">
            {!enabled && (
              <Button size="sm" onClick={() => setStep({ kind: 'password', purpose: 'setup' })}>
                <KeyRound className="w-3.5 h-3.5 mr-1.5" /> Set up
              </Button>
            )}
            {enabled && (
              <>
                <Button size="sm" variant="outline" onClick={() => setStep({ kind: 'password', purpose: 'codes' })}>
                  New recovery codes
                </Button>
                <Button size="sm" variant="outline" onClick={() => setStep({ kind: 'password', purpose: 'setup' })}>
                  Move to another phone
                </Button>
                {!required && (
                  <Button size="sm" variant="outline" className="text-destructive" onClick={() => setStep({ kind: 'password', purpose: 'disable' })}>
                    Switch off
                  </Button>
                )}
              </>
            )}
          </div>
        </>
      )}

      {/* Confirm with password (+ current code) */}
      <Dialog open={step.kind === 'password'} onOpenChange={(v) => !v && close()}>
        <DialogContent className="max-w-md">
          <DialogHeader>
            <div className="mx-auto mb-3 flex h-12 w-12 items-center justify-center rounded-2xl bg-primary/10 text-primary">
              <Lock className="h-6 w-6" />
            </div>
            <DialogTitle className="text-center">
              {step.kind === 'password' && (step.purpose === 'disable' ? 'Turn off the second factor'
                : step.purpose === 'codes' ? 'Make new recovery codes'
                : enabled ? 'Move to another phone' : 'Set up the second factor')}
            </DialogTitle>
            <DialogDescription className="text-center">
              {step.kind === 'password' && step.purpose === 'codes'
                ? 'Confirm it is you. Your current recovery codes will stop working.'
                : 'Confirm it is you to continue.'}
            </DialogDescription>
          </DialogHeader>
          <form
            className="space-y-5"
            onSubmit={(e) => {
              e.preventDefault();
              if (step.kind === 'password') confirm.mutate(step.purpose);
            }}
          >
            {step.kind === 'password' && step.purpose !== 'disable' && (
              <div className="flex items-start gap-2 rounded-lg border border-primary/20 bg-primary/5 px-3 py-2.5 text-xs text-muted-foreground">
                <Smartphone className="mt-px h-3.5 w-3.5 shrink-0 text-primary" />
                <span>
                  {step.purpose === 'codes'
                    ? "Next, you'll see a fresh set of one-time recovery codes."
                    : "Next, you'll scan a QR code with your authenticator app."}
                </span>
              </div>
            )}
            <div className="space-y-2">
              <Label htmlFor="tfa-password" className="text-xs font-medium">Your password</Label>
              <div className="relative">
                <KeyRound className="pointer-events-none absolute left-3 top-1/2 h-4 w-4 -translate-y-1/2 text-muted-foreground" />
                <Input
                  id="tfa-password"
                  type={showPw ? 'text' : 'password'}
                  value={password}
                  onChange={(e) => setPassword(e.target.value)}
                  autoFocus
                  autoComplete="current-password"
                  placeholder="Enter your account password"
                  className="pl-9 pr-10"
                />
                <button
                  type="button"
                  tabIndex={-1}
                  onClick={() => setShowPw((s) => !s)}
                  aria-label={showPw ? 'Hide password' : 'Show password'}
                  className="absolute right-2 top-1/2 -translate-y-1/2 rounded p-1.5 text-muted-foreground transition-colors hover:text-foreground"
                >
                  {showPw ? <EyeOff className="h-4 w-4" /> : <Eye className="h-4 w-4" />}
                </button>
              </div>
            </div>
            {enabled && (
              <div className="space-y-2">
                <Label htmlFor="tfa-current-code" className="text-xs font-medium">Code from the app now (or a recovery code)</Label>
                <Input
                  id="tfa-current-code"
                  value={code}
                  onChange={(e) => setCode(e.target.value)}
                  autoComplete="one-time-code"
                  placeholder="123456"
                  className="font-mono tracking-[0.25em]"
                  maxLength={16}
                />
              </div>
            )}
            <DialogFooter className="gap-2 pt-3 sm:gap-2">
              <Button type="button" variant="outline" onClick={close}>Cancel</Button>
              <Button type="submit" disabled={confirm.isPending || !password || (enabled && code.trim().length < 6)}>
                {confirm.isPending && <Loader2 className="mr-1.5 h-3.5 w-3.5 animate-spin" />} Continue
              </Button>
            </DialogFooter>
          </form>
        </DialogContent>
      </Dialog>

      {/* Add the key to the phone and prove a code */}
      <Dialog open={step.kind === 'scan'} onOpenChange={(v) => !v && close()}>
        <DialogContent className="max-w-md">
          <DialogHeader>
            <div className="mx-auto mb-3 flex h-12 w-12 items-center justify-center rounded-2xl bg-primary/10 text-primary">
              <Smartphone className="h-6 w-6" />
            </div>
            <DialogTitle className="text-center">Set up your authenticator</DialogTitle>
            <DialogDescription className="text-center">
              Two quick steps. Nothing is enabled until you enter a valid code.
            </DialogDescription>
          </DialogHeader>
          {step.kind === 'scan' && (
            <form
              className="space-y-5"
              onSubmit={(e) => {
                e.preventDefault();
                enable.mutate();
              }}
            >
              {/* Step 1 — scan */}
              <div className="rounded-xl border border-border bg-muted/30 p-4">
                <div className="mb-3 flex items-center gap-2.5">
                  <span className="flex h-5 w-5 items-center justify-center rounded-full bg-primary text-[11px] font-bold text-primary-foreground">1</span>
                  <span className="text-sm font-semibold text-foreground">Scan the QR code</span>
                  <QrCode className="ml-auto h-4 w-4 text-muted-foreground" />
                </div>
                <p className="mb-3 text-xs text-muted-foreground">
                  Open Google Authenticator, Microsoft Authenticator, or a similar app, choose <b>Scan a QR code</b>, and point the camera at the code below.
                </p>
                <div className="flex justify-center">
                  <div className="rounded-xl bg-white p-4 shadow-sm ring-1 ring-black/5">
                    <QRCodeSVG value={step.setup.url} size={184} level="M" marginSize={2} />
                  </div>
                </div>
                <details className="mt-3 text-xs">
                  <summary className="cursor-pointer select-none text-muted-foreground transition-colors hover:text-foreground">
                    Can&apos;t scan? Enter a setup key by hand
                  </summary>
                  <div className="mt-2 space-y-2">
                    <p className="text-muted-foreground">
                      Add an account, choose <b>Enter a setup key</b>, set the account name to your e-mail, and set the key type to <b>time based</b>.
                    </p>
                    <div className="flex items-center gap-2 rounded-lg border border-border bg-background p-2.5">
                      <code className="flex-1 break-all font-mono text-sm tracking-wider text-foreground">{groupKey(step.setup.secret)}</code>
                      <Button type="button" size="sm" variant="ghost" className="h-7 px-2" onClick={() => copy(step.setup.secret, 'Key')}>
                        <Copy className="h-3.5 w-3.5" />
                      </Button>
                    </div>
                  </div>
                </details>
              </div>

              {/* Step 2 — confirm code */}
              <div className="rounded-xl border border-border bg-muted/30 p-4">
                <div className="mb-3 flex items-center gap-2.5">
                  <span className="flex h-5 w-5 items-center justify-center rounded-full bg-primary text-[11px] font-bold text-primary-foreground">2</span>
                  <span className="text-sm font-semibold text-foreground">Enter the 6-digit code</span>
                </div>
                <Input
                  value={code}
                  onChange={(e) => setCode(e.target.value.replace(/\D/g, ''))}
                  autoFocus
                  inputMode="numeric"
                  autoComplete="one-time-code"
                  className="h-12 text-center font-mono text-2xl tracking-[0.5em] placeholder:tracking-[0.5em] placeholder:text-muted-foreground/40"
                  maxLength={6}
                  placeholder="000000"
                />
                <div className="mt-2.5 flex items-start gap-1.5 text-[11px] text-muted-foreground">
                  <Clock className="mt-px h-3.5 w-3.5 shrink-0" />
                  <span>
                    Your phone&apos;s clock must match the server (it was{' '}
                    <span className="font-medium text-foreground">{new Date(step.setup.serverTime).toLocaleTimeString()}</span>
                    {' '}when this opened). A phone set to automatic time is fine.
                  </span>
                </div>
              </div>

              <DialogFooter className="gap-2 pt-3 sm:gap-2">
                <Button type="button" variant="outline" onClick={close}>Cancel</Button>
                <Button type="submit" disabled={enable.isPending || code.trim().length < 6}>
                  {enable.isPending && <Loader2 className="mr-1.5 h-3.5 w-3.5 animate-spin" />}
                  <ShieldCheck className="mr-1.5 h-4 w-4" /> Turn on
                </Button>
              </DialogFooter>
            </form>
          )}
        </DialogContent>
      </Dialog>

      {/* Recovery codes: shown once */}
      <Dialog open={step.kind === 'codes'} onOpenChange={(v) => !v && close()}>
        <DialogContent className="max-w-md">
          <DialogHeader>
            <DialogTitle>Save your recovery codes</DialogTitle>
            <DialogDescription>
              They open your account if you lose the phone. They are shown only now; each works once.
            </DialogDescription>
          </DialogHeader>
          {step.kind === 'codes' && (
            <>
              <div className="grid grid-cols-2 gap-2 p-4 rounded-lg border border-border bg-muted/40 font-mono text-sm">
                {step.codes.map((c) => <span key={c}>{c}</span>)}
              </div>
              <p className="text-xs text-muted-foreground">Write them down or print them, and keep them locked away, not on this PC.</p>
              <DialogFooter>
                <Button variant="outline" onClick={() => copy(step.codes.join('\n'), 'Codes')}>
                  <Copy className="w-3.5 h-3.5 mr-1.5" /> Copy
                </Button>
                <Button onClick={close}>I saved them</Button>
              </DialogFooter>
            </>
          )}
        </DialogContent>
      </Dialog>
    </section>
  );
}
