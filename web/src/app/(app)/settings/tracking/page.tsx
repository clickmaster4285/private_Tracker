'use client';

import { useEffect, useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { ArrowLeft, Info, Loader2, ShieldAlert } from 'lucide-react';
import { useRouter } from 'next/navigation';
import { toast } from 'sonner';
import { Switch } from '@/components/ui/switch';
import {
  runtimeSettingsApi,
  type RuntimeSettings,
  type RuntimeSettingsPatch,
} from '@/lib/api';

type FlagKey = keyof RuntimeSettingsPatch;

type FlagDef = {
  key: FlagKey;
  label: string;
  description: string;
  hybrid?: boolean;
};

const SECTIONS: { title: string; hint: string; flags: FlagDef[] }[] = [
  {
    title: 'Protection (DLP)',
    hint: 'Applied on each Windows PC after tracker login via the published policy.',
    flags: [
      // Master first: everything below (and the blockers in other sections) depends on it.
      { key: 'dlpEnabled', label: 'DLP master enable', description: 'Main switch for all blocking. Off = every switch that needs it goes off too. Hybrid: also needs ALPHA_DLP_ENABLED on the PC.', hybrid: true },
      { key: 'usbBlock', label: 'USB storage blocking', description: 'Block USB drives (mass storage) on every PC.' },
      { key: 'downloadBlock', label: 'Block file downloads (browser)', description: 'Stops every download in Chrome, Edge and Brave. Allow only those browsers in App Allow List so others cannot bypass it.' },
      { key: 'uploadBlock', label: 'Block file uploads (browser)', description: 'Disables the "Choose file" box in Chrome, Edge and Brave, so files cannot be attached to any website.' },
      { key: 'networkLockdown', label: 'Internet block', description: 'No internet except the allowlisted websites.' },
      { key: 'appBlock', label: 'Application blocking', description: 'AppLocker: only allowlisted apps may run.' },
    ],
  },
  {
    title: 'Identity & attendance',
    hint: 'Face lock, shift login hours, and camera attendance gate.',
    flags: [
      { key: 'faceVerify', label: 'Face verification', description: 'Soft-lock until the enrolled employee matches.' },
      { key: 'logonHours', label: 'Shift logon hours', description: 'Windows sign-in hours follow the employee shift.' },
      { key: 'loginReboot', label: 'Post-login reboot', description: 'One reboot after blockers verify on first login.' },
      { key: 'policyGate', label: 'Policy gate screen', description: 'Full-screen “blockers verifying” UI after login.' },
      { key: 'cameraGate', label: 'Camera attendance gate', description: 'Hybrid: internet only to server until CCTV sees the employee.', hybrid: true },
    ],
  },
  {
    title: 'Monitoring',
    hint: 'What the tracker captures while the employee is signed in.',
    flags: [
      // Webcam first: ScreenGuard needs it.
      { key: 'webcam', label: 'Webcam monitoring', description: 'Capture webcam frames for live view / ScreenGuard. Off = ScreenGuard goes off too.' },
      { key: 'screenGuard', label: 'ScreenGuard', description: 'Hybrid: phone-capture + person detection / lock.', hybrid: true },
      { key: 'screenshots', label: 'Screenshots', description: 'Periodic desktop screenshots synced to the server.' },
      { key: 'liveStream', label: 'Live streaming', description: 'Hybrid: WebRTC desktop/webcam when an admin watches.', hybrid: true },
    ],
  },
  {
    title: 'Antivirus',
    hint: 'Defender guard on each Windows PC.',
    flags: [
      { key: 'antivirus', label: 'Antivirus enforcement', description: 'Hybrid: keep Defender on / revert tamper (ALPHA_AV_ENFORCE).', hybrid: true },
    ],
  },
];

/**
 * What each switch needs to do anything on the PC. Switching one on also switches on what it needs
 * (and what that needs). Mirrors the PC: every blocker runs only with DLP master on, and ScreenGuard
 * reads the webcam monitoring's camera picture. The server applies the same rule on save.
 */
const DEPENDS_ON: Partial<Record<FlagKey, FlagKey[]>> = {
  usbBlock: ['dlpEnabled'],
  downloadBlock: ['dlpEnabled'],
  uploadBlock: ['dlpEnabled'],
  networkLockdown: ['dlpEnabled'],
  appBlock: ['dlpEnabled'],
  logonHours: ['dlpEnabled'],
  loginReboot: ['dlpEnabled'],
  policyGate: ['dlpEnabled'],
  cameraGate: ['dlpEnabled'],
  screenGuard: ['webcam'],
};

/** key plus everything it needs, recursively. */
function withDependencies(key: FlagKey, seen = new Set<FlagKey>()): FlagKey[] {
  if (seen.has(key)) return [];
  seen.add(key);
  return [key, ...(DEPENDS_ON[key] ?? []).flatMap((d) => withDependencies(d, seen))];
}

/** Switches that need key (directly or through another switch). */
function dependents(key: FlagKey): FlagKey[] {
  return (Object.keys(DEPENDS_ON) as FlagKey[]).filter((k) => k !== key && withDependencies(k).includes(key));
}

const LABELS = Object.fromEntries(
  SECTIONS.flatMap((s) => s.flags).map((f) => [f.key, f.label]),
) as Record<FlagKey, string>;

export default function RuntimePoliciesPage() {
  const router = useRouter();
  const qc = useQueryClient();
  const { data, isLoading, error } = useQuery({
    queryKey: ['runtime-settings'],
    queryFn: () => runtimeSettingsApi.get(),
  });
  const [draft, setDraft] = useState<RuntimeSettings | null>(null);

  useEffect(() => {
    if (data) setDraft(data);
  }, [data]);

  const dirty = useMemo(() => {
    if (!data || !draft) return false;
    return SECTIONS.flatMap((s) => s.flags).some((f) => draft[f.key] !== data[f.key]);
  }, [data, draft]);

  const save = useMutation({
    mutationFn: async () => {
      if (!data || !draft) return;
      const patch: RuntimeSettingsPatch = {};
      for (const f of SECTIONS.flatMap((s) => s.flags)) {
        if (draft[f.key] !== data[f.key]) {
          (patch as Record<string, boolean>)[f.key] = !!draft[f.key];
        }
      }
      return runtimeSettingsApi.update(patch);
    },
    onSuccess: (resp) => {
      if (resp) {
        qc.setQueryData(['runtime-settings'], resp);
        setDraft(resp);
      }
      toast.success('Runtime policies saved', {
        description: 'Published to the fleet — connected PCs pick up within seconds.',
      });
    },
    onError: (e: Error) => {
      toast.error('Save failed', { description: e.message });
    },
  });

  const setFlag = (key: FlagKey, value: boolean) => {
    if (!draft) return;
    if (value) {
      // On → also switch on everything this needs.
      const keys = withDependencies(key);
      const added = keys.filter((k) => k !== key && !draft[k]);
      setDraft((prev) => (prev ? { ...prev, ...Object.fromEntries(keys.map((k) => [k, true])) } : prev));
      if (added.length > 0) {
        toast.info(`Also switched on: ${added.map((k) => LABELS[k] ?? k).join(', ')}`, {
          description: `${LABELS[key] ?? key} needs ${added.length === 1 ? 'it' : 'them'} to work.`,
        });
      }
      return;
    }
    // Off → everything that needs it goes off too (e.g. DLP master off = every blocker off).
    const affected = dependents(key).filter((k) => draft[k]);
    setDraft((prev) =>
      prev ? { ...prev, [key]: false, ...Object.fromEntries(affected.map((k) => [k, false])) } : prev,
    );
    if (affected.length > 0) {
      toast.warning(`Also switched off: ${affected.map((k) => LABELS[k] ?? k).join(', ')}`, {
        description: `They need ${LABELS[key] ?? key}.`,
      });
    }
  };

  return (
    <div className="w-full animate-fade-in space-y-6">
      <div className="flex flex-col gap-4 sm:flex-row sm:items-start sm:justify-between">
        <div className="min-w-0">
          <button
            onClick={() => router.push('/settings')}
            className="flex items-center gap-2 text-sm text-primary hover:underline mb-3"
          >
            <ArrowLeft className="w-4 h-4" /> Back to Settings
          </button>
          <h2 className="font-display font-bold text-xl text-foreground">Runtime Policies</h2>
          <p className="text-sm text-muted-foreground mt-1 max-w-3xl">
            Turn fleet features on or off without rebuilding the Windows installer. Changes publish
            into the DLP policy and reach logged-in PCs immediately.
          </p>
        </div>
        {draft && (
          <div className="flex gap-3 shrink-0">
            <button
              type="button"
              disabled={!dirty || save.isPending}
              onClick={() => data && setDraft(data)}
              className="px-5 py-2.5 rounded-lg border border-border text-sm font-medium text-foreground hover:bg-muted transition-colors disabled:opacity-40"
            >
              Reset
            </button>
            <button
              type="button"
              disabled={!dirty || save.isPending}
              onClick={() => save.mutate()}
              className="px-5 py-2.5 rounded-lg gradient-primary text-primary-foreground text-sm font-medium hover:opacity-90 transition-opacity disabled:opacity-40 inline-flex items-center gap-2"
            >
              {save.isPending && <Loader2 className="w-4 h-4 animate-spin" />}
              Save &amp; publish
            </button>
          </div>
        )}
      </div>

      <div className="rounded-xl border border-amber-500/30 bg-amber-500/5 p-4 flex gap-3 text-sm">
        <ShieldAlert className="w-5 h-5 text-amber-600 shrink-0 mt-0.5" />
        <div className="space-y-1 text-muted-foreground">
          <p>
            <span className="font-medium text-foreground">Hybrid switches</span> (marked below) also
            honour the local <code className="text-xs">ALPHA_*</code> kill-switch on each PC —
            either side can turn the feature off for emergencies.
          </p>
          <p className="flex items-center gap-1.5 text-xs">
            <Info className="w-3.5 h-3.5" />
            Server URL, secrets, thresholds, and CPU/GPU tuning stay in env only.
          </p>
        </div>
      </div>

      {isLoading && (
        <div className="flex items-center gap-2 text-sm text-muted-foreground py-12 justify-center">
          <Loader2 className="w-4 h-4 animate-spin" /> Loading…
        </div>
      )}
      {error && (
        <p className="text-sm text-destructive">
          Failed to load settings. Restart the API after migration 087 if this is the first run.
        </p>
      )}

      {draft && (
        <div className="grid grid-cols-1 xl:grid-cols-2 gap-6">
          {SECTIONS.map((section) => (
            <div key={section.title} className="bg-card rounded-xl border border-border p-6 space-y-4">
              <div>
                <h3 className="font-display font-semibold text-foreground">{section.title}</h3>
                <p className="text-xs text-muted-foreground mt-1">{section.hint}</p>
              </div>
              <div className="divide-y divide-border">
                {section.flags.map((f) => (
                  <div key={f.key} className="flex items-start justify-between gap-4 py-3">
                    <div className="min-w-0">
                      <div className="flex items-center gap-2 flex-wrap">
                        <p className="text-sm font-medium text-foreground">{f.label}</p>
                        {f.hybrid && (
                          <span className="text-[10px] uppercase tracking-wide px-1.5 py-0.5 rounded bg-amber-500/15 text-amber-700 dark:text-amber-400">
                            Hybrid
                          </span>
                        )}
                      </div>
                      <p className="text-xs text-muted-foreground mt-0.5">{f.description}</p>
                      {(DEPENDS_ON[f.key] ?? []).length > 0 && (
                        <p
                          className={`text-[11px] mt-0.5 ${
                            draft[f.key] && (DEPENDS_ON[f.key] ?? []).some((d) => !draft[d])
                              ? 'text-amber-600 dark:text-amber-400'
                              : 'text-muted-foreground/80'
                          }`}
                        >
                          Needs: {(DEPENDS_ON[f.key] ?? []).map((d) => LABELS[d] ?? d).join(', ')}
                          {draft[f.key] && (DEPENDS_ON[f.key] ?? []).some((d) => !draft[d]) && ' — off, so this does nothing'}
                        </p>
                      )}
                    </div>
                    <Switch
                      checked={!!draft[f.key]}
                      onCheckedChange={(v) => setFlag(f.key, v)}
                      aria-label={f.label}
                    />
                  </div>
                ))}
              </div>
            </div>
          ))}
        </div>
      )}
    </div>
  );
}
