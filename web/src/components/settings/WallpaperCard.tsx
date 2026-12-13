'use client';

// "Desktop wallpaper" card on Settings → Runtime Policies: one picture for every Windows PC
// (every account, administrators included; people cannot change it). The server checks the
// picture again; PCs download it with their own machine token and report back per PC.

import { useRef, useState, type CSSProperties, type DragEvent } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { ImageOff, ImagePlus, Loader2, RefreshCw, Trash2, TriangleAlert, Wallpaper } from 'lucide-react';
import { toast } from 'sonner';
import { Button } from '@/components/ui/button';
import {
  AlertDialog,
  AlertDialogAction,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from '@/components/ui/alert-dialog';
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/components/ui/select';
import { ApiError, wallpaperApi, type OrgWallpaper, type WallpaperStyle } from '@/lib/api';
import { formatDateTime } from '@/lib/format';

const QUERY_KEY = ['org-wallpaper'];
/** Same limit as the server default (WALLPAPER_MAX_UPLOAD_BYTES); the server checks again. */
const MAX_BYTES = 10 * 1024 * 1024;
const ACCEPT = 'image/jpeg,image/png';

const STYLES: { value: WallpaperStyle; label: string; hint: string }[] = [
  { value: 'stretch', label: 'Stretch (recommended)', hint: 'Full screen and full picture — nothing cut; may look a little stretched.' },
  { value: 'fit', label: 'Fit', hint: 'The whole picture is visible; bars may show at the sides.' },
  { value: 'fill', label: 'Fill', hint: 'Covers the whole screen; edges may be cut off.' },
  { value: 'center', label: 'Center', hint: 'Original size in the middle of the screen.' },
  { value: 'tile', label: 'Tile', hint: 'Repeated across the screen.' },
  { value: 'span', label: 'Span', hint: 'One picture across all monitors.' },
];

/** CSS that matches how Windows paints each wallpaper style on a 16:9 desktop. */
function previewStyle(style: WallpaperStyle, src: string): {
  useImg: boolean;
  imgClass: string;
  boxStyle?: CSSProperties;
} {
  switch (style) {
    case 'stretch':
      // Full frame, full picture — may distort (WallpaperStyle=2).
      return { useImg: true, imgClass: 'absolute inset-0 h-full w-full object-fill' };
    case 'fit':
      // Whole picture visible; letterbox bars (WallpaperStyle=6).
      return { useImg: true, imgClass: 'absolute inset-0 h-full w-full object-contain' };
    case 'fill':
      // Cover screen; edges may crop (WallpaperStyle=10).
      return { useImg: true, imgClass: 'absolute inset-0 h-full w-full object-cover' };
    case 'span':
      // Same as fill on one monitor preview.
      return { useImg: true, imgClass: 'absolute inset-0 h-full w-full object-cover' };
    case 'center':
      // Natural size, centered; desktop shows around it.
      return {
        useImg: true,
        imgClass: 'absolute left-1/2 top-1/2 max-h-[70%] max-w-[70%] -translate-x-1/2 -translate-y-1/2 object-contain',
      };
    case 'tile':
      // Repeated across the desktop (TileWallpaper=1).
      return {
        useImg: false,
        imgClass: '',
        boxStyle: {
          backgroundImage: `url(${src})`,
          backgroundRepeat: 'repeat',
          backgroundPosition: 'top left',
          backgroundSize: 'auto',
        },
      };
    default:
      return { useImg: true, imgClass: 'absolute inset-0 h-full w-full object-fill' };
  }
}

function formatBytes(n: number): string {
  if (n >= 1024 * 1024) return `${(n / (1024 * 1024)).toFixed(1)} MB`;
  if (n >= 1024) return `${Math.round(n / 1024)} KB`;
  return `${n} bytes`;
}

function errorText(e: unknown): string {
  if (e instanceof ApiError && e.status === 403) return "You don't have permission to change the wallpaper";
  if (e instanceof Error) return e.message;
  return 'Request failed';
}

/** Client-side check before uploading (type + size). Returns an error text or ''. */
function checkFile(file: File): string {
  const typeOk =
    file.type === 'image/jpeg' ||
    file.type === 'image/png' ||
    (file.type === '' && /\.(jpe?g|png)$/i.test(file.name));
  if (!typeOk) return 'Use a JPG or PNG picture';
  if (file.size > MAX_BYTES) return 'The picture is larger than 10 MB — choose a smaller one';
  if (file.size === 0) return 'The file is empty';
  return '';
}

export function WallpaperCard() {
  const qc = useQueryClient();
  const inputRef = useRef<HTMLInputElement>(null);
  const [dragOver, setDragOver] = useState(false);
  const [confirmRemove, setConfirmRemove] = useState(false);
  const [brokenPreview, setBrokenPreview] = useState('');

  const { data, isLoading, error } = useQuery({
    queryKey: QUERY_KEY,
    queryFn: wallpaperApi.get,
    // While PCs are still applying it, refresh the "Applied on N of M PCs" line.
    refetchInterval: (q) =>
      q.state.data?.active && q.state.data.appliedPcs < q.state.data.totalPcs ? 10_000 : false,
  });

  const saved = (resp: OrgWallpaper | undefined, title: string, description: string) => {
    if (resp) qc.setQueryData(QUERY_KEY, resp);
    toast.success(title, { description });
  };

  const upload = useMutation({
    // Replacing keeps the style that is set now.
    mutationFn: (file: File) => wallpaperApi.upload(file, data?.active ? data.style : 'stretch'),
    onSuccess: (resp) => saved(resp, 'Wallpaper published', 'PCs apply it within seconds.'),
    onError: (e) => toast.error('Upload failed', { description: errorText(e) }),
  });
  const style = useMutation({
    mutationFn: (s: WallpaperStyle) => wallpaperApi.setStyle(s),
    // Preview updates at once so the admin sees the PC view before the round-trip finishes.
    onMutate: async (next) => {
      await qc.cancelQueries({ queryKey: QUERY_KEY });
      const prev = qc.getQueryData<OrgWallpaper>(QUERY_KEY);
      if (prev?.active) qc.setQueryData(QUERY_KEY, { ...prev, style: next });
      return { prev };
    },
    onSuccess: (resp) => saved(resp, 'Wallpaper published', 'PCs apply it within seconds.'),
    onError: (e, _next, ctx) => {
      if (ctx?.prev) qc.setQueryData(QUERY_KEY, ctx.prev);
      toast.error('Could not change the style', { description: errorText(e) });
    },
  });
  const remove = useMutation({
    mutationFn: () => wallpaperApi.remove(),
    onSuccess: (resp) => {
      setConfirmRemove(false);
      saved(resp, 'Wallpaper removed', 'Each account gets back the wallpaper it had before.');
    },
    onError: (e) => toast.error('Could not remove the wallpaper', { description: errorText(e) }),
  });
  const busy = upload.isPending || style.isPending || remove.isPending;

  const pick = (file: File | null | undefined) => {
    if (!file || busy) return;
    const problem = checkFile(file);
    if (problem) {
      toast.error(problem);
      return;
    }
    upload.mutate(file);
  };

  const dropProps = {
    onDragOver: (e: DragEvent) => {
      e.preventDefault();
      if (!busy) setDragOver(true);
    },
    onDragLeave: () => setDragOver(false),
    onDrop: (e: DragEvent) => {
      e.preventDefault();
      setDragOver(false);
      pick(e.dataTransfer.files?.[0]);
    },
  };

  const active = !!data?.active;
  const offline = data ? Math.max(0, data.totalPcs - data.onlinePcs) : 0;
  const styleHint = STYLES.find((s) => s.value === data?.style)?.hint;

  return (
    <div className="bg-card rounded-xl border border-border p-6 space-y-4">
      <div className="flex items-start justify-between gap-4">
        <div className="min-w-0">
          <h3 className="font-display font-semibold text-foreground flex items-center gap-2">
            <Wallpaper className="w-4 h-4 text-muted-foreground" /> Desktop wallpaper
          </h3>
          <p className="text-xs text-muted-foreground mt-1">
            One desktop picture for every Windows PC. It stays on when restrictions are removed for an
            employee or a Windows administrator is signed in.
          </p>
        </div>
        {busy && (
          <div className="flex items-center gap-2 text-sm text-muted-foreground shrink-0">
            <Loader2 className="w-4 h-4 animate-spin" />
            {upload.isPending ? 'Uploading…' : remove.isPending ? 'Removing…' : 'Saving…'}
          </div>
        )}
      </div>

      <input
        ref={inputRef}
        type="file"
        accept={ACCEPT}
        className="hidden"
        onChange={(e) => {
          pick(e.target.files?.[0]);
          e.target.value = ''; // the same file can be chosen again
        }}
      />

      {isLoading && (
        <div className="flex items-center gap-2 text-sm text-muted-foreground py-8 justify-center">
          <Loader2 className="w-4 h-4 animate-spin" /> Loading…
        </div>
      )}
      {error && !data && (
        <p className="text-sm text-destructive">
          {error instanceof ApiError && error.status === 403
            ? "You don't have permission to change the wallpaper."
            : 'Could not load the wallpaper. Restart the API after migration 104 if this is the first run.'}
        </p>
      )}

      {data && !active && (
        <div
          {...dropProps}
          className={`rounded-xl border-2 border-dashed p-8 flex flex-col items-center text-center gap-3 transition-colors ${
            dragOver ? 'border-primary bg-primary/5' : 'border-border bg-muted/20'
          }`}
        >
          <ImagePlus className="w-10 h-10 text-muted-foreground" />
          <p className="text-sm text-muted-foreground max-w-xl">
            One picture for every Windows PC — every account, administrators included. People cannot
            change it. JPG or PNG, at least 640×480, up to 10 MB.
          </p>
          <Button onClick={() => inputRef.current?.click()} disabled={busy}>
            {upload.isPending ? <Loader2 className="w-4 h-4 mr-2 animate-spin" /> : <ImagePlus className="w-4 h-4 mr-2" />}
            Choose picture
          </Button>
          <p className="text-[11px] text-muted-foreground">or drop a picture here</p>
        </div>
      )}

      {data && active && (
        <div className="grid grid-cols-1 lg:grid-cols-[minmax(0,1fr)_minmax(0,1fr)] gap-6">
          <div className="space-y-2 min-w-0">
            <div className="flex items-baseline justify-between gap-2">
              <p className="text-sm font-semibold text-foreground">How it looks on the PC</p>
              <p className="text-[11px] text-muted-foreground truncate">
                {STYLES.find((s) => s.value === data.style)?.label ?? data.style}
              </p>
            </div>
            {/* 16:9 monitor frame — paints the same way Windows does for the chosen style. */}
            <div
              {...dropProps}
              className={`relative rounded-lg overflow-hidden border bg-[#1a1a1a] ${
                dragOver ? 'border-primary ring-2 ring-primary/30' : 'border-border'
              }`}
              title="Drop a picture here to replace it"
            >
              {data.fileMissing || brokenPreview === data.sha256 ? (
                <div className="aspect-video w-full flex flex-col items-center justify-center gap-2 bg-muted/40 text-muted-foreground">
                  <ImageOff className="w-8 h-8" />
                  <span className="text-xs">Preview not available</span>
                </div>
              ) : (
                (() => {
                  const src = wallpaperApi.imageSrc(data.sha256);
                  const prev = previewStyle(data.style, src);
                  return (
                    <div
                      key={`${data.sha256}-${data.style}`}
                      className="relative aspect-video w-full"
                      style={prev.boxStyle}
                    >
                      {prev.useImg && (
                        // eslint-disable-next-line @next/next/no-img-element -- served by the API with the login cookie
                        <img
                          src={src}
                          alt="Desktop wallpaper as it appears on PCs"
                          className={prev.imgClass}
                          onError={() => setBrokenPreview(data.sha256)}
                        />
                      )}
                    </div>
                  );
                })()
              )}
            </div>
            <p className="text-[11px] text-muted-foreground">
              Same view employees see after apply. Change the style below to compare.
            </p>
          </div>

          <div className="space-y-4 min-w-0">
            {data.fileMissing && (
              <div className="rounded-lg border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm text-destructive flex gap-2">
                <TriangleAlert className="w-4 h-4 shrink-0 mt-0.5" />
                The picture file is missing on the server — upload it again.
              </div>
            )}

            <div>
              {data.originalName && (
                <p className="text-sm font-medium text-foreground truncate" title={data.originalName}>
                  {data.originalName}
                </p>
              )}
              <p className="text-xs text-muted-foreground mt-0.5">
                {data.width}×{data.height} · {formatBytes(data.bytes)} · updated {formatDateTime(data.updatedAt)}
                {data.updatedByName ? ` by ${data.updatedByName}` : ''}
              </p>
            </div>

            <div className="space-y-1.5">
              <p className="text-sm font-semibold text-foreground">
                Applied on {data.appliedPcs} of {data.totalPcs} PC{data.totalPcs === 1 ? '' : 's'}
              </p>
              <div className="flex flex-wrap gap-1.5 text-[11px]">
                {data.failedPcs > 0 && (
                  <span className="px-2 py-0.5 rounded-full bg-destructive/10 text-destructive">
                    {data.failedPcs} failed
                  </span>
                )}
                {data.notSupportedPcs > 0 && (
                  <span className="px-2 py-0.5 rounded-full bg-amber-500/15 text-amber-700 dark:text-amber-400">
                    {data.notSupportedPcs} need tracker 0.0.20+
                  </span>
                )}
                {offline > 0 && (
                  <span className="px-2 py-0.5 rounded-full bg-muted text-muted-foreground">{offline} offline</span>
                )}
              </div>
              {data.failedPcs > 0 && (
                <p className="text-[11px] text-muted-foreground">
                  Device Specs → PCs → open a PC to see why (Status on the PC → Desktop wallpaper).
                </p>
              )}
            </div>

            <div className="space-y-1.5">
              <p className="text-sm font-semibold text-foreground">How it fits the screen</p>
              <Select
                value={data.style}
                onValueChange={(v) => {
                  if (v !== data.style) style.mutate(v as WallpaperStyle);
                }}
                disabled={busy}
              >
                <SelectTrigger className="w-full sm:w-[240px] h-9">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  {STYLES.map((s) => (
                    <SelectItem key={s.value} value={s.value}>
                      {s.label}
                    </SelectItem>
                  ))}
                </SelectContent>
              </Select>
              {styleHint && <p className="text-[11px] text-muted-foreground">{styleHint}</p>}
            </div>

            <div className="flex flex-wrap gap-2 pt-1">
              <Button variant="outline" onClick={() => inputRef.current?.click()} disabled={busy}>
                {upload.isPending ? <Loader2 className="w-4 h-4 mr-2 animate-spin" /> : <RefreshCw className="w-4 h-4 mr-2" />}
                Replace picture
              </Button>
              <Button
                variant="outline"
                className="text-destructive hover:text-destructive"
                onClick={() => setConfirmRemove(true)}
                disabled={busy}
              >
                <Trash2 className="w-4 h-4 mr-2" /> Remove
              </Button>
            </div>
          </div>
        </div>
      )}

      <AlertDialog open={confirmRemove} onOpenChange={(open) => !remove.isPending && setConfirmRemove(open)}>
        <AlertDialogContent>
          <AlertDialogHeader>
            <AlertDialogTitle>Remove the desktop wallpaper?</AlertDialogTitle>
            <AlertDialogDescription>
              Remove the wallpaper from every PC? Each account gets back the wallpaper it had before.
            </AlertDialogDescription>
          </AlertDialogHeader>
          <AlertDialogFooter>
            <AlertDialogCancel disabled={remove.isPending}>Cancel</AlertDialogCancel>
            <AlertDialogAction
              onClick={(e) => {
                e.preventDefault(); // stay open until the server answers
                remove.mutate();
              }}
              disabled={remove.isPending}
              className="bg-destructive text-destructive-foreground hover:bg-destructive/90"
            >
              {remove.isPending && <Loader2 className="w-4 h-4 mr-2 animate-spin" />}
              Remove from every PC
            </AlertDialogAction>
          </AlertDialogFooter>
        </AlertDialogContent>
      </AlertDialog>
    </div>
  );
}
