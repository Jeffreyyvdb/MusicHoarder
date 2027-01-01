import type { QueuePreviewEntry } from '#lib/components/file-browser/now-playing/NowPlayingLayout.svelte';

export interface QueuePreviewSourceEntry {
  id: number;
  title: string;
  artist: string;
}

export interface BuildQueuePreviewOptions {
  enabled: boolean;
  wide: boolean;
  upNext: readonly QueuePreviewSourceEntry[];
  onSelect: (index: number) => void;
  repeatLoop?: readonly QueuePreviewSourceEntry[];
  onSelectRepeatLoop?: (index: number) => void;
  durationOf?: (id: number) => number | null | undefined;
}

/**
 * Projects upcoming queue entries for the MH-1 console LCD preview (5 entries on wide screens,
 * 3 on narrow screens), wrapping into `repeatLoop` under Repeat All when `upNext` runs short.
 */
export function buildQueuePreview({
  enabled,
  wide,
  upNext,
  onSelect,
  repeatLoop = [],
  onSelectRepeatLoop,
  durationOf
}: BuildQueuePreviewOptions): QueuePreviewEntry[] {
  if (!enabled) return [];
  const limit = wide ? 5 : 3;
  const toEntry = (
    entry: QueuePreviewSourceEntry,
    onSelectEntry: () => void
  ): QueuePreviewEntry => ({
    id: entry.id,
    title: entry.title,
    artist: entry.artist,
    durationSeconds: durationOf?.(entry.id),
    onSelect: onSelectEntry
  });
  const next = upNext.slice(0, limit).map((entry, index) => toEntry(entry, () => onSelect(index)));
  if (!onSelectRepeatLoop) return next;
  return next.concat(
    repeatLoop
      .slice(0, limit - next.length)
      .map((entry, index) => toEntry(entry, () => onSelectRepeatLoop(index)))
  );
}
