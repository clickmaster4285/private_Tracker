'use client'

import { useMemo } from 'react';
import { motion } from 'framer-motion';
import { Users, Monitor, AlertTriangle, CalendarCheck, Loader2 } from 'lucide-react';
import { BarChart, Bar, XAxis, YAxis, CartesianGrid, Tooltip, ResponsiveContainer } from 'recharts';
import { useQuery } from '@tanstack/react-query';
import StatsCard from '@/components/ui/StatsCard';
import { dashboardApi } from '@/lib/api';

export default function ExecutiveDashboard() {
  // Last 24h window; attendance inside the summary is resolved per-shift "today".
  const range = useMemo(() => {
    const to = new Date();
    const from = new Date(to.getTime() - 24 * 60 * 60 * 1000);
    return { from: from.toISOString(), to: to.toISOString() };
  }, []);

  const q = useQuery({
    queryKey: ['executive-dashboard', 'summary', range.from, range.to],
    queryFn: () => dashboardApi.summary({ from: range.from, to: range.to }),
    staleTime: 45_000,
  });

  const s = q.data;

  const versionData = useMemo(
    () =>
      (s?.devices.versions ?? [])
        .filter((v) => v.version)
        .slice(0, 8)
        .map((v) => ({ version: v.version, count: v.count })),
    [s],
  );

  if (q.isLoading) {
    return (
      <div className="flex items-center justify-center py-24 text-muted-foreground">
        <Loader2 className="w-5 h-5 animate-spin mr-2" /> Loading live metrics…
      </div>
    );
  }

  if (q.isError || !s) {
    return (
      <div className="bg-card rounded-xl border border-border p-8 text-center text-muted-foreground animate-fade-in">
        Could not load dashboard metrics. {q.isError ? 'The server returned an error.' : ''}
        <div className="mt-3">
          <button
            onClick={() => q.refetch()}
            className="text-sm font-medium text-primary hover:underline"
          >
            Retry
          </button>
        </div>
      </div>
    );
  }

  return (
    <div className="space-y-6 animate-fade-in">
      <div className="grid grid-cols-1 sm:grid-cols-2 xl:grid-cols-4 gap-4">
        <StatsCard
          title="Employees Tracked"
          value={`${s.employees.tracked} / ${s.employees.total}`}
          icon={Users}
          subtitle={`${s.employees.untracked} untracked`}
          delay={0.05}
        />
        <StatsCard
          title="PCs Online"
          value={`${s.machines.online} / ${s.machines.total}`}
          icon={Monitor}
          subtitle={`${s.machines.offline} offline · ${s.machines.updating} updating`}
          delay={0.1}
        />
        <StatsCard
          title="Open Alerts"
          value={s.alerts.open}
          icon={AlertTriangle}
          subtitle={`${s.alerts.critical} critical · ${s.alerts.high} high`}
          subtitleColor={s.alerts.critical > 0 ? 'text-destructive' : undefined}
          delay={0.15}
        />
        <StatsCard
          title="Present Today"
          value={`${s.attendance.present} / ${s.attendance.total}`}
          icon={CalendarCheck}
          subtitle={`${s.attendance.late} late · ${s.attendance.absent} absent`}
          delay={0.2}
        />
      </div>

      <motion.div
        initial={{ opacity: 0, y: 10 }}
        animate={{ opacity: 1, y: 0 }}
        transition={{ delay: 0.25 }}
        className="bg-card rounded-xl border border-border p-5"
      >
        <h3 className="font-display font-bold text-foreground mb-1">Agent Version Distribution</h3>
        <p className="text-xs text-muted-foreground mb-4">
          Tracker build spread across registered devices — wide spread means fragmented rollout.
        </p>
        <div className="h-[300px]">
          {versionData.length === 0 ? (
            <div className="h-full flex items-center justify-center text-sm text-muted-foreground">
              No agent version data reported yet.
            </div>
          ) : (
            <ResponsiveContainer width="100%" height="100%">
              <BarChart data={versionData} layout="vertical">
                <CartesianGrid strokeDasharray="3 3" stroke="hsl(var(--border))" />
                <XAxis type="number" allowDecimals={false} stroke="hsl(var(--muted-foreground))" fontSize={12} />
                <YAxis dataKey="version" type="category" stroke="hsl(var(--muted-foreground))" fontSize={12} width={100} />
                <Tooltip
                  contentStyle={{
                    backgroundColor: 'hsl(var(--card))',
                    border: '1px solid hsl(var(--border))',
                    borderRadius: '0.5rem',
                  }}
                />
                <Bar dataKey="count" fill="hsl(var(--primary))" radius={[0, 4, 4, 0]} />
              </BarChart>
            </ResponsiveContainer>
          )}
        </div>
      </motion.div>
    </div>
  );
}
