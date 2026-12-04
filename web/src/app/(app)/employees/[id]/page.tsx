'use client';

import { useMemo, useState } from 'react';
import Link from 'next/link';
import { useParams } from 'next/navigation';
import { motion } from 'framer-motion';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { toast } from 'sonner';
import {
  Activity,
  Camera,
  BadgeCheck,
  Building2,
  CalendarClock,
  Check,
  CheckCircle2,
  ChevronLeft,
  ChevronRight,
  Clock,
  Copy,
  Fingerprint,
  Globe,
  KeyRound,
  Laptop,
  Loader2,
  Mail,
  Monitor,
  Pencil,
  RefreshCw,
  Route,
  ScanFace,
  ShieldCheck,
  Timer,
  Trash2,
  User,
  XCircle,
} from 'lucide-react';
import { Button } from '@/components/ui/button';
import { Tabs, TabsContent, TabsList, TabsTrigger } from '@/components/ui/tabs';
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/components/ui/dialog';
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/components/ui/select';
import {
  employeesApi,
  faceVerifyApi,
  machinesApi,
  ruleSetsApi,
  type Employee,
  type FaceEmbeddingView,
  type FaceEmbeddingsSummary,
  type FaceEnrollmentJob,
  type FaceEnrollmentSample,
  type FaceVerifyEvent,
} from '@/lib/api';
import { formatDateTime, formatRelative } from '@/lib/format';
import { EnrollFaceDialog } from '@/components/employees/EnrollFaceDialog';

// ─── vocabulary ───────────────────────────────────────────────────────────────

/** Pose ids (same catalogue as the PC's face lock) → readable names. */
const POSES: [string, string][] = [
  ['front', 'Front'],
  ['left_slight', 'Slightly left'],
  ['left', 'Turned left'],
  ['right_slight', 'Slightly right'],
  ['right', 'Turned right'],
  ['up', 'Looking up'],
  ['down', 'Looking down'],
  ['front_return', 'Front (second)'],
];
const poseName = (id?: string) => POSES.find(([k]) => k === id)?.[1] ?? (id || '—');

const TRIGGERS: Record<string, string> = {
  away: 'Face presence lock',
  unlock: 'Unlock after Win+L',
  update: 'After an update',
  login: 'Sign-in',
  boot: 'PC start',
};

const DETAILS: Record<string, string> = {
  verified: 'Recognised',
  failed: 'Face did not match',
  no_face: 'No face in view',
  too_close: 'Too close to the camera',
  too_far: 'Too far from the camera',
  multiple_faces: 'Several faces',
  low_quality: 'Poor picture',
  pad_static: 'No head movement',
  spacing: 'Holding still',
};

// ─── design primitives ────────────────────────────────────────────────────────

type Tone = 'success' | 'warning' | 'danger' | 'primary' | 'muted' | 'info';

const TONES: Record<Tone, string> = {
  success: 'bg-success/10 text-success ring-success/20',
  warning: 'bg-warning/10 text-warning ring-warning/25',
  danger: 'bg-destructive/10 text-destructive ring-destructive/20',
  primary: 'bg-primary/10 text-primary ring-primary/20',
  info: 'bg-info/10 text-info ring-info/20',
  muted: 'bg-muted text-muted-foreground ring-border',
};

function Pill({ tone = 'muted', icon, children }: { tone?: Tone; icon?: React.ReactNode; children: React.ReactNode }) {
  return (
    <span className={`inline-flex items-center gap-1.5 rounded-full px-2.5 py-0.5 text-xs font-medium ring-1 ring-inset ${TONES[tone]}`}>
      {icon}
      {children}
    </span>
  );
}

function Dot({ tone }: { tone: Tone }) {
  const c = { success: 'bg-success', warning: 'bg-warning', danger: 'bg-destructive', primary: 'bg-primary', info: 'bg-info', muted: 'bg-muted-foreground/40' }[tone];
  return <span className={`inline-block h-2 w-2 shrink-0 rounded-full ${c}`} />;
}

function Panel({
  title,
  subtitle,
  icon,
  action,
  children,
  className = '',
  flush = false,
}: {
  title: string;
  subtitle?: string;
  icon?: React.ReactNode;
  action?: React.ReactNode;
  children: React.ReactNode;
  className?: string;
  flush?: boolean;
}) {
  return (
    <section className={`overflow-hidden rounded-xl border border-border bg-card shadow-card ${className}`}>
      <header className="flex items-center justify-between gap-3 border-b border-border px-5 py-3.5">
        <div className="flex min-w-0 items-center gap-3">
          {icon && <div className="rounded-lg bg-accent p-2 text-accent-foreground">{icon}</div>}
          <div className="min-w-0">
            <h3 className="truncate font-display text-sm font-semibold text-foreground">{title}</h3>
            {subtitle && <p className="truncate text-xs text-muted-foreground">{subtitle}</p>}
          </div>
        </div>
        {action}
      </header>
      <div className={flush ? '' : 'p-5'}>{children}</div>
    </section>
  );
}

function Kpi({
  icon: Icon,
  label,
  value,
  sub,
  tone = 'primary',
  delay = 0,
}: {
  icon: React.ElementType;
  label: string;
  value: React.ReactNode;
  sub?: React.ReactNode;
  tone?: Tone;
  delay?: number;
}) {
  return (
    <motion.div
      initial={{ opacity: 0, y: 10 }}
      animate={{ opacity: 1, y: 0 }}
      transition={{ delay, duration: 0.35 }}
      className="rounded-xl border border-border bg-card p-4 shadow-card transition-shadow hover:shadow-card-hover"
    >
      <div className="flex items-start justify-between gap-2">
        <p className="text-xs font-medium uppercase tracking-wide text-muted-foreground">{label}</p>
        <div className={`rounded-lg p-1.5 ring-1 ring-inset ${TONES[tone]}`}>
          <Icon className="h-4 w-4" />
        </div>
      </div>
      <p className="mt-2 font-display text-2xl font-bold tabular-nums text-foreground">{value}</p>
      {sub && <div className="mt-1 text-xs text-muted-foreground">{sub}</div>}
    </motion.div>
  );
}

function InfoItem({ icon: Icon, label, children }: { icon: React.ElementType; label: string; children: React.ReactNode }) {
  return (
    <div className="flex items-start gap-3 rounded-lg p-2.5 transition-colors hover:bg-muted/40">
      <div className="mt-0.5 rounded-md bg-muted p-1.5 text-muted-foreground">
        <Icon className="h-3.5 w-3.5" />
      </div>
      <div className="min-w-0">
        <p className="text-xs text-muted-foreground">{label}</p>
        <div className="mt-0.5 break-words text-sm font-medium text-foreground">{children}</div>
      </div>
    </div>
  );
}

function Bar({ value, tone = 'primary' }: { value: number; tone?: Tone }) {
  const c = { success: 'bg-success', warning: 'bg-warning', danger: 'bg-destructive', primary: 'bg-primary', info: 'bg-info', muted: 'bg-muted-foreground/40' }[tone];
  return (
    <div className="h-1.5 w-full overflow-hidden rounded-full bg-muted">
      <div className={`h-full rounded-full ${c} transition-all`} style={{ width: `${Math.min(100, Math.max(0, value * 100))}%` }} />
    </div>
  );
}

function Empty({ icon: Icon, title, text }: { icon: React.ElementType; title: string; text: string }) {
  return (
    <div className="flex flex-col items-center justify-center py-10 text-center">
      <div className="mb-3 rounded-full bg-muted p-3 text-muted-foreground">
        <Icon className="h-5 w-5" />
      </div>
      <p className="text-sm font-medium text-foreground">{title}</p>
      <p className="mt-1 max-w-sm text-xs text-muted-foreground">{text}</p>
    </div>
  );
}

function Spinner() {
  return (
    <div className="flex items-center justify-center py-10">
      <Loader2 className="h-6 w-6 animate-spin text-primary" />
    </div>
  );
}

const simTone = (v: number): Tone => (v >= 0.6 ? 'success' : v >= 0.45 ? 'warning' : 'danger');
const qualityTone = (q: number): Tone => (q >= 0.6 ? 'success' : q >= 0.35 ? 'warning' : 'danger');

function consistency(e: FaceEmbeddingsSummary): { tone: Tone; title: string; text: string } {
  if (e.count < 2) return { tone: 'warning', title: 'Only one face print', text: 'Enrol a few more photos for reliable recognition.' };
  if (e.minSimilarity < 0.4)
    return { tone: 'danger', title: 'A photo does not match', text: 'At least one photo looks like a different person or is a bad picture. Delete it, or re-enrol in CIIS.' };
  if (e.meanSimilarity < 0.55)
    return { tone: 'warning', title: 'Photos vary a lot', text: 'Light, angle or glasses differ. Recognition works but may need a few tries.' };
  return { tone: 'success', title: 'Photos are consistent', text: 'Recognition should be quick and reliable.' };
}

// ─── page ─────────────────────────────────────────────────────────────────────

export default function EmployeeDetailPage() {
  const { id } = useParams<{ id: string }>();
  const empQ = useQuery({ queryKey: ['employee', id], queryFn: () => employeesApi.get(id) });
  const emp = empQ.data;

  if (empQ.isLoading) return <Spinner />;
  if (!emp) {
    return (
      <div className="space-y-4">
        <Breadcrumb name="Not found" />
        <Panel title="Employee not found">
          <p className="text-sm text-muted-foreground">This employee does not exist or was deleted.</p>
        </Panel>
      </div>
    );
  }
  return <EmployeeView emp={emp} />;
}

function Breadcrumb({ name }: { name: string }) {
  return (
    <nav className="flex items-center gap-1.5 text-sm text-muted-foreground">
      <Link href="/employees" className="inline-flex items-center gap-1 hover:text-foreground">
        <ChevronLeft className="h-4 w-4" /> Employees
      </Link>
      <span>/</span>
      <span className="truncate font-medium text-foreground">{name}</span>
    </nav>
  );
}

function EmployeeView({ emp }: { emp: Employee }) {
  // Shared queries (the tabs reuse the same cache keys).
  const detailQ = useQuery({ queryKey: ['employee-detail', emp.id], queryFn: () => employeesApi.detail(emp.id) });
  const embQ = useQuery({ queryKey: ['face-embeddings', emp.id], queryFn: () => employeesApi.getFaceEmbeddings(emp.id) });
  const machinesQ = useQuery({ queryKey: ['machines'], queryFn: () => machinesApi.list() });
  const verifiedQ = useQuery({
    queryKey: ['face-verify-count', emp.employeeId, 'verified'],
    queryFn: () => faceVerifyApi.list({ employeeId: emp.employeeId, result: 'verified', perPage: 1 }),
  });
  const allChecksQ = useQuery({
    queryKey: ['face-verify-count', emp.employeeId, 'all'],
    queryFn: () => faceVerifyApi.list({ employeeId: emp.employeeId, perPage: 1 }),
  });

  const pcs = (machinesQ.data?.machines ?? []).filter((m) => m.assignments.some((a) => a.employeeId === emp.employeeId));
  const e = embQ.data;
  const c = e && e.count > 0 ? consistency(e) : null;
  const lastActivity = detailQ.data?.stats?.lastActivityAt;

  return (
    <div className="space-y-6 animate-fade-in">
      <Breadcrumb name={emp.name} />
      <Hero emp={emp} />

      <div className="grid grid-cols-2 gap-4 lg:grid-cols-4">
        <Kpi
          icon={Fingerprint}
          label="Face prints"
          value={e ? e.count : '—'}
          sub={c ? <span className={c.tone === 'success' ? 'text-success' : c.tone === 'danger' ? 'text-destructive' : 'text-warning'}>{c.title}</span> : 'No face enrolled'}
          tone={c?.tone ?? 'muted'}
        />
        <Kpi
          icon={ScanFace}
          label="Recognised by face"
          value={(verifiedQ.data?.total ?? 0).toLocaleString()}
          sub={`of ${(allChecksQ.data?.total ?? 0).toLocaleString()} camera checks`}
          tone="success"
          delay={0.05}
        />
        <Kpi
          icon={Monitor}
          label="Assigned PCs"
          value={pcs.length}
          sub={pcs.length ? `${pcs.filter((m) => m.online).length} online now` : 'Not assigned'}
          tone="info"
          delay={0.1}
        />
        <Kpi
          icon={Activity}
          label="Last activity"
          value={lastActivity ? formatRelative(lastActivity) : '—'}
          sub={lastActivity ? formatDateTime(lastActivity) : 'No activity yet'}
          tone="primary"
          delay={0.15}
        />
      </div>

      <Tabs defaultValue="overview" className="space-y-5">
        <TabsList className="h-auto w-full justify-start gap-1 rounded-none border-b border-border bg-transparent p-0">
          {[
            ['overview', 'Overview', User],
            ['face', 'Face & embeddings', Fingerprint],
            ['verify', 'Face verification', ScanFace],
            ['devices', 'PCs & devices', Laptop],
          ].map(([v, label, Icon]) => {
            const I = Icon as React.ElementType;
            return (
              <TabsTrigger
                key={v as string}
                value={v as string}
                className="relative gap-2 rounded-none border-b-2 border-transparent bg-transparent px-4 pb-3 pt-2 text-sm font-medium text-muted-foreground shadow-none transition-colors hover:text-foreground data-[state=active]:border-primary data-[state=active]:bg-transparent data-[state=active]:text-foreground data-[state=active]:shadow-none"
              >
                <I className="h-4 w-4" />
                {label as string}
              </TabsTrigger>
            );
          })}
        </TabsList>
        <TabsContent value="overview" className="mt-0">
          <OverviewTab emp={emp} />
        </TabsContent>
        <TabsContent value="face" className="mt-0">
          <FaceTab emp={emp} />
        </TabsContent>
        <TabsContent value="verify" className="mt-0">
          <VerifyTab emp={emp} />
        </TabsContent>
        <TabsContent value="devices" className="mt-0">
          <DevicesTab emp={emp} />
        </TabsContent>
      </Tabs>
    </div>
  );
}

function Hero({ emp }: { emp: Employee }) {
  const [copied, setCopied] = useState(false);
  const initials =
    emp.avatar ||
    emp.name
      .split(/\s+/)
      .filter(Boolean)
      .slice(0, 2)
      .map((p) => p[0]?.toUpperCase())
      .join('');

  return (
    <motion.section
      initial={{ opacity: 0, y: 8 }}
      animate={{ opacity: 1, y: 0 }}
      transition={{ duration: 0.35 }}
      className="overflow-hidden rounded-xl border border-border bg-card shadow-card"
    >
      <div className="h-24" style={{ background: 'var(--gradient-primary)' }} />
      <div className="flex flex-col gap-4 px-6 pb-5 sm:flex-row sm:items-end sm:justify-between">
        <div className="-mt-10 flex items-end gap-4">
          <div className="relative">
            <div
              className="flex h-20 w-20 items-center justify-center rounded-2xl font-display text-2xl font-bold text-white shadow-card-hover ring-4 ring-card"
              style={{ backgroundColor: emp.avatarColor || 'hsl(var(--primary))' }}
            >
              {initials || <User className="h-8 w-8" />}
            </div>
            <span
              className={`absolute -bottom-1 -right-1 h-5 w-5 rounded-full ring-4 ring-card ${emp.isOnline ? 'bg-success' : 'bg-muted-foreground/40'}`}
              title={emp.isOnline ? 'Online' : 'Offline'}
            />
          </div>
          <div className="min-w-0 pb-1">
            <h1 className="truncate font-display text-2xl font-bold text-foreground">{emp.name}</h1>
            <div className="mt-1 flex flex-wrap items-center gap-x-4 gap-y-1 text-sm text-muted-foreground">
              <button
                type="button"
                onClick={() => {
                  navigator.clipboard?.writeText(emp.employeeId);
                  setCopied(true);
                  setTimeout(() => setCopied(false), 1500);
                }}
                className="inline-flex items-center gap-1.5 rounded-md bg-muted px-2 py-0.5 font-mono text-xs text-foreground hover:bg-muted/70"
                title="Copy employee ID"
              >
                {emp.employeeId}
                {copied ? <Check className="h-3 w-3 text-success" /> : <Copy className="h-3 w-3" />}
              </button>
              {emp.department && (
                <span className="inline-flex items-center gap-1.5">
                  <Building2 className="h-3.5 w-3.5" /> {emp.department}
                </span>
              )}
              {emp.shift && (
                <span className="inline-flex items-center gap-1.5">
                  <Clock className="h-3.5 w-3.5" /> {emp.shift}
                </span>
              )}
              {emp.email && (
                <span className="inline-flex items-center gap-1.5">
                  <Mail className="h-3.5 w-3.5" /> {emp.email}
                </span>
              )}
            </div>
          </div>
        </div>
        <div className="flex flex-col items-start gap-3 sm:items-end">
          <div className="flex flex-wrap gap-2">
            <Pill tone={emp.isOnline ? 'success' : 'muted'} icon={<Dot tone={emp.isOnline ? 'success' : 'muted'} />}>
              {emp.isOnline ? 'Online' : 'Offline'}
            </Pill>
            <Pill tone={emp.trackingStatus === 'tracked' ? 'primary' : 'muted'} icon={<Activity className="h-3 w-3" />}>
              {emp.trackingStatus === 'tracked' ? 'Tracked' : 'Not tracked'}
            </Pill>
            <Pill tone={emp.faceEnrolled ? 'success' : 'danger'} icon={<ScanFace className="h-3 w-3" />}>
              {emp.faceEnrolled ? 'Face enrolled' : 'No face'}
            </Pill>
            {emp.source === 'ciis' && (
              <Pill tone="info" icon={<BadgeCheck className="h-3 w-3" />}>
                CIIS
              </Pill>
            )}
          </div>
          <div className="flex gap-2">
            <Button asChild variant="outline" size="sm">
              <Link href={`/employee-journey/timeline?employeeId=${emp.id}`}>
                <Route className="mr-1.5 h-4 w-4" /> Journey
              </Link>
            </Button>
            <Button asChild variant="outline" size="sm">
              <Link href={`/device-specs/software?employeeId=${emp.id}`}>
                <Monitor className="mr-1.5 h-4 w-4" /> Software
              </Link>
            </Button>
          </div>
        </div>
      </div>
    </motion.section>
  );
}

// ─── Overview ─────────────────────────────────────────────────────────────────

function OverviewTab({ emp }: { emp: Employee }) {
  const detailQ = useQuery({ queryKey: ['employee-detail', emp.id], queryFn: () => employeesApi.detail(emp.id) });
  const rsQ = useQuery({
    queryKey: ['employee-rule-set', emp.employeeId],
    queryFn: async () => {
      const [a, l] = await Promise.all([ruleSetsApi.assignments(), ruleSetsApi.list()]);
      const rid = a.employees.find((x) => x.employeeId === emp.employeeId)?.ruleSetId ?? null;
      return rid == null ? null : l.ruleSets.find((r) => r.id === rid)?.name ?? `#${rid}`;
    },
  });
  const stats = detailQ.data?.stats;

  return (
    <div className="grid gap-5 lg:grid-cols-3">
      <Panel title="Profile" subtitle="Who this employee is" icon={<User className="h-4 w-4" />} className="lg:col-span-2">
        <div className="grid gap-1 sm:grid-cols-2">
          <InfoItem icon={User} label="Full name">{emp.name}</InfoItem>
          <InfoItem icon={KeyRound} label="Employee ID"><span className="font-mono">{emp.employeeId}</span></InfoItem>
          <InfoItem icon={Mail} label="Email">{emp.email || <span className="text-muted-foreground">—</span>}</InfoItem>
          <InfoItem icon={Building2} label="Department">{emp.department || <span className="text-muted-foreground">—</span>}</InfoItem>
          <InfoItem icon={Clock} label="Shift">{emp.shift || <span className="text-muted-foreground">No shift</span>}</InfoItem>
          <InfoItem icon={Globe} label="Source">
            {emp.source === 'ciis' ? 'CIIS — name, email and department are managed in CIIS' : 'Created in Alpha'}
          </InfoItem>
          <InfoItem icon={CalendarClock} label="Created">{formatDateTime(emp.createdAt)}</InfoItem>
          <InfoItem icon={CalendarClock} label="Last changed">{formatDateTime(emp.updatedAt)}</InfoItem>
        </div>
      </Panel>

      <div className="space-y-5">
        <Panel title="Tracking & security" icon={<ShieldCheck className="h-4 w-4" />}>
          <ul className="space-y-3 text-sm">
            {[
              ['Tracking', emp.trackingEnabled ? 'Enabled' : 'Disabled', emp.trackingEnabled ? 'success' : 'muted'],
              ['Status', emp.trackingStatus === 'tracked' ? 'Tracked' : 'Not tracked', emp.trackingStatus === 'tracked' ? 'success' : 'muted'],
              ['Online', emp.isOnline ? 'Yes' : 'No', emp.isOnline ? 'success' : 'muted'],
              ['Face', emp.faceEnrolled ? 'Enrolled' : 'Not enrolled', emp.faceEnrolled ? 'success' : 'danger'],
              ['Web login', emp.hasUserLogin ? 'Has an account' : 'None', emp.hasUserLogin ? 'success' : 'muted'],
            ].map(([k, v, t]) => (
              <li key={k} className="flex items-center justify-between gap-3">
                <span className="text-muted-foreground">{k}</span>
                <span className="inline-flex items-center gap-2 font-medium text-foreground">
                  <Dot tone={t as Tone} /> {v}
                </span>
              </li>
            ))}
            <li className="flex items-center justify-between gap-3">
              <span className="text-muted-foreground">DLP rule set</span>
              <span className="truncate font-medium text-foreground">
                {rsQ.isLoading ? '…' : rsQ.data ?? <span className="font-normal text-muted-foreground">PC default</span>}
              </span>
            </li>
            <li className="flex items-center justify-between gap-3">
              <span className="text-muted-foreground">Alpha version</span>
              <span className="font-mono text-xs font-medium text-foreground">{emp.clientVersion || '—'}</span>
            </li>
          </ul>
        </Panel>

        <Panel title="Activity" icon={<Activity className="h-4 w-4" />}>
          {detailQ.isLoading ? (
            <Spinner />
          ) : (
            <div className="grid grid-cols-3 gap-3 text-center">
              {[
                ['Sessions', stats?.totalSessions ?? 0],
                ['Open now', stats?.openSessions ?? 0],
                ['Items', stats?.totalItems ?? 0],
              ].map(([k, v]) => (
                <div key={k as string} className="rounded-lg bg-muted/50 p-3">
                  <p className="font-display text-lg font-bold tabular-nums text-foreground">{(v as number).toLocaleString()}</p>
                  <p className="text-xs text-muted-foreground">{k}</p>
                </div>
              ))}
            </div>
          )}
        </Panel>
      </div>
    </div>
  );
}

// ─── Enrolment images (worker check + face prints) ───────────────────────────

/** Per-image state from the face worker → badge. */
function sampleState(x: FaceEnrollmentSample): { tone: Tone; label: string } {
  switch (x.processStatus) {
    case 'embedded':
      return { tone: 'success', label: 'Face print made' };
    case 'validated':
      return { tone: 'info', label: 'Face OK — print pending' };
    case 'processing':
      return { tone: 'primary', label: 'Checking…' };
    case 'rejected':
      return {
        tone: 'danger',
        label:
          x.rejectReason === 'no_face' ? 'Rejected: no face'
          : x.rejectReason === 'multiple_faces' ? 'Rejected: more than one face'
          : x.rejectReason === 'pose_too_extreme' ? 'Rejected: angle too extreme'
          : `Rejected${x.rejectReason ? `: ${x.rejectReason.replace(/_/g, ' ')}` : ''}`,
      };
    default:
      return { tone: 'warning', label: 'Waiting for check' };
  }
}

/**
 * The latest enrolment job: each image's check result, whether the face worker is running,
 * and "Validate & embed now" (re-check every image and rebuild the face prints). Images taken
 * while the worker was stopped stay "Waiting for check" until it runs again.
 */
type ResumeJob = { job: FaceEnrollmentJob; samples: FaceEnrollmentSample[] };

function EnrollmentImagesPanel({ emp, onRetake }: { emp: Employee; onRetake: (resume: ResumeJob | null) => void }) {
  const qc = useQueryClient();
  const samplesQ = useQuery({
    queryKey: ['face-samples', emp.id],
    queryFn: () => employeesApi.getFaceProfileSamples(emp.id).catch(() => null),
    // Live while the worker is (supposed to be) busy with this job.
    refetchInterval: (q) => {
      const st = q.state.data?.job?.status;
      return st === 'pending' || st === 'processing' ? 3000 : false;
    },
  });
  const workerQ = useQuery({
    queryKey: ['face-worker-status'],
    queryFn: () => employeesApi.faceWorkerStatus(),
    refetchInterval: 15_000,
  });
  const job = samplesQ.data?.job;
  const samples = samplesQ.data?.samples ?? [];
  const worker = workerQ.data;

  const refreshAll = () => {
    qc.invalidateQueries({ queryKey: ['face-samples', emp.id] });
    qc.invalidateQueries({ queryKey: ['face-profile', emp.id] });
    qc.invalidateQueries({ queryKey: ['face-embeddings', emp.id] });
    qc.invalidateQueries({ queryKey: ['face-worker-status'] });
  };

  const reprocess = useMutation({
    mutationFn: () => employeesApi.reprocessFaceEnrollment(emp.id, job!.id),
    onSuccess: () => {
      toast.success('Sent to the face worker', {
        description: 'Every image is checked again and the face prints are rebuilt. This page updates by itself.',
      });
      refreshAll();
    },
    onError: (err: Error & { status?: number }) => {
      if (err.status === 503) {
        toast.warning('Queued — face worker is not running', { description: err.message, duration: 10_000 });
      } else {
        toast.error('Could not start the check', { description: err.message });
      }
      refreshAll();
    },
  });

  if (samplesQ.isLoading) return null;
  if (!job || samples.length === 0) return null; // CIIS faces have no enrolment job

  // Prints already in use are shown below; the panel stays for a clean finished job only when
  // something is worth acting on.
  const counts = {
    waiting: samples.filter((x) => !x.processStatus || x.processStatus === 'uploaded' || x.processStatus === 'processing').length,
    ok: samples.filter((x) => x.processStatus === 'embedded').length,
    checked: samples.filter((x) => x.processStatus === 'validated').length,
    rejected: samples.filter((x) => x.processStatus === 'rejected').length,
  };
  const waiting = job.status === 'pending' || job.status === 'processing';
  // CIIS employees get their face from CIIS — retakes happen there.
  const canEnrol = emp.source !== 'ciis';
  const workerDown = !!worker && !worker.online;

  let banner: { tone: Tone; title: string; text: string } | null = null;
  if (waiting && workerDown) {
    banner = {
      tone: 'danger',
      title: 'Images not checked yet — the face worker is not running',
      text:
        `${samples.length} image${samples.length === 1 ? ' is' : 's are'} waiting. Start the face worker on the server ` +
        '(python worker.py in server/face_worker). They are checked and turned into face prints automatically within a ' +
        'minute after it starts — or press "Validate & embed now" then.' +
        (worker?.error ? ` (${worker.error})` : ''),
    };
  } else if (job.status === 'processing') {
    banner = { tone: 'primary', title: 'Checking the images…', text: 'The face worker is validating each image and making face prints.' };
  } else if (job.status === 'pending') {
    banner = {
      tone: 'warning',
      title: 'Waiting for the face worker',
      text: 'The images are queued. If nothing happens within a minute, press "Validate & embed now".',
    };
  } else if (job.status === 'failed' || job.status === 'needs_more_samples') {
    banner = {
      tone: 'danger',
      title: job.status === 'failed' ? 'Face check failed' : 'More usable images needed',
      text:
        (job.errorMessage || 'Some images were rejected.') +
        ' Press "Retake rejected" to photograph only those angles again, or "Validate & embed now" to check the same images again.' +
        (counts.checked > 0 ? ' Images marked "Face OK — print pending" passed, but no face prints are saved until every image passes.' : ''),
    };
  } else if (worker?.online && !worker.embedder && counts.checked > 0) {
    banner = {
      tone: 'warning',
      title: 'Images checked, but no face prints made',
      text: 'The face worker runs without the recognition model (buffalo_l). Install it, then press "Validate & embed now".',
    };
  }

  const actionLabel = job.status === 'succeeded' ? 'Re-embed face' : 'Validate & embed now';
  const actionTitle =
    job.status === 'succeeded'
      ? 'Check every image again and rebuild the face prints (e.g. after a model update)'
      : 'Send these images to the face worker now';

  return (
    <Panel
      title={`Enrolment images (${samples.length})`}
      subtitle={`Taken ${formatDateTime(job.createdAt)} · job ${job.status.replace(/_/g, ' ')}`}
      icon={<ScanFace className="h-4 w-4" />}
      action={
        <div className="flex items-center gap-3">
          {worker && (
            <span
              className={`inline-flex items-center gap-1.5 text-xs font-medium ${worker.online ? 'text-success' : 'text-destructive'}`}
              title={worker.error || (worker.modelVersion ? `Model ${worker.modelVersion}` : '')}
            >
              <span className={`h-2 w-2 rounded-full ${worker.online ? 'bg-success' : 'bg-destructive'}`} />
              Face worker {worker.online ? 'running' : 'stopped'}
            </span>
          )}
          <Button
            size="sm"
            variant={waiting || job.status !== 'succeeded' ? 'default' : 'outline'}
            disabled={reprocess.isPending || job.status === 'processing'}
            onClick={() => {
              if (
                job.status === 'succeeded' &&
                !confirm('Check every image again and rebuild the face prints? The current prints stay in use until the new ones are ready.')
              )
                return;
              reprocess.mutate();
            }}
            title={actionTitle}
          >
            {reprocess.isPending ? <Loader2 className="mr-1.5 h-4 w-4 animate-spin" /> : <RefreshCw className="mr-1.5 h-4 w-4" />}
            {actionLabel}
          </Button>
          {canEnrol && counts.rejected > 0 && !waiting && (
            <Button size="sm" variant="default" onClick={() => onRetake({ job, samples })}
              title="Take new photos only for the rejected angles; the images that passed stay">
              <Camera className="mr-1.5 h-4 w-4" />
              Retake rejected ({counts.rejected})
            </Button>
          )}
          {canEnrol && (
            <Button size="sm" variant="outline" disabled={job.status === 'processing'} onClick={() => onRetake(null)}
              title="Take every angle again; the current face prints stay in use until the new ones are ready">
              <Camera className="mr-1.5 h-4 w-4" />
              Retake all images
            </Button>
          )}
        </div>
      }
    >
      {banner && (
        <div className={`mb-4 rounded-lg px-3 py-2.5 ring-1 ring-inset ${TONES[banner.tone]}`}>
          <p className="text-sm font-semibold">{banner.title}</p>
          <p className="mt-0.5 text-xs opacity-90">{banner.text}</p>
        </div>
      )}
      <div className="mb-3 flex flex-wrap gap-2 text-xs">
        {counts.ok > 0 && <Pill tone="success">{counts.ok} face print{counts.ok === 1 ? '' : 's'} made</Pill>}
        {counts.checked > 0 && <Pill tone="info">{counts.checked} checked, print pending</Pill>}
        {counts.waiting > 0 && <Pill tone="warning">{counts.waiting} waiting for check</Pill>}
        {counts.rejected > 0 && <Pill tone="danger">{counts.rejected} rejected</Pill>}
      </div>
      <div className="grid grid-cols-3 gap-3 sm:grid-cols-4 lg:grid-cols-6 xl:grid-cols-8">
        {samples.map((x) => {
          const st = sampleState(x);
          return (
            <div key={x.id} className="overflow-hidden rounded-lg border border-border bg-card">
              <div className="relative aspect-square bg-muted">
                {/* eslint-disable-next-line @next/next/no-img-element */}
                <img
                  src={employeesApi.faceSampleImagePath(emp.id, x.id)}
                  alt={poseName(x.poseId)}
                  className={`h-full w-full object-cover ${x.processStatus === 'rejected' ? 'opacity-60' : ''}`}
                  loading="lazy"
                />
                {x.processStatus === 'processing' && (
                  <div className="absolute inset-0 flex items-center justify-center bg-black/30">
                    <Loader2 className="h-5 w-5 animate-spin text-white" />
                  </div>
                )}
              </div>
              <div className="space-y-1 p-2">
                <p className="truncate text-xs font-medium text-foreground">{poseName(x.poseId)}</p>
                <span className={`block truncate rounded px-1.5 py-0.5 text-[10px] font-medium ring-1 ring-inset ${TONES[st.tone]}`} title={st.label}>
                  {st.label}
                </span>
              </div>
            </div>
          );
        })}
      </div>
    </Panel>
  );
}

// ─── Face & embeddings ────────────────────────────────────────────────────────

function FaceTab({ emp }: { emp: Employee }) {
  const profileQ = useQuery({
    queryKey: ['face-profile', emp.id],
    queryFn: () => employeesApi.getFaceProfile(emp.id).catch(() => null),
  });
  const embQ = useQuery({ queryKey: ['face-embeddings', emp.id], queryFn: () => employeesApi.getFaceEmbeddings(emp.id) });
  const [editing, setEditing] = useState<{ x: FaceEmbeddingView; n: number } | null>(null);
  const [enrol, setEnrol] = useState<{ resume: ResumeJob | null } | null>(null);
  const qc = useQueryClient();
  const p = profileQ.data;
  const e = embQ.data;

  const refreshFace = () => {
    for (const k of ['face-samples', 'face-profile', 'face-embeddings'])
      qc.invalidateQueries({ queryKey: [k, emp.id] });
  };
  const enrolDialog = (
    <EnrollFaceDialog
      employee={enrol ? emp : null}
      open={enrol !== null}
      resume={enrol?.resume}
      onOpenChange={(o) => {
        if (!o) {
          setEnrol(null);
          refreshFace();
        }
      }}
      onCompleted={refreshFace}
    />
  );
  const imagesPanel = <EnrollmentImagesPanel emp={emp} onRetake={(resume) => setEnrol({ resume })} />;

  if (profileQ.isLoading || embQ.isLoading) return <Spinner />;
  if (!p) {
    return (
      <div className="space-y-5">
      {imagesPanel}
      {enrolDialog}
      <Panel
        title="Face profile"
        icon={<ScanFace className="h-4 w-4" />}
        action={
          emp.source !== 'ciis' && (
            <Button size="sm" onClick={() => setEnrol({ resume: null })}>
              <Camera className="mr-1.5 h-4 w-4" />
              Enrol face
            </Button>
          )
        }
      >
        <Empty
          icon={ScanFace}
          title="No face enrolled"
          text={`${emp.source === 'ciis' ? 'Enrol the face in CIIS — it arrives here within 5 minutes.' : 'Press "Enrol face" to take the photos with a webcam.'} Without a face this employee cannot use Face Gate, the face lock or the presence lock.`}
        />
      </Panel>
      </div>
    );
  }
  const c = e && e.count > 0 ? consistency(e) : null;

  return (
    <div className="space-y-5">
      {imagesPanel}
      {enrolDialog}
      <div className="grid gap-5 lg:grid-cols-3">
        <Panel
          title="Face profile"
          subtitle="Model and version used for recognition"
          icon={<ScanFace className="h-4 w-4" />}
          className="lg:col-span-2"
          action={
            emp.source !== 'ciis' && (
              <Button size="sm" variant="outline" onClick={() => setEnrol({ resume: null })}
                title="Take every angle again; the current face prints stay in use until the new ones are ready">
                <Camera className="mr-1.5 h-4 w-4" />
                Retake face
              </Button>
            )
          }
        >
          <div className="grid gap-1 sm:grid-cols-2">
            <InfoItem icon={BadgeCheck} label="Status">
              <Pill tone={p.status === 'active' ? 'success' : 'muted'}>{p.status}</Pill>
            </InfoItem>
            <InfoItem icon={Fingerprint} label="Recognition model">
              {p.modelId} <span className="text-xs font-normal text-muted-foreground">({p.modelVersion})</span>
            </InfoItem>
            <InfoItem icon={Fingerprint} label="Face print size">{p.embeddingDims} numbers</InfoItem>
            <InfoItem icon={ScanFace} label="Face prints stored">{e?.count ?? p.embeddingCount ?? 0}</InfoItem>
            <InfoItem icon={CalendarClock} label="Activated">{p.activatedAt ? formatDateTime(p.activatedAt) : '—'}</InfoItem>
            <InfoItem icon={Timer} label="Version">
              v{p.profileVersion} <span className="text-xs font-normal text-muted-foreground">· enrolment v{p.enrollmentVersion}</span>
            </InfoItem>
          </div>
          {p.lastError && (
            <p className="mt-3 rounded-lg bg-destructive/10 px-3 py-2 text-xs text-destructive">Last error: {p.lastError}</p>
          )}
        </Panel>

        {e && c && (
          <Panel title="Print consistency" subtitle="How alike the stored prints are" icon={<Fingerprint className="h-4 w-4" />}>
            <div className="flex items-baseline gap-2">
              <span className="font-display text-4xl font-bold tabular-nums text-foreground">{e.meanSimilarity.toFixed(2)}</span>
              <span className="text-sm text-muted-foreground">average</span>
            </div>
            <div className="mt-3">
              <Bar value={e.meanSimilarity} tone={c.tone} />
            </div>
            <div className="mt-3 flex justify-between text-xs text-muted-foreground">
              <span>Lowest pair <b className="tabular-nums text-foreground">{e.minSimilarity.toFixed(2)}</b></span>
              <span>Highest pair <b className="tabular-nums text-foreground">{e.maxSimilarity.toFixed(2)}</b></span>
            </div>
            <div className={`mt-4 rounded-lg px-3 py-2.5 ring-1 ring-inset ${TONES[c.tone]}`}>
              <p className="text-sm font-semibold">{c.title}</p>
              <p className="mt-0.5 text-xs opacity-90">{c.text}</p>
            </div>
            <p className="mt-3 text-[11px] leading-relaxed text-muted-foreground">
              1.00 = identical. A live face is accepted at 0.60+; different people usually score 0.10–0.35.
            </p>
          </Panel>
        )}
      </div>

      {e && e.count > 0 && (
        <Panel
          title={`Face prints (${e.count})`}
          subtitle={`${e.embeddingDims}-number prints made by ${e.modelId} — the numbers stay encrypted on the server`}
          icon={<Fingerprint className="h-4 w-4" />}
        >
          <div className="grid grid-cols-2 gap-4 sm:grid-cols-3 lg:grid-cols-4 xl:grid-cols-5">
            {e.embeddings.map((x, i) => (
              <motion.div
                key={x.id}
                initial={{ opacity: 0, y: 8 }}
                animate={{ opacity: 1, y: 0 }}
                transition={{ delay: i * 0.03 }}
                className="group overflow-hidden rounded-xl border border-border bg-card transition-shadow hover:shadow-card-hover"
              >
                <div className="relative aspect-square bg-muted">
                  {x.sampleId ? (
                    // eslint-disable-next-line @next/next/no-img-element
                    <img
                      src={employeesApi.faceSampleImagePath(emp.id, x.sampleId)}
                      alt={`Face print ${i + 1}`}
                      className="h-full w-full object-cover"
                      loading="lazy"
                    />
                  ) : (
                    <div className="flex h-full items-center justify-center text-muted-foreground">
                      <User className="h-8 w-8" />
                    </div>
                  )}
                  <span className="absolute left-2 top-2 rounded-md bg-black/55 px-1.5 py-0.5 text-[11px] font-semibold text-white backdrop-blur">
                    #{i + 1}
                  </span>
                  <button
                    type="button"
                    onClick={() => setEditing({ x, n: i + 1 })}
                    className="absolute right-2 top-2 rounded-md bg-card/90 p-1.5 text-foreground opacity-0 shadow-card transition-opacity hover:bg-card group-hover:opacity-100 focus:opacity-100"
                    title="Edit this face print"
                  >
                    <Pencil className="h-3.5 w-3.5" />
                  </button>
                </div>
                <div className="space-y-2.5 p-3">
                  <div className="flex items-center justify-between gap-2">
                    <span className="truncate text-sm font-medium text-foreground">{poseName(x.poseId)}</span>
                    <Pill tone={qualityTone(x.qualityScore)}>Q {x.qualityScore ? x.qualityScore.toFixed(2) : '—'}</Pill>
                  </div>
                  <div>
                    <div className="mb-1 flex justify-between text-[11px] text-muted-foreground">
                      <span>Match with others</span>
                      <span className="tabular-nums font-medium text-foreground">{x.avgSimilarity.toFixed(2)}</span>
                    </div>
                    <Bar value={x.avgSimilarity} tone={simTone(x.avgSimilarity)} />
                  </div>
                  <Button variant="outline" size="sm" className="h-7 w-full text-xs" onClick={() => setEditing({ x, n: i + 1 })}>
                    <Pencil className="mr-1 h-3 w-3" /> Edit
                  </Button>
                </div>
              </motion.div>
            ))}
          </div>
          <p className="mt-4 text-xs text-muted-foreground">
            CIIS does not send the pose of its photos — they arrive as &quot;Front&quot;. Use Edit to set the right pose or delete a bad
            print; the PCs pick up changes within a few minutes. Enrolling the face again in CIIS replaces these prints.
          </p>
        </Panel>
      )}

      {editing && e && (
        <EditEmbeddingDialog emp={emp} x={editing.x} n={editing.n} total={e.count} onClose={() => setEditing(null)} />
      )}
    </div>
  );
}

function EditEmbeddingDialog({
  emp,
  x,
  n,
  total,
  onClose,
}: {
  emp: Employee;
  x: FaceEmbeddingView;
  n: number;
  total: number;
  onClose: () => void;
}) {
  const qc = useQueryClient();
  const [pose, setPose] = useState(x.poseId || 'front');
  const refresh = () => {
    qc.invalidateQueries({ queryKey: ['face-embeddings', emp.id] });
    qc.invalidateQueries({ queryKey: ['face-samples', emp.id] });
    qc.invalidateQueries({ queryKey: ['face-profile', emp.id] });
  };
  const save = useMutation({
    mutationFn: () => employeesApi.setFaceEmbeddingPose(emp.id, x.id, pose),
    onSuccess: () => {
      toast.success(`Face print #${n}: pose set to "${poseName(pose)}"`);
      refresh();
      onClose();
    },
    onError: (err: Error) => toast.error(err.message),
  });
  const remove = useMutation({
    mutationFn: () => employeesApi.deleteFaceEmbedding(emp.id, x.id),
    onSuccess: () => {
      toast.success(`Face print #${n} deleted`);
      refresh();
      onClose();
    },
    onError: (err: Error) => toast.error(err.message),
  });
  const busy = save.isPending || remove.isPending;
  const last = total <= 1;

  return (
    <Dialog open onOpenChange={(o) => !o && !busy && onClose()}>
      <DialogContent className="sm:max-w-lg">
        <DialogHeader>
          <DialogTitle className="font-display">Edit face print #{n}</DialogTitle>
          <DialogDescription>Set the pose shown in this photo, or delete it if it is a bad picture.</DialogDescription>
        </DialogHeader>
        <div className="flex gap-5">
          {x.sampleId ? (
            // eslint-disable-next-line @next/next/no-img-element
            <img
              src={employeesApi.faceSampleImagePath(emp.id, x.sampleId)}
              alt={`Face print ${n}`}
              className="h-36 w-36 shrink-0 rounded-xl border border-border object-cover"
            />
          ) : null}
          <div className="flex-1 space-y-4">
            <div className="flex flex-wrap gap-2">
              <Pill tone={qualityTone(x.qualityScore)}>Quality {x.qualityScore ? x.qualityScore.toFixed(2) : '—'}</Pill>
              <Pill tone={simTone(x.avgSimilarity)}>Match {x.avgSimilarity.toFixed(2)}</Pill>
            </div>
            <div className="space-y-1.5">
              <label className="text-sm font-medium text-foreground">Pose in this photo</label>
              <Select value={pose} onValueChange={setPose} disabled={busy}>
                <SelectTrigger>
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  {POSES.map(([k, label]) => (
                    <SelectItem key={k} value={k}>
                      {label}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
              <p className="text-xs text-muted-foreground">The PC&apos;s first-time face check asks for the poses the prints have.</p>
            </div>
          </div>
        </div>
        <DialogFooter className="mt-2 flex-row items-center justify-between gap-2 sm:justify-between">
          <Button
            variant="ghost"
            size="sm"
            className="text-destructive hover:bg-destructive/10 hover:text-destructive"
            disabled={busy || last}
            title={last ? 'The last face print cannot be deleted' : undefined}
            onClick={() => {
              if (confirm(`Delete face print #${n} and its photo? The PCs stop using it within a few minutes.`)) remove.mutate();
            }}
          >
            {remove.isPending ? <Loader2 className="mr-1.5 h-4 w-4 animate-spin" /> : <Trash2 className="mr-1.5 h-4 w-4" />}
            Delete print
          </Button>
          <div className="flex gap-2">
            <Button variant="outline" size="sm" disabled={busy} onClick={onClose}>
              Cancel
            </Button>
            <Button size="sm" disabled={busy || pose === (x.poseId || 'front')} onClick={() => save.mutate()}>
              {save.isPending && <Loader2 className="mr-1.5 h-4 w-4 animate-spin" />}
              Save changes
            </Button>
          </div>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

// ─── Face verification ────────────────────────────────────────────────────────

function VerifyTab({ emp }: { emp: Employee }) {
  const [page, setPage] = useState(1);
  const [filter, setFilter] = useState<'' | 'verified' | 'failed'>('');
  const perPage = 20;
  const listQ = useQuery({
    queryKey: ['face-verify', emp.employeeId, page, filter],
    queryFn: () => faceVerifyApi.list({ employeeId: emp.employeeId, page, perPage, result: filter || undefined }),
  });
  const verifiedQ = useQuery({
    queryKey: ['face-verify-count', emp.employeeId, 'verified'],
    queryFn: () => faceVerifyApi.list({ employeeId: emp.employeeId, result: 'verified', perPage: 1 }),
  });
  const allQ = useQuery({
    queryKey: ['face-verify-count', emp.employeeId, 'all'],
    queryFn: () => faceVerifyApi.list({ employeeId: emp.employeeId, perPage: 1 }),
  });
  const recentQ = useQuery({
    queryKey: ['face-verify-recent', emp.employeeId],
    queryFn: () => faceVerifyApi.list({ employeeId: emp.employeeId, perPage: 100 }),
  });

  const b = useMemo(() => {
    const evs = recentQ.data?.events ?? [];
    const byTrigger = new Map<string, { total: number; ok: number }>();
    const byDetail = new Map<string, number>();
    let best = 0;
    for (const ev of evs) {
      const t = byTrigger.get(ev.trigger) ?? { total: 0, ok: 0 };
      t.total++;
      if (ev.result === 'verified') t.ok++;
      byTrigger.set(ev.trigger, t);
      const d = ev.detail || ev.result;
      byDetail.set(d, (byDetail.get(d) ?? 0) + 1);
      if ((ev.score ?? 0) > best) best = ev.score ?? 0;
    }
    return {
      byTrigger: [...byTrigger.entries()].sort((a, z) => z[1].total - a[1].total),
      byDetail: [...byDetail.entries()].sort((a, z) => z[1] - a[1]),
      best,
      lastOk: evs.find((x) => x.result === 'verified'),
      n: evs.length,
    };
  }, [recentQ.data]);

  const total = listQ.data?.total ?? 0;
  const pages = Math.max(1, Math.ceil(total / perPage));

  return (
    <div className="space-y-5">
      <div className="grid grid-cols-2 gap-4 lg:grid-cols-4">
        <Kpi icon={ScanFace} label="Camera checks" value={(allQ.data?.total ?? 0).toLocaleString()} sub="every frame the PC checked" tone="info" />
        <Kpi icon={CheckCircle2} label="Recognised" value={(verifiedQ.data?.total ?? 0).toLocaleString()} sub="unlocks and sign-ins by face" tone="success" delay={0.05} />
        <Kpi
          icon={Clock}
          label="Last recognised"
          value={b.lastOk ? formatRelative(b.lastOk.clientCreatedAt) : '—'}
          sub={b.lastOk ? formatDateTime(b.lastOk.clientCreatedAt) : 'not in the last 100 checks'}
          tone="primary"
          delay={0.1}
        />
        <Kpi icon={Fingerprint} label="Best score" value={b.best ? b.best.toFixed(2) : '—'} sub={`last ${b.n} checks · pass at 0.60`} tone="warning" delay={0.15} />
      </div>

      <div className="grid gap-5 lg:grid-cols-2">
        <Panel title="By situation" subtitle={`Last ${b.n} checks`} icon={<ShieldCheck className="h-4 w-4" />}>
          {b.byTrigger.length === 0 ? (
            <Empty icon={ScanFace} title="No face checks yet" text="They appear here once a PC checks this employee's face." />
          ) : (
            <ul className="space-y-4">
              {b.byTrigger.map(([t, v]) => (
                <li key={t}>
                  <div className="mb-1.5 flex items-center justify-between text-sm">
                    <span className="font-medium text-foreground">{TRIGGERS[t] ?? t}</span>
                    <span className="text-xs text-muted-foreground">
                      <b className="tabular-nums text-success">{v.ok}</b> recognised / <span className="tabular-nums">{v.total}</span> checks
                    </span>
                  </div>
                  <Bar value={v.total ? v.ok / v.total : 0} tone="success" />
                </li>
              ))}
            </ul>
          )}
        </Panel>
        <Panel title="What the camera saw" subtitle={`Last ${b.n} checks`} icon={<ScanFace className="h-4 w-4" />}>
          {b.byDetail.length === 0 ? (
            <Empty icon={ScanFace} title="No face checks yet" text="They appear here once a PC checks this employee's face." />
          ) : (
            <ul className="space-y-3">
              {b.byDetail.map(([d, n]) => (
                <li key={d} className="grid grid-cols-[150px_1fr_44px] items-center gap-3 text-sm">
                  <span className="truncate text-foreground">{DETAILS[d] ?? d}</span>
                  <Bar value={n / Math.max(1, b.n)} tone={d === 'verified' ? 'success' : 'muted'} />
                  <span className="text-right text-xs tabular-nums text-muted-foreground">{n}</span>
                </li>
              ))}
            </ul>
          )}
        </Panel>
      </div>

      <Panel
        title="Face check history"
        subtitle={`${total.toLocaleString()} ${filter === 'verified' ? 'recognised' : filter === 'failed' ? 'not recognised' : ''} checks`.replace(/\s+/g, ' ')}
        icon={<CalendarClock className="h-4 w-4" />}
        flush
        action={
          <div className="flex rounded-lg bg-muted p-0.5 text-xs">
            {([
              ['', 'All'],
              ['verified', 'Recognised'],
              ['failed', 'Not recognised'],
            ] as const).map(([v, label]) => (
              <button
                key={v}
                type="button"
                onClick={() => {
                  setFilter(v);
                  setPage(1);
                }}
                className={`rounded-md px-2.5 py-1 font-medium transition-colors ${filter === v ? 'bg-card text-foreground shadow-card' : 'text-muted-foreground hover:text-foreground'}`}
              >
                {label}
              </button>
            ))}
          </div>
        }
      >
        {listQ.isLoading ? (
          <Spinner />
        ) : (listQ.data?.events.length ?? 0) === 0 ? (
          <Empty icon={ScanFace} title="Nothing here" text="No face checks match this filter." />
        ) : (
          <>
            <div className="overflow-x-auto">
              <table className="w-full text-sm">
                <thead className="bg-muted/40">
                  <tr className="text-left text-xs uppercase tracking-wide text-muted-foreground">
                    <th className="px-5 py-2.5 font-medium">Time</th>
                    <th className="px-3 py-2.5 font-medium">Situation</th>
                    <th className="px-3 py-2.5 font-medium">Result</th>
                    <th className="px-3 py-2.5 font-medium">Score</th>
                    <th className="px-3 py-2.5 font-medium">Camera saw</th>
                    <th className="px-5 py-2.5 font-medium">PC</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-border">
                  {listQ.data!.events.map((ev: FaceVerifyEvent) => (
                    <tr key={ev.id} className="transition-colors hover:bg-muted/30">
                      <td className="whitespace-nowrap px-5 py-2.5 tabular-nums text-foreground">{formatDateTime(ev.clientCreatedAt)}</td>
                      <td className="px-3 py-2.5 text-muted-foreground">{TRIGGERS[ev.trigger] ?? ev.trigger}</td>
                      <td className="px-3 py-2.5">
                        {ev.result === 'verified' ? (
                          <Pill tone="success" icon={<CheckCircle2 className="h-3 w-3" />}>Recognised</Pill>
                        ) : (
                          <Pill tone="muted" icon={<XCircle className="h-3 w-3" />}>Not recognised</Pill>
                        )}
                      </td>
                      <td className="px-3 py-2.5 tabular-nums">
                        {ev.score ? (
                          <span className={ev.score >= (ev.threshold ?? 0.6) ? 'font-medium text-success' : 'text-foreground'}>{ev.score.toFixed(2)}</span>
                        ) : (
                          <span className="text-muted-foreground">—</span>
                        )}
                      </td>
                      <td className="px-3 py-2.5 text-muted-foreground">{DETAILS[ev.detail ?? ''] ?? ev.detail ?? '—'}</td>
                      <td className="px-5 py-2.5 font-mono text-xs text-muted-foreground">{ev.machineId ? ev.machineId.slice(0, 8) : '—'}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <div className="flex items-center justify-between border-t border-border px-5 py-3 text-xs text-muted-foreground">
              <span>
                Page <b className="text-foreground">{page}</b> of {pages.toLocaleString()}
              </span>
              <div className="flex gap-2">
                <Button variant="outline" size="sm" className="h-7" disabled={page <= 1} onClick={() => setPage((x) => x - 1)}>
                  <ChevronLeft className="h-4 w-4" /> Newer
                </Button>
                <Button variant="outline" size="sm" className="h-7" disabled={page >= pages} onClick={() => setPage((x) => x + 1)}>
                  Older <ChevronRight className="h-4 w-4" />
                </Button>
              </div>
            </div>
          </>
        )}
      </Panel>
    </div>
  );
}

// ─── PCs & devices ────────────────────────────────────────────────────────────

function DevicesTab({ emp }: { emp: Employee }) {
  const machinesQ = useQuery({ queryKey: ['machines'], queryFn: () => machinesApi.list() });
  const detailQ = useQuery({ queryKey: ['employee-detail', emp.id], queryFn: () => employeesApi.detail(emp.id) });
  const pcs = (machinesQ.data?.machines ?? []).filter((m) => m.assignments.some((a) => a.employeeId === emp.employeeId));
  const devices = detailQ.data?.devices ?? [];

  return (
    <div className="space-y-5">
      <Panel title="Assigned PCs" subtitle="Windows profiles created for this employee" icon={<Monitor className="h-4 w-4" />}>
        {machinesQ.isLoading ? (
          <Spinner />
        ) : pcs.length === 0 ? (
          <Empty icon={Monitor} title="Not assigned to any PC" text="Assign this employee from Device Specs → PCs & Windows Accounts." />
        ) : (
          <div className="grid gap-4 md:grid-cols-2 xl:grid-cols-3">
            {pcs.map((m) => {
              const a = m.assignments.find((x) => x.employeeId === emp.employeeId)!;
              return (
                <Link
                  key={m.id}
                  href={`/device-specs/pcs/${m.id}`}
                  className="group rounded-xl border border-border bg-card p-4 transition-all hover:border-primary/40 hover:shadow-card-hover"
                >
                  <div className="flex items-start justify-between gap-3">
                    <div className="flex min-w-0 items-center gap-3">
                      <div className="rounded-lg bg-accent p-2 text-accent-foreground">
                        <Laptop className="h-5 w-5" />
                      </div>
                      <div className="min-w-0">
                        <p className="truncate font-display font-semibold text-foreground group-hover:text-primary">{m.hostname}</p>
                        <p className="truncate font-mono text-xs text-muted-foreground">{m.ipAddresses.join(', ') || '—'}</p>
                      </div>
                    </div>
                    <Pill tone={m.online ? 'success' : 'muted'} icon={<Dot tone={m.online ? 'success' : 'muted'} />}>
                      {m.online ? 'Online' : 'Offline'}
                    </Pill>
                  </div>
                  <dl className="mt-4 grid grid-cols-2 gap-x-3 gap-y-2 text-xs">
                    <dt className="text-muted-foreground">Windows account</dt>
                    <dd className="truncate text-right font-medium text-foreground">{a.windowsUser}</dd>
                    <dt className="text-muted-foreground">Account</dt>
                    <dd className="text-right font-medium text-foreground">{a.status}</dd>
                    <dt className="text-muted-foreground">Face Gate</dt>
                    <dd className="text-right font-medium text-foreground">{m.faceGate ? 'On' : 'Off'}</dd>
                    <dt className="text-muted-foreground">Presence lock</dt>
                    <dd className="text-right font-medium text-foreground">{m.awayLockSec > 0 ? `${m.awayLockSec} s` : 'Off'}</dd>
                    <dt className="text-muted-foreground">Alpha version</dt>
                    <dd className="text-right font-mono font-medium text-foreground">{m.clientVersion || '—'}</dd>
                  </dl>
                </Link>
              );
            })}
          </div>
        )}
      </Panel>

      <Panel title="Alpha sign-ins" subtitle="Every device where Alpha was signed in for this employee" icon={<Laptop className="h-4 w-4" />} flush>
        {detailQ.isLoading ? (
          <Spinner />
        ) : devices.length === 0 ? (
          <Empty icon={Laptop} title="No sign-ins yet" text="Alpha has not been signed in for this employee on any device." />
        ) : (
          <div className="overflow-x-auto">
            <table className="w-full text-sm">
              <thead className="bg-muted/40">
                <tr className="text-left text-xs uppercase tracking-wide text-muted-foreground">
                  <th className="px-5 py-2.5 font-medium">Device</th>
                  <th className="px-3 py-2.5 font-medium">Status</th>
                  <th className="px-3 py-2.5 font-medium">Version</th>
                  <th className="px-3 py-2.5 font-medium">First tracked</th>
                  <th className="px-5 py-2.5 font-medium">Last seen</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-border">
                {devices.map((d) => (
                  <tr key={d.id} className="transition-colors hover:bg-muted/30">
                    <td className="px-5 py-3">
                      <p className="font-medium text-foreground">{d.hostname || d.deviceName || d.machineId}</p>
                      <p className="text-xs text-muted-foreground">{d.platform}</p>
                    </td>
                    <td className="px-3 py-3">
                      <Pill tone={d.status === 'active' ? 'success' : 'muted'}>{d.status === 'active' ? 'Active' : 'Removed'}</Pill>
                    </td>
                    <td className="px-3 py-3 font-mono text-xs text-foreground">{d.clientVersion || '—'}</td>
                    <td className="px-3 py-3 text-xs text-muted-foreground">{formatDateTime(d.firstTrackAt)}</td>
                    <td className="px-5 py-3 text-xs">
                      <span className="text-foreground">{formatRelative(d.lastSeenAt)}</span>
                      <span className="block text-muted-foreground">{formatDateTime(d.lastSeenAt)}</span>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </Panel>
    </div>
  );
}
