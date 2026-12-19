'use client';

import { FileBarChart } from 'lucide-react';
import EmptyState from '@/components/employees/EmptyState';

// No report-builder backend yet. Honest empty state instead of fabricated figures
// (see AGENTS.md — no mock data shown as real).
export default function ReportsPage() {
  return (
    <div className="space-y-4 animate-fade-in">
      <h3 className="font-display font-bold text-lg text-foreground">Reports &amp; Analytics</h3>
      <EmptyState
        icon={FileBarChart}
        text="The report builder isn't connected to live data yet. For real records use the Audit Log, Attendance, and Employee Journey pages, or export from Employees. Scheduled reports will appear here once the reporting endpoint is built."
      />
    </div>
  );
}
