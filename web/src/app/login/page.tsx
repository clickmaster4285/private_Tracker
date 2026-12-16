'use client';

import { useState, useEffect, Suspense } from 'react';
import { useRouter, useSearchParams } from 'next/navigation';
import { motion } from 'framer-motion';
import { Eye, EyeOff, Shield, LogIn, Activity, Users, BarChart3, Lock, Zap, Globe, KeyRound, Copy, ArrowLeft } from 'lucide-react';
import { APP_NAME, APP_SHORT_NAME } from '@/config';
import { useAuth } from '@/lib/auth';
import { authApi, type AuthUser as ApiUser, type LoginChallenge } from '@/lib/api';
import { getLandingPath } from '@/components/layout/AppSidebar';
import { Input } from '@/components/ui/input';
import { Button } from '@/components/ui/button';
import { toast } from 'sonner';
import DownloadAppSection from '@/components/DownloadAppSection';

const floatingIcons = [
  { icon: Activity, x: '10%', y: '15%', delay: 0, size: 20 },
  { icon: Users, x: '80%', y: '20%', delay: 0.5, size: 24 },
  { icon: BarChart3, x: '15%', y: '75%', delay: 1, size: 22 },
  { icon: Lock, x: '75%', y: '80%', delay: 1.5, size: 18 },
  { icon: Zap, x: '85%', y: '50%', delay: 0.3, size: 20 },
  { icon: Globe, x: '25%', y: '45%', delay: 0.8, size: 16 },
];

const stats = [
  { label: 'Active Users', value: '10K+' },
  { label: 'Data Points', value: '50M+' },
  { label: 'Uptime', value: '99.9%' },
];

// Inner component that uses useSearchParams — wrapped in Suspense
function LoginForm() {
  const router = useRouter();
  const searchParams = useSearchParams();
  const { login, completeLogin, isAuthenticated, isLoading: authLoading, user } = useAuth();
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');
  const [showPassword, setShowPassword] = useState(false);
  const [error, setError] = useState('');
  const [isLoading, setIsLoading] = useState(false);
  // Second step: the password was right and a code from the authenticator app is needed.
  const [challenge, setChallenge] = useState<LoginChallenge | null>(null);
  const [code, setCode] = useState('');
  // After a set-up at sign-in the recovery codes are shown once, before the console opens.
  const [recovery, setRecovery] = useState<{ codes: string[]; user: ApiUser } | null>(null);

  const redirectTo = searchParams.get('redirect');
  // Set when this browser was logged out from elsewhere (see useSessionEvents).
  const ended = searchParams.get('ended');
  const endedMessage =
    ended === 'admin' ? 'An administrator logged you out. Sign in again to continue.'
    : ended === 'suspended' ? 'Your account was suspended. Contact your administrator.'
    : ended === 'deleted' ? 'Your account was removed. Contact your administrator.'
    : ended === 'logout' ? 'You logged out in another tab.'
    : ended === 'idle' ? 'For your security, you were signed out after a period of inactivity. Please sign in again to continue.'
    : ended === 'expired' ? 'For your security, your session reached its maximum length and was ended. Please sign in again to continue.'
    : ended === 'security' ? 'An administrator reset the second factor of your account. Sign in again.'
    : ended ? 'Your session ended. Sign in again to continue.'
    : '';

  // Signed in (now or already): go to the first page this user's role may open —
  // never a fixed /dashboard, which sent roles without Dashboard to /unauthorized.
  useEffect(() => {
    if (!authLoading && isAuthenticated && user) {
      router.replace(getLandingPath(user, redirectTo));
    }
  }, [authLoading, isAuthenticated, user, redirectTo, router]);

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setError('');
    setIsLoading(true);

    try {
      const result = await login(email, password);
      if (result.challenge) {
        setChallenge(result.challenge);
        setCode('');
        setPassword('');
      } else if (result.success) {
        toast.success('Welcome back!', {
          description: 'You have been logged in successfully.',
        });
        // The effect above navigates once the signed-in user (with permissions) is in state.
      } else {
        setError(result.error || 'Login failed');
        toast.error('Login failed', {
          description: result.error || 'Please check your credentials.',
        });
      }
    } catch (err) {
      setError('Connection error. Please ensure the server is running.');
      toast.error('Connection error', {
        description: 'Could not connect to the server. Is the backend running?',
      });
    } finally {
      setIsLoading(false);
    }
  };

  const backToPassword = () => {
    setChallenge(null);
    setCode('');
    setError('');
  };

  const handleCode = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!challenge) return;
    setError('');
    setIsLoading(true);
    try {
      const res = await authApi.loginVerify(challenge.challenge, code.trim());
      if (res.recoveryCodes && res.recoveryCodes.length > 0) {
        setRecovery({ codes: res.recoveryCodes, user: res.user });
        setChallenge(null);
      } else {
        if (res.usedRecovery) {
          toast.warning('A recovery code was used', { description: 'That code will not work again. Make new ones on My Profile if few are left.' });
        }
        completeLogin(res.user);
      }
    } catch (err) {
      const e2 = err as { message?: string; detail?: string; status?: number };
      setCode('');
      if (e2.detail === 'restart' || e2.status === 429 || e2.status === 403) {
        setChallenge(null); // the ticket is gone: start again with e-mail + password
      }
      setError(e2.message || 'Could not check the code. Is the server running?');
    } finally {
      setIsLoading(false);
    }
  };

  // Loading state while checking auth
  if (authLoading) {
    return (
      <div className="min-h-screen flex items-center justify-center bg-background">
        <div className="flex flex-col items-center gap-3">
          <motion.div
            animate={{ rotate: 360 }}
            transition={{ duration: 1, repeat: Infinity, ease: 'linear' }}
          >
            <Shield className="w-8 h-8 text-primary" />
          </motion.div>
          <p className="text-sm text-muted-foreground">Loading...</p>
        </div>
      </div>
    );
  }

  return (
    <div className="min-h-screen flex flex-col bg-background overflow-hidden">
      {/* Download Alpha AI Tracker — top strip */}
      <div className="fixed w-full z-20 px-4 pt-4 lg:px-8 lg:pt-6">
        <DownloadAppSection compact />
      </div>

      <div className="flex flex-1 overflow-y-auto">
      {/* Left panel - Hero */}
      <div className="hidden lg:flex lg:w-[48%] relative items-center justify-center">
        <div className="absolute inset-0" style={{
          background: 'linear-gradient(135deg, hsl(262 65% 12%) 0%, hsl(262 70% 22%) 30%, hsl(262 80% 38%) 60%, hsl(280 70% 45%) 100%)',
        }} />
        <div className="absolute inset-0 opacity-[0.07]" style={{
          backgroundImage: 'radial-gradient(circle at 25% 25%, white 1px, transparent 1px), radial-gradient(circle at 75% 75%, white 1px, transparent 1px)',
          backgroundSize: '50px 50px',
        }} />
        <motion.div animate={{ scale: [1, 1.2, 1], opacity: [0.15, 0.25, 0.15] }} transition={{ duration: 8, repeat: Infinity }} className="absolute w-[500px] h-[500px] rounded-full top-[-100px] left-[-150px]" style={{ background: 'radial-gradient(circle, hsl(262 80% 60% / 0.4), transparent 70%)' }} />
        <motion.div animate={{ scale: [1.2, 1, 1.2], opacity: [0.1, 0.2, 0.1] }} transition={{ duration: 10, repeat: Infinity }} className="absolute w-[400px] h-[400px] rounded-full bottom-[-50px] right-[-100px]" style={{ background: 'radial-gradient(circle, hsl(280 80% 55% / 0.3), transparent 70%)' }} />
        {floatingIcons.map((item, i) => {
          const Icon = item.icon;
          return (
            <motion.div
              key={i}
              className="absolute"
              style={{ left: item.x, top: item.y }}
              animate={{ y: [0, -15, 0], opacity: [0.2, 0.4, 0.2] }}
              transition={{ duration: 4 + i, repeat: Infinity, delay: item.delay }}
            >
              <div className="w-10 h-10 rounded-xl bg-white/[0.06] backdrop-blur-sm border border-white/10 flex items-center justify-center">
                <Icon className="text-white/40" style={{ width: item.size, height: item.size }} />
              </div>
            </motion.div>
          );
        })}
        <div className="absolute inset-0 flex items-center justify-center pointer-events-none">
          {[...Array(4)].map((_, i) => (
            <motion.div
              key={i}
              className="absolute rounded-full border border-white/[0.06]"
              style={{ width: `${280 + i * 140}px`, height: `${280 + i * 140}px` }}
              animate={{ rotate: i % 2 === 0 ? 360 : -360 }}
              transition={{ duration: 60 + i * 20, repeat: Infinity, ease: 'linear' }}
            />
          ))}
        </div>
        <motion.div initial={{ opacity: 0, y: 30 }} animate={{ opacity: 1, y: 0 }} transition={{ duration: 1, ease: 'easeOut' }} className="relative z-10 text-center px-12 max-w-lg">
          <motion.div
            initial={{ scale: 0 }}
            animate={{ scale: 1 }}
            transition={{ type: 'spring', stiffness: 200, delay: 0.3 }}
            className="mx-auto mb-10"
          >
            <div className="w-24 h-24 rounded-3xl bg-white flex items-center justify-center mx-auto border border-white/20 shadow-[0_0_60px_rgba(139,92,246,0.3)]">
              <img src="/app-logo.png" alt="Alpha AI Tracking logo" className="app-logo w-12 h-12" />
            </div>
          </motion.div>
          <motion.h1 initial={{ opacity: 0, y: 10 }} animate={{ opacity: 1, y: 0 }} transition={{ delay: 0.5 }} className="text-5xl font-display font-extrabold text-white mb-3 tracking-tight">
            {APP_SHORT_NAME.split(' ').map((word,i) => (
              <span key={i} className={i === 1 ? 'text-transparent bg-clip-text' : ''} style={i === 1 ? { backgroundImage: 'linear-gradient(135deg, hsl(262 90% 75%), hsl(280 90% 80%))' } : undefined}>{word}{i < APP_SHORT_NAME.split(' ').length-1 ? ' ' : ''}</span>
            ))}
          </motion.h1>
          <motion.h2 initial={{ opacity: 0, y: 10 }} animate={{ opacity: 1, y: 0 }} transition={{ delay: 0.6 }} className="text-lg font-display font-medium text-white/60 mb-8">Monitoring & Productivity System</motion.h2>
          <motion.p initial={{ opacity: 0 }} animate={{ opacity: 1 }} transition={{ delay: 0.8 }} className="text-white/40 text-sm max-w-sm mx-auto leading-relaxed mb-12">Real-time workforce analytics, AI-driven productivity insights, and comprehensive monitoring — built for modern enterprises.</motion.p>
          <motion.div initial={{ opacity: 0, y: 20 }} animate={{ opacity: 1, y: 0 }} transition={{ delay: 1 }} className="flex items-center justify-center gap-8">
            {stats.map((s, i) => (
              <div key={i} className="text-center">
                <p className="text-2xl font-display font-bold text-white">{s.value}</p>
                <p className="text-[11px] text-white/40 mt-1">{s.label}</p>
              </div>
            ))}
          </motion.div>
        </motion.div>
        <div className="absolute bottom-0 left-0 right-0 h-1" style={{ background: 'linear-gradient(90deg, transparent, hsl(262 80% 60%), hsl(280 80% 60%), transparent)' }} />
      </div>

      {/* Right panel - Login form */}
      <div className="flex-1 flex items-center justify-center p-6 lg:p-16 relative">
        <div className="absolute inset-0 opacity-[0.02]" style={{
          backgroundImage: 'radial-gradient(circle, hsl(262 80% 50%) 1px, transparent 1px)',
          backgroundSize: '30px 30px',
        }} />
        <motion.div initial={{ opacity: 0, x: 30 }} animate={{ opacity: 1, x: 0 }} transition={{ duration: 0.7, delay: 0.2 }} className="w-full max-w-[420px] relative z-10">
          <div className="lg:hidden flex items-center gap-3 mb-10">
            <motion.div initial={{ scale: 0 }} animate={{ scale: 1 }} transition={{ type: 'spring' }} className="w-12 h-12 rounded-2xl flex items-center justify-center shadow-lg bg-white" style={{ boxShadow: '0 8px 30px hsl(262 80% 50% / 0.3)' }}>
              <img src="/app-logo.png" alt="Alpha AI Tracking logo" className="app-logo w-6 h-6" />
            </motion.div>
            <div>
              <p className="font-display font-extrabold text-lg text-foreground">{APP_NAME}</p>
              <p className="text-xs text-muted-foreground">Tracking, Monitoring & Productivity</p>
            </div>
          </div>
          <div className="mb-8">
            <h2 className="text-3xl font-display font-extrabold text-foreground mb-2">
              {recovery ? 'Save your recovery codes' : challenge?.twoFactor === 'setup' ? 'Set up your second factor' : challenge ? 'Enter your code' : 'Welcome back'}
            </h2>
            <p className="text-muted-foreground text-sm">
              {recovery ? 'These open your account if you lose the phone. They are shown only now.'
                : challenge?.twoFactor === 'setup' ? 'Every console account needs an authenticator app. It takes a minute and works without internet.'
                : challenge ? 'Open the authenticator app on your phone and type the 6-digit code for this console.'
                : 'Sign in with your company admin credentials'}
            </p>
          </div>
          {endedMessage && !error && (
            <div className="mb-5 p-4 rounded-xl bg-amber-500/10 border border-amber-500/30 text-amber-700 dark:text-amber-400 text-sm">
              {endedMessage}
            </div>
          )}
          {error && (
            <motion.div initial={{ opacity: 0, y: -10, scale: 0.95 }} animate={{ opacity: 1, y: 0, scale: 1 }} className="mb-5 p-4 rounded-xl bg-destructive/10 border border-destructive/20 text-destructive text-sm flex items-center gap-2">
              <span className="text-lg">⚠️</span> {error}
            </motion.div>
          )}
          {recovery && (
            <div className="space-y-5">
              <div className="grid grid-cols-2 gap-2 p-4 rounded-xl border border-border bg-muted/40 font-mono text-sm text-foreground">
                {recovery.codes.map((c) => <span key={c}>{c}</span>)}
              </div>
              <p className="text-xs text-muted-foreground">
                Write them down or print them and keep them locked away — not on this PC. Each code works once, in place of the
                6-digit code.
              </p>
              <div className="flex gap-2">
                <Button type="button" variant="outline" className="flex-1" onClick={() => {
                  navigator.clipboard?.writeText(recovery.codes.join('\n')).then(() => toast.success('Copied'), () => toast.error('Could not copy — write them down'));
                }}>
                  <Copy className="w-4 h-4 mr-2" /> Copy
                </Button>
                <Button type="button" className="flex-1 gradient-primary text-primary-foreground" onClick={() => completeLogin(recovery.user)}>
                  I saved them — continue
                </Button>
              </div>
            </div>
          )}
          {challenge && !recovery && (
            <form onSubmit={handleCode} className="space-y-5">
              {challenge.twoFactor === 'setup' && challenge.setup && (
                <div className="p-4 rounded-xl border border-border bg-muted/40 text-sm space-y-3">
                  <ol className="list-decimal pl-5 space-y-1.5 text-foreground">
                    <li>On your phone open Google Authenticator or Microsoft Authenticator (any authenticator app works).</li>
                    <li>Add an account and choose <b>Enter a setup key</b>.</li>
                    <li>Account name: your e-mail. Key (time based):</li>
                  </ol>
                  <div className="flex items-center gap-2">
                    <code className="flex-1 font-mono text-base tracking-wider break-all text-foreground">
                      {challenge.setup.secret.replace(/(.{4})/g, '$1 ').trim()}
                    </code>
                    <Button type="button" variant="outline" size="sm" onClick={() => {
                      navigator.clipboard?.writeText(challenge.setup!.secret).then(() => toast.success('Key copied'), () => toast.error('Could not copy — type it'));
                    }}>
                      <Copy className="w-4 h-4" />
                    </Button>
                  </div>
                  <p className="text-xs text-muted-foreground">
                    The phone&apos;s clock must agree with the server&apos;s (server time now:{' '}
                    {new Date(challenge.setup.serverTime).toLocaleTimeString()}). A phone on automatic time is fine.
                  </p>
                </div>
              )}
              <div>
                <label className="block text-sm font-medium text-foreground mb-1.5">
                  {challenge.twoFactor === 'setup' ? 'Code the app shows now' : '6-digit code'}
                </label>
                <Input value={code} onChange={e => setCode(e.target.value)} autoFocus autoComplete="one-time-code" inputMode={challenge.twoFactor === 'setup' ? 'numeric' : 'text'}
                  placeholder={challenge.twoFactor === 'setup' ? '123456' : '123456  or a recovery code'} required maxLength={16}
                  className="w-full text-lg tracking-widest font-mono" />
                {challenge.twoFactor === 'code' && (
                  <p className="text-xs text-muted-foreground mt-1.5">Lost the phone? Type one of your recovery codes instead, or ask the company administrator to reset your second factor.</p>
                )}
              </div>
              <Button type="submit" disabled={isLoading || code.trim().length < 6} className="w-full gradient-primary text-primary-foreground py-6 rounded-xl text-sm font-semibold hover:opacity-90 transition-all duration-200 shadow-lg shadow-primary/25">
                {isLoading ? (
                  <motion.div animate={{ rotate: 360 }} transition={{ duration: 1, repeat: Infinity, ease: 'linear' }}>
                    <Shield className="w-5 h-5" />
                  </motion.div>
                ) : (
                  <><KeyRound className="w-5 h-5 mr-2" /> {challenge.twoFactor === 'setup' ? 'Finish set-up and sign in' : 'Sign In'}</>
                )}
              </Button>
              <button type="button" onClick={backToPassword} className="w-full text-xs text-muted-foreground hover:text-foreground inline-flex items-center justify-center gap-1">
                <ArrowLeft className="w-3 h-3" /> Back to e-mail and password
              </button>
            </form>
          )}
          {!challenge && !recovery && (
          <form onSubmit={handleSubmit} className="space-y-5">
            <div>
              <label className="block text-sm font-medium text-foreground mb-1.5">Email</label>
              <Input type="email" value={email} onChange={e => setEmail(e.target.value)} placeholder="admin@alphai.com" required className="w-full" />
            </div>
            <div>
              <label className="block text-sm font-medium text-foreground mb-1.5">Password</label>
              <div className="relative">
                <Input type={showPassword ? 'text' : 'password'} value={password} onChange={e => setPassword(e.target.value)} placeholder="Enter your password" required className="w-full pr-10" />
                <button type="button" onClick={() => setShowPassword(!showPassword)} className="absolute right-3 top-1/2 -translate-y-1/2 text-muted-foreground hover:text-foreground transition-colors">
                  {showPassword ? <EyeOff className="w-4 h-4" /> : <Eye className="w-4 h-4" />}
                </button>
              </div>
            </div>
            <Button type="submit" disabled={isLoading} className="w-full gradient-primary text-primary-foreground py-6 rounded-xl text-sm font-semibold hover:opacity-90 transition-all duration-200 shadow-lg shadow-primary/25">
              {isLoading ? (
                <motion.div animate={{ rotate: 360 }} transition={{ duration: 1, repeat: Infinity, ease: 'linear' }}>
                  <Shield className="w-5 h-5" />
                </motion.div>
              ) : (
                <><LogIn className="w-5 h-5 mr-2" /> Sign In</>
              )}
            </Button>
          </form>
          )}
          <p className="mt-8 text-center text-xs text-muted-foreground">&copy; {new Date().getFullYear()} {APP_NAME}. All rights reserved.</p>
        </motion.div>
      </div>
      </div>
    </div>
  );
}

// Main export — wraps the form in Suspense per Next.js 15 requirement
export default function LoginPage() {
  return (
    <Suspense fallback={
      <div className="min-h-screen flex items-center justify-center bg-background">
        <div className="flex flex-col items-center gap-3">
          <motion.div animate={{ rotate: 360 }} transition={{ duration: 1, repeat: Infinity, ease: 'linear' }}>
            <Shield className="w-8 h-8 text-primary" />
          </motion.div>
          <p className="text-sm text-muted-foreground">Loading...</p>
        </div>
      </div>
    }>
      <LoginForm />
    </Suspense>
  );
}
