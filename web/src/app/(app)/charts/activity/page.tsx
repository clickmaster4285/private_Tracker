'use client';

import { BarChart3 } from 'lucide-react';
import EmptyState from '@/components/employees/EmptyState';

// No live-data backend for activity charts yet. Honest empty state instead of
// fabricated numbers (see AGENTS.md — no mock data shown as real).
export default function ActivityChart() {
  return (
    <div className="space-y-4 animate-fade-in">
      <h3 className="font-display font-bold text-lg text-foreground">Activity Charts</h3>
      <EmptyState
        icon={BarChart3}
        text="Activity charts aren't connected to live data yet. For real activity, use Employee Journey → Session Timeline and App Usage. This page will show live charts once the aggregation endpoint is built."
      />
    </div>
  );
}
