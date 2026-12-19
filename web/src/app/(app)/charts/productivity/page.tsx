'use client';

import { BarChart3 } from 'lucide-react';
import EmptyState from '@/components/employees/EmptyState';

// No live-data backend for productivity charts yet. Honest empty state instead of
// fabricated department scores (see AGENTS.md — no mock data shown as real).
export default function ProductivityChart() {
  return (
    <div className="space-y-4 animate-fade-in">
      <h3 className="font-display font-bold text-lg text-foreground">Productivity Charts</h3>
      <EmptyState
        icon={BarChart3}
        text="Productivity charts aren't connected to live data yet. App and website classification lives under Configuration → Applications / Websites. This page will show live charts once the productivity aggregation endpoint is built."
      />
    </div>
  );
}
