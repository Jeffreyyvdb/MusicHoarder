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
  durationOf?: (id: number) => number | null | undefined;
}

/**
 * Projects upcoming queue entries for the MH-1 console LCD preview (5 entries on wide screens,
 * 3 on narrow screens).
 */
export function buildQueuePreview({
  enabled,
  wide,
  upNext,
  onSelect,
  durationOf
}: BuildQueuePreviewOptions): QueuePreviewEntry[] {
  if (!enabled || upNext.length === 0) return [];
  return upNext.slice(0, wide ? 5 : 3).map((entry, index) => ({
    id: entry.id,
    title: entry.title,
    artist: entry.artist,
    ...(durationOf ? { durationSeconds: durationOf(entry.id) } : {}),
    onSelect: () => onSelect(index)
  }));
}
