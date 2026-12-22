import type { ApiSong, LibraryPlaylist } from '#lib/api-client.ts';

export type PlaylistReorderBounds = { start: number; end: number };

export type PlaylistRowMoveCapabilities = {
  canMoveUp: boolean;
  canMoveDown: boolean;
  canMoveToTop: boolean;
};

export type PendingPlaylistOrder = {
  playlistId: number;
  songIds: number[];
};

export type ComputedPlaylistReorder = {
  /** Full displayed song order for optimistic UI rendering. */
  nextDisplayedIds: number[];
  /** Reorderable slice plus any unloaded `addedSongIds` in relative order for `PUT /songs`. */
  payloadSongIds: number[];
};

/**
 * Computes the half-open `[start, end)` range of currently rendered rows that can be reordered.
 * Custom playlists reorder all rendered rows (when at least 2 exist); synced playlists reorder
 * only their "Added here" tail (when at least 2 added rows are rendered). Returns `null` whenever
 * `enabled` is false (e.g. while a search query or non-custom sort is active).
 */
export function playlistReorderBounds(
  playlist: Pick<LibraryPlaylist, 'source' | 'addedSongIds'> | null,
  songs: ReadonlyArray<Pick<ApiSong, 'id'>>,
  visibleCount = songs.length,
  enabled = true
): PlaylistReorderBounds | null {
  if (!playlist || !enabled) return null;
  const end = Math.min(songs.length, visibleCount);
  if (!playlist.source) {
    return end >= 2 ? { start: 0, end } : null;
  }
  const added = new Set(playlist.addedSongIds);
  const start = songs.findIndex((song) => added.has(song.id));
  if (start < 0 || end - start < 2) return null;
  return { start, end };
}

/** Determines which single-pointer move actions apply to a row inside `bounds`. */
export function playlistRowMoveCapabilities(
  index: number,
  bounds: PlaylistReorderBounds | null
): PlaylistRowMoveCapabilities {
  if (!bounds || index < bounds.start || index >= bounds.end) {
    return { canMoveUp: false, canMoveDown: false, canMoveToTop: false };
  }
  return {
    canMoveUp: index > bounds.start,
    canMoveDown: index < bounds.end - 1,
    canMoveToTop: index > bounds.start
  };
}

/** Applies an optimistic order overlay to a playlist's resolved songs when it matches `playlistId`. */
export function applyPendingOrder<T extends Pick<ApiSong, 'id'>>(
  songs: readonly T[],
  pending: PendingPlaylistOrder | null,
  playlistId: number | null
): T[] {
  if (!pending || playlistId === null || pending.playlistId !== playlistId) {
    return [...songs];
  }
  const byId = new Map(songs.map((song) => [song.id, song]));
  const ordered: T[] = [];
  const seen = new Set<number>();
  for (const id of pending.songIds) {
    const song = byId.get(id);
    if (song && !seen.has(id)) {
      ordered.push(song);
      seen.add(id);
    }
  }
  for (const song of songs) {
    if (!seen.has(song.id)) {
      ordered.push(song);
    }
  }
  return ordered;
}

/**
 * Computes both the optimistic displayed order and the `PUT /api/playlists/{id}/songs` payload
 * after moving the row at `from` to `to` within `bounds`. Unloaded or unrendered `addedSongIds`
 * (e.g. paginated tail tracks or tracks removed from the library) are preserved in relative order.
 */
export function computePlaylistReorder(
  playlist: Pick<LibraryPlaylist, 'source' | 'addedSongIds'>,
  displayedSongs: ReadonlyArray<Pick<ApiSong, 'id'>>,
  from: number,
  to: number,
  bounds: PlaylistReorderBounds | null
): ComputedPlaylistReorder | null {
  if (!bounds) return null;
  if (
    from === to ||
    from < bounds.start ||
    from >= bounds.end ||
    to < bounds.start ||
    to >= bounds.end
  ) {
    return null;
  }

  const nextDisplayedIds = displayedSongs.map((song) => song.id);
  const [moved] = nextDisplayedIds.splice(from, 1);
  if (moved === undefined) return null;
  nextDisplayedIds.splice(to, 0, moved);

  const payloadSongIds = nextDisplayedIds.slice(bounds.start);
  const included = new Set(payloadSongIds);
  for (const id of playlist.addedSongIds) {
    if (!included.has(id)) {
      payloadSongIds.push(id);
      included.add(id);
    }
  }

  return { nextDisplayedIds, payloadSongIds };
}

export function formatPlaylistMoveAnnouncement(
  title: string,
  to: number,
  bounds: PlaylistReorderBounds
): string {
  return `${title}, moved to ${to - bounds.start + 1} of ${bounds.end - bounds.start}`;
}

export type PlaylistReorderQueueHooks = {
  setPending: (pending: PendingPlaylistOrder | null) => void;
  getPending: () => PendingPlaylistOrder | null;
  onError: (err: unknown) => void;
};

/**
 * Serializes overlapping playlist reorder requests while keeping optimistic state in sync with
 * the latest user action and reverting to server state if the latest request fails.
 */
export function createPlaylistReorderQueue(
  reorderFn: (playlistId: number, songIds: number[]) => Promise<unknown>,
  hooks: PlaylistReorderQueueHooks
) {
  let chain: Promise<void> = Promise.resolve();
  let seq = 0;

  return {
    enqueue(
      playlistId: number,
      nextDisplayedIds: number[],
      payloadSongIds: number[]
    ): Promise<void> {
      const currentSeq = ++seq;
      hooks.setPending({ playlistId, songIds: nextDisplayedIds });

      const run = async () => {
        try {
          await reorderFn(playlistId, payloadSongIds);
          if (seq === currentSeq && hooks.getPending()?.playlistId === playlistId) {
            hooks.setPending(null);
          }
        } catch (err) {
          if (seq === currentSeq && hooks.getPending()?.playlistId === playlistId) {
            hooks.setPending(null);
          }
          hooks.onError(err);
        }
      };

      chain = chain.then(run, run);
      return chain;
    }
  };
}
