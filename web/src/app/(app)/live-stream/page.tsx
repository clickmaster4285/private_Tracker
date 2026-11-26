'use client';

import { Suspense, useEffect, useMemo, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { ExternalLink, Loader2, PanelLeftClose, PanelLeftOpen } from 'lucide-react';
import { liveStreamApi, type LiveStreamEmployee } from '@/lib/api';
import { useUrlQueryState } from '@/hooks/use-url-query-state';
import { LiveStreamEmployeeSidebar } from '@/components/live-stream/LiveStreamEmployeeSidebar';
import { LiveStreamPreviewGrid } from '@/components/live-stream/LiveStreamPreviewGrid';
import {
  LIVE_STREAM_MAX_TILES,
  parseLiveStreamIds,
  toggleLiveStreamId,
} from '@/components/live-stream/live-stream-selection';

export default function LiveStreamPage() {
  return (
    <Suspense
      fallback={
        <div className="flex items-center justify-center min-h-[400px]">
          <Loader2 className="w-8 h-8 animate-spin text-primary" />
        </div>
      }
    >
      <LiveStreamInner />
    </Suspense>
  );
}

function LiveStreamInner() {
  const [filters, setFilters] = useUrlQueryState(
    { ids: {}, q: {}, wide: {} },
    { ids: '', q: '', wide: '' },
    { debounceMs: 0, history: 'replace' },
  );
  const [searchInput, setSearchInput] = useState(filters.q);
  useEffect(() => {
    const t = setTimeout(() => {
      if (searchInput !== filters.q) setFilters({ q: searchInput });
    }, 400);
    return () => clearTimeout(t);
  }, [searchInput, filters.q, setFilters]);
  useEffect(() => {
    setSearchInput(filters.q);
  }, [filters.q]);

  const selectedIds = useMemo(
    () => parseLiveStreamIds(filters.ids),
    [filters.ids],
  );

  const { data, isLoading, isError } = useQuery({
    // Bound fleet poll: prefer online agents first (server truncates with limit).
    queryKey: ['live-stream-employees', { onlineOnly: true, limit: 200 }],
    queryFn: () => liveStreamApi.employees({ onlineOnly: true, limit: 200 }),
    // Shared queryKey with theater — same-tab components dedupe. staleTime avoids
    // back-to-back fetches when both mounts share the cache window.
    refetchInterval: 2_000,
    staleTime: 1_000,
  });

  const employees = useMemo(() => {
    const list = data?.data ?? [];
    const q = filters.q.trim().toLowerCase();
    const filtered = q
      ? list.filter(
          (e) =>
            e.name.toLowerCase().includes(q) ||
            e.employeeId.toLowerCase().includes(q) ||
            (e.department || '').toLowerCase().includes(q),
        )
      : list;
    return [...filtered].sort((a, b) => {
      if (a.online !== b.online) return a.online ? -1 : 1;
      return a.name.localeCompare(b.name);
    });
  }, [data?.data, filters.q]);

  const byId = useMemo(() => {
    const m = new Map<string, LiveStreamEmployee>();
    for (const e of data?.data ?? []) m.set(e.employeeId, e);
    return m;
  }, [data?.data]);

  const toggleEmployee = (employeeId: string) => {
    setFilters({ ids: toggleLiveStreamId(selectedIds, employeeId).join(',') });
  };

  const removeEmployee = (employeeId: string) => {
    setFilters({ ids: selectedIds.filter((id) => id !== employeeId).join(',') });
  };

  const openTheater = () => {
    const params = new URLSearchParams();
    if (selectedIds.length) params.set('ids', selectedIds.join(','));
    if (filters.q.trim()) params.set('q', filters.q.trim());
    const qs = params.toString();
    window.open(
      `/live-stream/theater${qs ? `?${qs}` : ''}`,
      '_blank',
      'noopener,noreferrer',
    );
  };

  const tileCount = selectedIds.length;
  // Big view: hide the employee list so the screen uses the whole width (kept in the URL).
  const wide = filters.wide === '1';

  return (
    <div className={`flex h-[calc(100vh-6rem)] min-h-[480px] animate-fade-in ${wide ? 'gap-0' : 'gap-4'}`}>
      {!wide && (
      <LiveStreamEmployeeSidebar
        employees={employees}
        selectedIds={selectedIds}
        maxTiles={LIVE_STREAM_MAX_TILES}
        searchInput={searchInput}
        onSearchChange={setSearchInput}
        isLoading={isLoading}
        isError={isError}
        onToggle={toggleEmployee}
      />
      )}

      <section className="flex-1 bg-card rounded-xl border border-border flex flex-col overflow-hidden min-w-0">
        <div className="px-3 py-2 border-b border-border flex items-center justify-between gap-3">
          <div className="flex items-center gap-2 min-w-0">
          <button
            type="button"
            onClick={() => setFilters({ wide: wide ? '' : '1' })}
            className="inline-flex items-center gap-1.5 rounded-md px-2 py-1 text-xs text-muted-foreground hover:text-primary hover:bg-muted/60 transition-colors"
            title={wide ? 'Show the employee list' : 'Hide the employee list for a bigger screen'}
          >
            {wide ? <PanelLeftOpen className="w-4 h-4" /> : <PanelLeftClose className="w-4 h-4" />}
            <span>{wide ? 'Show list' : 'Hide list (bigger view)'}</span>
          </button>
          <p className="text-sm text-muted-foreground truncate">
            {tileCount === 0
              ? 'Select employees to open live WebRTC previews'
              : `Watching ${tileCount} employee${tileCount === 1 ? '' : 's'} · double-click a screen for full screen`}
          </p>
          </div>
          <button
            type="button"
            onClick={openTheater}
            disabled={tileCount === 0}
            className="inline-flex items-center gap-1.5 rounded-md px-2 py-1 text-xs text-muted-foreground hover:text-primary hover:bg-muted/60 transition-colors disabled:opacity-40 disabled:pointer-events-none"
            title="Open selected screens in a new tab"
          >
            <ExternalLink className="w-4 h-4" />
            <span className="hidden sm:inline">Open theater</span>
          </button>
        </div>

        <LiveStreamPreviewGrid
          selectedIds={selectedIds}
          byId={byId}
          maxTiles={LIVE_STREAM_MAX_TILES}
          onRemove={removeEmployee}
        />
      </section>
    </div>
  );
}
