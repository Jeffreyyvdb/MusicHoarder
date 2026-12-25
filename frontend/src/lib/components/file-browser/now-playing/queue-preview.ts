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
  const entries: QueuePreviewEntry[] = upNext.slice(0, limit).map((entry, index) => ({
    id: entry.id,
    title: entry.title,
    artist: entry.artist,
    ...(durationOf ? { durationSeconds: durationOf(entry.id) } : {}),
    onSelect: () => onSelect(index)
  }));
  const remaining = limit - entries.length;
  if (remaining > 0 && repeatLoop.length > 0 && onSelectRepeatLoop) {
    for (let index = 0; index < Math.min(remaining, repeatLoop.length); index++) {
      const entry = repeatLoop[index];
      entries.push({
        id: entry.id,
        title: entry.title,
        artist: entry.artist,
        ...(durationOf ? { durationSeconds: durationOf(entry.id) } : {}),
        onSelect: () => onSelectRepeatLoop(index)
      });
    }
  }
  return entries;
}
