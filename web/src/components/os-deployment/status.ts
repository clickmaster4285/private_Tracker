// Status chip / live-activity colours shared by the OS Deployment pages.
import type { OsDeployPc, OsDeployStatus } from '@/lib/api';

export const STATUS: Record<OsDeployStatus, { label: string; cls: string }> = {
  waiting: { label: 'Waiting for approval', cls: 'bg-warning/15 text-warning' },
  approved: { label: 'Starting install…', cls: 'bg-primary/15 text-primary' },
  installing: { label: 'Installing Windows…', cls: 'bg-primary/15 text-primary' },
  windows_ready: { label: 'Windows ready, installing tracker…', cls: 'bg-primary/15 text-primary' },
  installed: { label: 'Installed', cls: 'bg-success/15 text-success' },
  failed: { label: 'Failed', cls: 'bg-destructive/15 text-destructive' },
  ignored: { label: 'Ignored', cls: 'bg-muted text-muted-foreground' },
};

// What the status chip says: the tracker reporting in beats the stored approval state
// ("Install again" leaves an installed PC "approved", which read as "Starting install…").
export function statusOf(p: OsDeployPc): { label: string; cls: string } {
  if (p.trackerVersion) {
    return p.trackerOnline
      ? { label: 'Installed · tracker online', cls: 'bg-success/15 text-success' }
      : { label: 'Installed · tracker offline', cls: 'bg-muted text-muted-foreground' };
  }
  if (p.status === 'approved') {
    if (p.activityTone === 'warn') return { label: 'Stopped: needs a restart', cls: 'bg-warning/15 text-warning' };
    if (p.stage === 'dhcp') return { label: 'Approved: waiting for the PC', cls: 'bg-primary/15 text-primary' };
    return { label: 'Starting Windows Setup…', cls: 'bg-primary/15 text-primary' };
  }
  return STATUS[p.status] ?? STATUS.waiting;
}

export const TONE: Record<OsDeployPc['activityTone'], string> = {
  active: 'text-primary',
  ok: 'text-success',
  warn: 'text-warning',
  idle: 'text-muted-foreground',
};
