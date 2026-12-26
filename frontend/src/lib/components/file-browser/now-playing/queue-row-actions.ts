import { isCatalogSong, isCatalogSongId } from '#lib/catalog-song.ts';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';

/** Matches `PlaylistsEndpoints.MaxSongsPerRequest` on the API. */
export const MAX_PLAYLIST_SONGS_PER_REQUEST = 1000;

export type QueueSectionBounds = { start: number; end: number };

export type QueuePlaylistSelection = {
  songIds: number[];
  skippedCount: number;
  truncatedCount: number;
};

export type QueueRowMoveCapabilities = {
  canMoveUp: boolean;
  canMoveDown: boolean;
  canMoveToTop: boolean;
};

function isSaveableLibrarySong(song: PlayerSong): boolean {
  return !song.standIn && !isCatalogSong(song) && !isCatalogSongId(song.id) && song.id > 0;
}

/** Fast check for whether the active queue has at least one saveable library song. */
export function hasSaveableQueueSong(
  currentSong: PlayerSong | null,
  getUpNext: () => readonly PlayerSong[]
): boolean {
  if (currentSong && isSaveableLibrarySong(currentSong)) return true;
  for (const song of getUpNext()) {
    if (isSaveableLibrarySong(song)) return true;
  }
  return false;
}

/**
 * Collects ordered, deduplicated library song IDs from the active playback queue
 * (`currentSong` followed by `upNext`), excluding catalog tracks and unhydrated stand-ins
 * and capping at `maxSongs` (1,000 by default to match `POST /api/playlists`).
 */
export function collectQueuePlaylistSongIds(
  currentSong: PlayerSong | null,
  upNext: readonly PlayerSong[],
  maxSongs = MAX_PLAYLIST_SONGS_PER_REQUEST
): QueuePlaylistSelection {
  const songIds: number[] = [];
  const seen = new Set<number>();
  let skippedCount = 0;
  let truncatedCount = 0;

  const visit = (song: PlayerSong) => {
    if (!isSaveableLibrarySong(song)) {
      skippedCount += 1;
      return;
    }
    if (seen.has(song.id)) return;
    seen.add(song.id);
    if (songIds.length >= maxSongs) {
      truncatedCount += 1;
      return;
    }
    songIds.push(song.id);
  };

  if (currentSong) visit(currentSong);
  for (const song of upNext) visit(song);

  return { songIds, skippedCount, truncatedCount };
}

export function formatSaveQueueDescription(selection: QueuePlaylistSelection): string {
  const count = selection.songIds.length;
  const countLabel = `${count.toLocaleString()} ${count === 1 ? 'song' : 'songs'}`;
  const notes: string[] = [];
  if (selection.truncatedCount > 0) {
    notes.push(
      `${selection.truncatedCount.toLocaleString()} more over the ${MAX_PLAYLIST_SONGS_PER_REQUEST.toLocaleString()}-song limit`
    );
  }
  if (selection.skippedCount > 0) {
    notes.push(
      `${selection.skippedCount.toLocaleString()} non-library ${selection.skippedCount === 1 ? 'track' : 'tracks'} skipped`
    );
  }
  if (notes.length === 0) {
    return `${countLabel} from your current queue will be saved in order.`;
  }
  const prefix = selection.truncatedCount > 0 ? `First ${countLabel}` : countLabel;
  return `${prefix} from your current queue will be saved in order (${notes.join(', ')}).`;
}

/** Determines which single-pointer move actions apply to a row inside its queue section. */
export function queueRowMoveCapabilities(
  pos: number,
  section: QueueSectionBounds
): QueueRowMoveCapabilities {
  return {
    canMoveUp: pos > section.start,
    canMoveDown: pos < section.end - 1,
    canMoveToTop: pos > section.start
  };
}

export function formatQueueMoveAnnouncement(
  title: string,
  to: number,
  section: QueueSectionBounds
): string {
  return `${title}, moved to ${to - section.start + 1} of ${section.end - section.start}`;
}

export function formatQueueRemoveAnnouncement(title: string): string {
  return `${title} removed from the queue`;
}

export function formatQueueClearAnnouncement(count: number): string {
  return `Cleared ${count} ${count === 1 ? 'song' : 'songs'} from the queue`;
}

export function formatQueueRestoreAnnouncement(count: number): string {
  return `Restored ${count} ${count === 1 ? 'song' : 'songs'} to the queue`;
}
