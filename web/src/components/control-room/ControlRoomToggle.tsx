'use client';

import { MonitorPlay } from 'lucide-react';

/**
 * Center-of-navbar switch. Off (in the app): enters the control room. On (in the control
 * room): leaves it. `watching` shows how many seats are taken, e.g. "1/2".
 */
export function ControlRoomToggle({
  active,
  onToggle,
  watching,
}: {
  active: boolean;
  onToggle: () => void;
  watching?: string;
}) {
  return (
    <button
      type="button"
      role="switch"
      aria-checked={active}
      onClick={onToggle}
      title={active ? 'Leave the control room' : 'Enter the control room'}
      className={`flex items-center gap-2 rounded-full border px-3 py-1.5 text-xs font-semibold transition-colors ${
        active
          ? 'border-emerald-500/60 bg-emerald-500/15 text-emerald-400 hover:bg-emerald-500/25'
          : 'border-border bg-muted text-foreground hover:bg-muted/70'
      }`}
    >
      <MonitorPlay className="w-4 h-4" />
      <span className="hidden sm:inline">Control Room</span>
      <span
        className={`relative inline-flex h-4 w-7 items-center rounded-full transition-colors ${
          active ? 'bg-emerald-500' : 'bg-muted-foreground/40'
        }`}
      >
        <span
          className={`inline-block h-3 w-3 rounded-full bg-white shadow transition-transform ${
            active ? 'translate-x-3.5' : 'translate-x-0.5'
          }`}
        />
      </span>
      {watching && <span className="tabular-nums font-normal opacity-70">{watching}</span>}
    </button>
  );
}
