'use client';

import { useEffect, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Info, Loader2 } from 'lucide-react';
import { toast } from 'sonner';
import { Switch } from '@/components/ui/switch';
import { WallpaperCard } from '@/components/settings/WallpaperCard';
import {
  runtimeSettingsApi,
  type RuntimeSettings,
  type RuntimeSettingsPatch,
} from '@/lib/api';

type FlagKey = keyof RuntimeSettingsPatch;

type FlagDef = {
  key: FlagKey;
  label: string;
  /** One plain sentence: what this switch is for. */
  what: string;
  /** What the employee / PC experiences while it is on. */
  on: string;
  /** What happens while it is off. */
  off: string;
  /** Each PC can also switch it off locally (emergency switch in the PC's settings file). */
  pcOverride?: boolean;
};

const SECTIONS: { title: string; hint: string; flags: FlagDef[] }[] = [
  {
    title: 'Blocking on the PC',
    hint: 'What employees are not allowed to do on their Windows PC.',
    flags: [
      // Master first: everything below (and the blockers in other sections) depends on it.
      {
        key: 'dlpEnabled',
        label: 'All blocking (main switch)',
        what: 'The main switch for every block on this page.',
        on: 'The blocks you switch on below are applied on every PC.',
        off: 'Nothing is blocked on any PC. Every switch that needs it turns off too.',
        pcOverride: true,
      },
      {
        key: 'usbBlock',
        label: 'Block USB drives',
        what: 'Stops copying files to or from USB pen drives and external hard disks.',
        on: 'USB drives do not open, and plugging one in locks the PC until an administrator unlocks it. Mouse, keyboard and headset still work.',
        off: 'USB drives work normally.',
      },
      {
        key: 'downloadBlock',
        label: 'Block downloads',
        what: 'Stops files being downloaded from websites in Chrome, Edge and Brave.',
        on: 'Every download is refused. Tip: allow only these browsers in the App Allow List, so another browser cannot be used instead.',
        off: 'Files can be downloaded.',
      },
      {
        key: 'uploadBlock',
        label: 'Block uploads',
        what: 'Stops files being attached to websites in Chrome, Edge and Brave.',
        on: 'The "Choose file" window does not open, so no file can be attached to email, chat or forms.',
        off: 'Files can be uploaded.',
      },
      {
        key: 'networkLockdown',
        label: 'Block the internet',
        what: 'Only the websites on the Web Allow List can be opened.',
        on: 'Every other website and online app is blocked. The company server always stays reachable.',
        off: 'Full internet access.',
      },
      {
        key: 'appBlock',
        label: 'Block apps',
        what: 'Only the apps on the App Allow List can be started.',
        on: 'Any other app shows "blocked by your organization" and does not open.',
        off: 'Any installed app can be used.',
      },
      {
        key: 'portBlock',
        label: 'Block devices & ports',
        what: 'Applies the blocks set on Device Specs → Ports Control (mouse, keyboard, camera, Bluetooth, network adapters and other devices).',
        on: 'A blocked device is switched off on the PC at once and switched off again if anyone turns it back on.',
        off: 'No device is switched off. Devices blocked earlier start working again.',
      },
      {
        key: 'screenCaptureBlock',
        label: 'Block screenshots & screen recording',
        what: 'Stops the employee from taking screenshots or recording the screen.',
        on: 'Snipping Tool, Xbox Game Bar and Clipchamp are removed, Print Screen and Win+Shift+S do nothing, Windows and browser screen recording are turned off, and any screen-capture app is closed the moment it starts.',
        off: 'Screenshots and screen recording work as Windows normally allows. Removed apps are not put back automatically.',
      },
      {
        key: 'diskChangeAlerts',
        label: 'Alert when a disk is removed or added',
        what: 'Watches fixed internal drives (C:, D:, …). Removable USB sticks are covered by the USB alerts.',
        on: 'Removing, adding, or replacing a fixed disk raises an alert on All Alerts (and sounds the offline siren if the PC cannot reach the server).',
        off: 'Disk changes are not reported.',
      },
      {
        key: 'offlineTamperSiren',
        label: 'Siren when unusual activity happens offline',
        what: 'While this PC cannot reach the company server, unusual activity sounds a loud siren on the PC speakers.',
        on: 'A disk change, USB plug/unplug, or power-button / shutdown / sleep while offline plays a siren so people nearby notice. Alerts are still queued and uploaded when the link returns.',
        off: 'No local siren. Alerts still upload when the PC is online again.',
      },
      {
        key: 'wifiAlerts',
        label: 'Alert when someone connects to Wi-Fi',
        what: 'Watches Wi-Fi on every PC that has a Wi-Fi adapter.',
        on: 'Each time a PC connects to a Wi-Fi network, or someone tries to and it fails, an alert with the network name appears on All Alerts.',
        off: 'Wi-Fi connections are not reported.',
      },
      {
        key: 'wifiBlock',
        label: 'Block Wi-Fi',
        what: 'Switches the Wi-Fi adapter of every PC off, so the PC can only use the network cable.',
        on: 'Wi-Fi is switched off on the PCs. If someone switches it back on, it is switched off again within seconds and an alert is raised. A PC with no working network cable keeps its Wi-Fi (it would lose the server) and reports that instead.',
        off: 'Wi-Fi works as normal. Adapters that were switched off by this setting are switched on again.',
      },
    ],
  },
  {
    title: 'Sign-in & attendance',
    hint: 'Who can use the PC, and when.',
    flags: [
      {
        key: 'faceVerify',
        label: 'Face lock',
        what: 'The camera checks that the person at the PC is the enrolled employee.',
        on: 'After sign-in the screen stays locked until the employee\'s face is recognised. It locks again for a stranger, and when the employee leaves (time set per PC).',
        off: 'No face check. The employee goes straight to the desktop.',
      },
      {
        key: 'logonHours',
        label: 'Sign in only during the shift',
        what: 'Windows only lets employees sign in during their shift hours.',
        on: 'Outside the shift (plus any extra time given) Windows refuses the sign-in.',
        off: 'Employees can sign in at any time.',
      },
      {
        key: 'loginReboot',
        label: 'Restart once after first sign-in',
        what: 'Restarts the PC one time so every block fully takes effect.',
        on: 'After the first sign-in, once the blocks are confirmed, the PC restarts once.',
        off: 'No restart.',
      },
      {
        key: 'policyGate',
        label: 'Security check screen at sign-in',
        what: 'Shows a full-screen "checking security" screen right after sign-in.',
        on: 'The employee waits on that screen until every block is confirmed working.',
        off: 'No screen. Blocks are still applied in the background.',
      },
      {
        key: 'cameraGate',
        label: 'Internet only after CCTV sees the employee',
        what: 'Links internet access to the CCTV camera attendance.',
        on: 'The PC can reach only the company server until a CCTV camera sees the employee during their shift.',
        off: 'Internet does not depend on CCTV.',
        pcOverride: true,
      },
    ],
  },
  {
    title: 'Monitoring',
    hint: 'What is recorded while the employee is signed in.',
    flags: [
      // Webcam first: ScreenGuard needs it.
      {
        key: 'webcam',
        label: 'Webcam',
        what: 'Keeps the webcam on during the shift.',
        on: 'The camera (and its light) is on. Used for live view and ScreenGuard.',
        off: 'The webcam is not used. ScreenGuard turns off too.',
      },
      {
        key: 'screenGuard',
        label: 'ScreenGuard (phone & person check)',
        what: 'Watches the webcam for a phone pointed at the screen, a second / unknown person, and (switches below) a watch or earbuds.',
        on: 'Phone at the screen → PC locks until an admin unlocks it. Another person → face lock. Each alert is saved with a camera photo and a screenshot.',
        off: 'No phone or person checks.',
        pcOverride: true,
      },
      {
        key: 'screenguardWatch',
        label: 'Detect wristwatch / smartwatch',
        what: 'ScreenGuard also looks for a wristwatch or smartwatch on the employee at the PC.',
        on: 'A watch seen on the employee locks the PC until an administrator unlocks it, and raises an alert with a camera photo and a screenshot.',
        off: 'Watches are ignored.',
      },
      {
        key: 'screenguardEarbuds',
        label: 'Detect earbuds / handsfree',
        what: "ScreenGuard also looks for earbuds or a handsfree in the employee's ears at the PC.",
        on: 'Earbuds seen on the employee lock the PC until an administrator unlocks it, and raise an alert with a camera photo and a screenshot.',
        off: 'Earbuds and handsfree are ignored.',
      },
      {
        key: 'screenshots',
        label: 'Screenshots',
        what: 'Takes desktop screenshots regularly.',
        on: 'Screenshots are uploaded and shown on the Screenshots page.',
        off: 'No screenshots are taken.',
      },
      {
        key: 'liveStream',
        label: 'Live view',
        what: 'Lets admins watch the screen and webcam live.',
        on: 'Admins can watch from the Live Stream page. Nothing is sent while nobody watches.',
        off: 'Live view is not available.',
        pcOverride: true,
      },
      {
        key: 'watermark',
        label: 'On-screen watermark',
        what: "Shows a faint, click-through watermark across every monitor with the signed-in officer's name, seat and the live time.",
        on: 'The officer name, seat and time are tiled over the whole screen, so a photo of a screen shows who took it and when. It never blocks clicks or typing.',
        off: 'No watermark is shown.',
      },
    ],
  },
  {
    title: 'Antivirus',
    hint: 'Microsoft Defender on each Windows PC.',
    flags: [
      {
        key: 'antivirus',
        label: 'Keep antivirus on',
        what: 'Keeps Microsoft Defender on at full strength.',
        on: 'If anyone turns Defender off or adds an exception, it is turned back on and you get an alert.',
        off: 'Defender is left as Windows or the user set it.',
        pcOverride: true,
      },
    ],
  },
  {
    title: 'Date & time',
    hint: 'Correct time on every PC, so attendance, shifts and alerts are recorded at the right time.',
    flags: [
      {
        key: 'clockSync',
        label: 'Sync PC clock & time zone',
        what: "Sets each PC's clock and time zone from the company server.",
        on: 'Right after install, and every 15 minutes, a PC whose clock is off by more than 5 seconds — or that is on another time zone — is corrected automatically.',
        off: "The PC's clock and time zone are left as they are.",
      },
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
  fileTransferBlock: ['dlpEnabled'], // keep in step with server RuntimeDependsOn
  downloadBlock: ['dlpEnabled'],
  uploadBlock: ['dlpEnabled'],
  networkLockdown: ['dlpEnabled'],
  appBlock: ['dlpEnabled'],
  portBlock: ['dlpEnabled'],
  screenCaptureBlock: ['dlpEnabled'],
  diskChangeAlerts: ['dlpEnabled'],
  offlineTamperSiren: ['dlpEnabled'],
  wifiAlerts: ['dlpEnabled'],
  wifiBlock: ['dlpEnabled'],
  logonHours: ['dlpEnabled'],
  loginReboot: ['dlpEnabled'],
  policyGate: ['dlpEnabled'],
  cameraGate: ['dlpEnabled'],
  screenGuard: ['webcam'],
  screenguardWatch: ['screenGuard'],
  screenguardEarbuds: ['screenGuard'],
};

/** key plus everything it needs, recursively. */
function withDependencies(key: FlagKey, seen = new Set<FlagKey>()): FlagKey[] {
  if (seen.has(key)) return [];
  seen.add(key);
  return [key, ...(DEPENDS_ON[key] ?? []).flatMap((d) => withDependencies(d, seen))];
}

/** Dependents NOT switched off with what they need (server: noCascadeOff). */
const NO_CASCADE_OFF = new Set<FlagKey>(['screenguardWatch', 'screenguardEarbuds']);

/** Switches that need key (directly or through another switch). */
function dependents(key: FlagKey): FlagKey[] {
  return (Object.keys(DEPENDS_ON) as FlagKey[]).filter((k) => k !== key && withDependencies(k).includes(key));
}

const LABELS = Object.fromEntries(
  SECTIONS.flatMap((s) => s.flags).map((f) => [f.key, f.label]),
) as Record<FlagKey, string>;

export default function RuntimePoliciesPage() {
  const qc = useQueryClient();
  const { data, isLoading, error } = useQuery({
    queryKey: ['runtime-settings'],
    queryFn: () => runtimeSettingsApi.get(),
  });
  const [draft, setDraft] = useState<RuntimeSettings | null>(null);

  useEffect(() => {
    if (data) setDraft(data);
  }, [data]);

  // Every switch change saves and publishes at once (no Save button). The switch flips right away;
  // a failed save puts it back to the last saved value.
  const save = useMutation({
    mutationFn: (patch: RuntimeSettingsPatch) => runtimeSettingsApi.update(patch),
    onSuccess: (resp) => {
      if (resp) {
        qc.setQueryData(['runtime-settings'], resp);
        setDraft(resp);
      }
      toast.success('Saved & published', {
        description: 'Connected PCs pick up the change within seconds.',
      });
    },
    onError: (e: Error) => {
      if (data) setDraft(data);
      toast.error('Save failed — change undone', { description: e.message });
    },
  });

  const publish = (next: RuntimeSettings) => {
    if (!data) return;
    const patch: RuntimeSettingsPatch = {};
    for (const f of SECTIONS.flatMap((s) => s.flags)) {
      if (next[f.key] !== data[f.key]) {
        (patch as Record<string, boolean>)[f.key] = !!next[f.key];
      }
    }
    if (Object.keys(patch).length === 0) return;
    setDraft(next);
    save.mutate(patch);
  };

  const setFlag = (key: FlagKey, value: boolean) => {
    if (!draft || save.isPending) return;
    if (value) {
      // On → also switch on everything this needs.
      const keys = withDependencies(key);
      const added = keys.filter((k) => k !== key && !draft[k]);
      publish({ ...draft, ...Object.fromEntries(keys.map((k) => [k, true])) });
      if (added.length > 0) {
        toast.info(`Also switched on: ${added.map((k) => LABELS[k] ?? k).join(', ')}`, {
          description: `${LABELS[key] ?? key} needs ${added.length === 1 ? 'it' : 'them'} to work.`,
        });
      }
      return;
    }
    // Off → everything that needs it goes off too (e.g. DLP master off = every blocker off).
    // Watch / earbuds stay as they are (the PC only runs them with ScreenGuard on), so a ScreenGuard
    // off/on does not leave them off. Mirrors noCascadeOff on the server.
    const affected = dependents(key).filter((k) => draft[k] && !NO_CASCADE_OFF.has(k));
    publish({ ...draft, [key]: false, ...Object.fromEntries(affected.map((k) => [k, false])) });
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
          <h2 className="font-display font-bold text-xl text-foreground">Runtime Policies</h2>
          <p className="text-sm text-muted-foreground mt-1 max-w-3xl">
            Switch features on or off for every PC and set one desktop wallpaper for all of them. A change
            is saved as soon as you make it and reaches the PCs within seconds.
          </p>
        </div>
        {save.isPending && (
          <div className="flex items-center gap-2 text-sm text-muted-foreground shrink-0">
            <Loader2 className="w-4 h-4 animate-spin" /> Saving &amp; publishing…
          </div>
        )}
      </div>

      <div className="rounded-xl border border-border bg-muted/30 p-4 flex gap-3 text-sm text-muted-foreground">
        <Info className="w-5 h-5 shrink-0 mt-0.5" />
        <p>
          Each switch shows what it does and what happens when it is <b className="text-foreground">on</b> or{' '}
          <b className="text-foreground">off</b> — the line in colour is what PCs do right now. Switches marked{' '}
          <span className="text-[10px] uppercase tracking-wide px-1.5 py-0.5 rounded bg-amber-500/15 text-amber-700 dark:text-amber-400">PC can override</span>{' '}
          can also be switched off on a single PC for emergencies.
        </p>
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
                {section.flags.map((f) => {
                  const isOn = !!draft[f.key];
                  const needs = DEPENDS_ON[f.key] ?? [];
                  const blocked = isOn && needs.some((d) => !draft[d]);
                  return (
                    <div key={f.key} className="py-4 first:pt-0 last:pb-0">
                      <div className="flex items-start justify-between gap-4">
                        <div className="min-w-0">
                          <div className="flex items-center gap-2 flex-wrap">
                            <p className="text-sm font-semibold text-foreground">{f.label}</p>
                            {f.pcOverride && (
                              <span
                                title="Each PC can also switch this off locally for emergencies."
                                className="text-[10px] uppercase tracking-wide px-1.5 py-0.5 rounded bg-amber-500/15 text-amber-700 dark:text-amber-400"
                              >
                                PC can override
                              </span>
                            )}
                          </div>
                          <p className="text-sm text-muted-foreground mt-0.5">{f.what}</p>
                        </div>
                        <div className="flex items-center gap-2 shrink-0">
                          <span className={`text-xs font-medium ${isOn ? 'text-success' : 'text-muted-foreground'}`}>
                            {isOn ? 'On' : 'Off'}
                          </span>
                          <Switch
                            checked={isOn}
                            onCheckedChange={(v) => setFlag(f.key, v)}
                            disabled={save.isPending}
                            aria-label={f.label}
                          />
                        </div>
                      </div>
                      <div className="mt-2 grid gap-1 text-xs">
                        <p className={`rounded-md px-2 py-1 ${isOn ? 'bg-success/10 text-foreground ring-1 ring-inset ring-success/20' : 'text-muted-foreground'}`}>
                          <b>When on:</b> {f.on}
                        </p>
                        <p className={`rounded-md px-2 py-1 ${!isOn ? 'bg-muted text-foreground ring-1 ring-inset ring-border' : 'text-muted-foreground'}`}>
                          <b>When off:</b> {f.off}
                        </p>
                      </div>
                      {needs.length > 0 && (
                        <p className={`text-[11px] mt-1.5 ${blocked ? 'text-amber-600 dark:text-amber-400' : 'text-muted-foreground/80'}`}>
                          Needs: {needs.map((d) => LABELS[d] ?? d).join(', ')}
                          {blocked && ' — that is off, so this does nothing right now'}
                        </p>
                      )}
                    </div>
                  );
                })}
              </div>
            </div>
          ))}
        </div>
      )}

      {/* Own API (/settings/wallpaper): shown even when the switches above fail to load. */}
      <WallpaperCard />
    </div>
  );
}
