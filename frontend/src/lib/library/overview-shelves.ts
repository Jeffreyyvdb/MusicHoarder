import { baseSongLikedAt, seededOrder, topSongsByRecentlyLiked } from '#lib/api/album-order.ts';
import type { LibraryPlaylist } from '#lib/api/playlists.ts';
import { songLikedTime, type AlbumSummary, type ApiSong } from '#lib/api/songs.ts';
import {
  compareLibraryItems,
  type LibraryCollectionItem,
  type LibraryFeedBase,
  type PlayStatsOverlay
} from '#lib/library-feed.ts';

/**
 * Pure base-index + O(delta) live-overlay helpers for the Home overview (`/overview`) shelves.
 *
 * Structural base indexes derive only from server-fetched rows (`builtSongs`, `allAlbums`,
 * `LibraryFeedBase`, and daily `seed`), while heart taps (`likeOverrides`) and track plays
 * (`playsShown`) run lightweight overlay passes over the precomputed indexes in near-constant time.
 */

export type LikeOverridesOverlay = ReadonlyMap<number, string | null>;

export type PlayableCollectionItem = Extract<LibraryCollectionItem, { kind: 'album' | 'playlist' }>;

export type QuickResumeTile =
  | { kind: 'liked'; id: string; title: string; href: string }
  | { kind: 'local'; id: string; title: string; href: string; needsReview: number }
  | { kind: 'playlist'; id: string; title: string; href: string; playlist: LibraryPlaylist }
  | { kind: 'album'; id: string; title: string; href: string; album: AlbumSummary };

type RankedLikedSong = {
  song: ApiSong;
  at: number;
  idx: number;
};

export type FavoriteTracksBase = {
  /** Top cached server-liked songs ordered newest-first with input-index tie-breaking. */
  topLiked: readonly RankedLikedSong[];
  /** O(1) lookup from song id to its index in `builtSongs` (also proves `builtSongs` membership). */
  builtIndexById: ReadonlyMap<number, number>;
  /** Total number of server-liked songs in `builtSongs`. */
  totalBaseLiked: number;
};

export type NewToYouCandidate = {
  album: AlbumSummary;
  /** Whether the album has at least one server-unliked `AlbumFill` song before local overrides. */
  baseHasUnlikedFill: boolean;
};

const FAVORITE_CACHE_EXTRA = 16;

function parseUtcMs(value: string | null | undefined): number {
  if (!value) return 0;
  const ms = Date.parse(value);
  return Number.isFinite(ms) ? ms : 0;
}

function baseNeverPlayed(album: AlbumSummary): boolean {
  for (const song of album.songs) {
    const stats: Pick<ApiSong, 'playCount' | 'lastPlayedAtUtc'> = song;
    if (stats.playCount) return false;
  }
  return true;
}

/**
 * Reverse index from song id to the album keys containing that song, built once per `allAlbums`.
 */
export function buildSongToAlbumKeys(
  albums: readonly AlbumSummary[]
): ReadonlyMap<number, readonly string[]> {
  const index = new Map<number, string[]>();
  for (let i = 0; i < albums.length; i++) {
    const album = albums[i];
    const key = album.key;
    for (let j = 0; j < album.songs.length; j++) {
      const songId = album.songs[j].id;
      let keys = index.get(songId);
      if (!keys) {
        keys = [key];
        index.set(songId, keys);
      } else {
        keys.push(key);
      }
    }
  }
  return index;
}

/**
 * Builds the structural base index for the Favourite tracks shelf from `builtSongs`.
 * Keeps a small buffer beyond `limit` so local unlikes rarely trigger a full-library fallback.
 */
export function buildFavoriteTracksBase(
  builtSongs: readonly ApiSong[],
  limit: number
): FavoriteTracksBase {
  const cacheLimit = limit > 0 ? Math.max(limit * 2, limit + FAVORITE_CACHE_EXTRA) : 0;
  const builtIndexById = new Map<number, number>();
  const topLiked: RankedLikedSong[] = [];
  let totalBaseLiked = 0;

  for (let idx = 0; idx < builtSongs.length; idx++) {
    const song = builtSongs[idx];
    builtIndexById.set(song.id, idx);
    if (!baseSongLikedAt(song)) continue;
    totalBaseLiked += 1;
    if (cacheLimit <= 0) continue;
    const at = songLikedTime(song, baseSongLikedAt);
    if (topLiked.length === cacheLimit && !(at > topLiked[cacheLimit - 1].at)) continue;
    let pos = topLiked.length;
    while (pos > 0 && at > topLiked[pos - 1].at) pos--;
    const entry: RankedLikedSong = { song, at, idx };
    if (topLiked.length < cacheLimit) {
      topLiked.splice(pos, 0, entry);
    } else {
      for (let j = cacheLimit - 1; j > pos; j--) topLiked[j] = topLiked[j - 1];
      topLiked[pos] = entry;
    }
  }

  return { topLiked, builtIndexById, totalBaseLiked };
}

/**
 * Layers live `likeOverrides` onto {@link FavoriteTracksBase} in O(|likeOverrides| + cacheLimit).
 * Falls back to a full scan of `builtSongs` only if local unlikes drain surviving cached base
 * entries below `limit` while uncached server-liked songs remain.
 */
export function applyFavoriteTracksOverlay(
  base: FavoriteTracksBase,
  builtSongs: readonly ApiSong[],
  likeOverrides: LikeOverridesOverlay,
  limit: number
): ApiSong[] {
  if (limit <= 0) return [];
  if (likeOverrides.size === 0) {
    const count = Math.min(limit, base.topLiked.length);
    const out: ApiSong[] = [];
    for (let i = 0; i < count; i++) out.push(base.topLiked[i].song);
    return out;
  }

  const merged: RankedLikedSong[] = [];
  for (let i = 0; i < base.topLiked.length; i++) {
    const entry = base.topLiked[i];
    if (likeOverrides.has(entry.song.id)) continue;
    merged.push(entry);
  }

  if (merged.length < limit && base.totalBaseLiked > base.topLiked.length) {
    return topSongsByRecentlyLiked(builtSongs, limit, (song) => {
      const override = likeOverrides.get(song.id);
      return override !== undefined ? override : (baseSongLikedAt(song) ?? null);
    });
  }

  for (const [id, override] of likeOverrides) {
    if (!override) continue;
    const idx = base.builtIndexById.get(id);
    if (idx === undefined) continue;
    const song = builtSongs[idx];
    merged.push({ song, at: songLikedTime(song, () => override), idx });
  }

  merged.sort((a, b) => b.at - a.at || a.idx - b.idx);
  const count = Math.min(limit, merged.length);
  const out: ApiSong[] = [];
  for (let i = 0; i < count; i++) out.push(merged[i].song);
  return out;
}

/**
 * Pre-orders all server-never-played albums once per `(allAlbums, seed)` for the Discover shelf.
 */
export function buildDiscoverAlbumsBase(
  allAlbums: readonly AlbumSummary[],
  seed: string
): AlbumSummary[] {
  const candidates: AlbumSummary[] = [];
  for (let i = 0; i < allAlbums.length; i++) {
    if (baseNeverPlayed(allAlbums[i])) candidates.push(allAlbums[i]);
  }
  return seededOrder(candidates, (a) => a.key, `${seed}:discover`);
}

/**
 * Filters {@link buildDiscoverAlbumsBase} against live `playsShown` in O(|playsShown| + limit).
 */
export function applyDiscoverAlbumsOverlay(
  base: readonly AlbumSummary[],
  songToAlbumKeys: ReadonlyMap<number, readonly string[]>,
  playsShown: PlayStatsOverlay,
  limit: number
): AlbumSummary[] {
  if (limit <= 0 || base.length === 0) return [];
  if (playsShown.size === 0) return base.slice(0, limit);

  let playedAlbumKeys: Set<string> | null = null;
  for (const [songId, stats] of playsShown) {
    if (!stats.playCount) continue;
    const keys = songToAlbumKeys.get(songId);
    if (!keys) continue;
    playedAlbumKeys ??= new Set<string>();
    for (let i = 0; i < keys.length; i++) playedAlbumKeys.add(keys[i]);
  }

  if (!playedAlbumKeys) return base.slice(0, limit);

  const out: AlbumSummary[] = [];
  for (let i = 0; i < base.length && out.length < limit; i++) {
    const album = base[i];
    if (!playedAlbumKeys.has(album.key)) out.push(album);
  }
  return out;
}

/**
 * Pre-orders all server-never-played albums with at least one `AlbumFill` song once per
 * `(allAlbums, seed)` for the New to you shelf, precomputing whether each has a server-unliked
 * `AlbumFill` song.
 */
export function buildNewToYouAlbumsBase(
  allAlbums: readonly AlbumSummary[],
  seed: string
): NewToYouCandidate[] {
  const candidates: NewToYouCandidate[] = [];
  for (let i = 0; i < allAlbums.length; i++) {
    const album = allAlbums[i];
    let hasFill = false;
    let baseHasUnlikedFill = false;
    for (let j = 0; j < album.songs.length; j++) {
      const song = album.songs[j];
      if (song.acquisitionIntent === 'AlbumFill') {
        hasFill = true;
        if (!baseSongLikedAt(song)) baseHasUnlikedFill = true;
      }
    }
    if (hasFill && baseNeverPlayed(album)) {
      candidates.push({ album, baseHasUnlikedFill });
    }
  }
  return seededOrder(candidates, (c) => c.album.key, `${seed}:new-to-you`);
}

/**
 * Walks {@link buildNewToYouAlbumsBase} with live `playsShown` and `likeOverrides` in
 * O(|playsShown| + |likeOverrides| + limit), re-checking songs only on albums touched by a like
 * override.
 */
export function applyNewToYouAlbumsOverlay(
  base: readonly NewToYouCandidate[],
  songToAlbumKeys: ReadonlyMap<number, readonly string[]>,
  playsShown: PlayStatsOverlay,
  likeOverrides: LikeOverridesOverlay,
  limit: number
): AlbumSummary[] {
  if (limit <= 0 || base.length === 0) return [];

  let playedAlbumKeys: Set<string> | null = null;
  for (const [songId, stats] of playsShown) {
    if (!stats.playCount) continue;
    const keys = songToAlbumKeys.get(songId);
    if (!keys) continue;
    playedAlbumKeys ??= new Set<string>();
    for (let i = 0; i < keys.length; i++) playedAlbumKeys.add(keys[i]);
  }

  let likeTouchedAlbumKeys: Set<string> | null = null;
  for (const [songId] of likeOverrides) {
    const keys = songToAlbumKeys.get(songId);
    if (!keys) continue;
    likeTouchedAlbumKeys ??= new Set<string>();
    for (let i = 0; i < keys.length; i++) likeTouchedAlbumKeys.add(keys[i]);
  }

  const out: AlbumSummary[] = [];
  for (let i = 0; i < base.length && out.length < limit; i++) {
    const entry = base[i];
    const key = entry.album.key;
    if (playedAlbumKeys?.has(key)) continue;

    if (!likeTouchedAlbumKeys?.has(key)) {
      if (entry.baseHasUnlikedFill) out.push(entry.album);
      continue;
    }

    let hasUnlikedFill = false;
    for (let j = 0; j < entry.album.songs.length; j++) {
      const song = entry.album.songs[j];
      if (song.acquisitionIntent !== 'AlbumFill') continue;
      const override = likeOverrides.get(song.id);
      const liked = override !== undefined ? override : (baseSongLikedAt(song) ?? null);
      if (!liked) {
        hasUnlikedFill = true;
        break;
      }
    }
    if (hasUnlikedFill) out.push(entry.album);
  }
  return out;
}

/**
 * Selects the top `limit` playable collections (`album` | `playlist`) from a structural
 * {@link LibraryFeedBase} ordered by `compareLibraryItems(..., 'recents')` using bounded top-K
 * selection.
 */
export function buildRecentPlayablesBase(
  base: LibraryFeedBase,
  limit: number
): PlayableCollectionItem[] {
  if (limit <= 0 || base.items.length === 0) return [];
  const top: PlayableCollectionItem[] = [];
  for (let i = 0; i < base.items.length; i++) {
    const item = base.items[i];
    if (item.kind !== 'album' && item.kind !== 'playlist') continue;
    if (top.length === limit && compareLibraryItems(item, top[limit - 1], 'recents') >= 0) {
      continue;
    }
    let pos = top.length;
    while (pos > 0 && compareLibraryItems(item, top[pos - 1], 'recents') < 0) pos--;
    if (top.length < limit) {
      top.splice(pos, 0, item);
    } else {
      for (let j = limit - 1; j > pos; j--) top[j] = top[j - 1];
      top[pos] = item;
    }
  }
  return top;
}

/**
 * Merges live `playsShown` timestamp updates against {@link buildRecentPlayablesBase} in
 * O(|playsShown| + limit). Because play overrides only advance `lastPlayedAtMs`, no un-updated
 * collection outside `baseTop` can enter the top `limit`.
 */
export function applyRecentPlayablesOverlay(
  baseTop: readonly PlayableCollectionItem[],
  base: LibraryFeedBase,
  playsShown: PlayStatsOverlay,
  limit: number
): PlayableCollectionItem[] {
  if (limit <= 0) return [];
  if (playsShown.size === 0) return baseTop as PlayableCollectionItem[];

  let updatedById: Map<string, PlayableCollectionItem> | null = null;
  for (const [songId, stats] of playsShown) {
    const collectionIds = base.songToCollectionIds.get(songId);
    if (!collectionIds) continue;
    const played = parseUtcMs(stats.lastPlayedAtUtc);
    if (played === 0) continue;
    for (let i = 0; i < collectionIds.length; i++) {
      const id = collectionIds[i];
      const idx = base.itemIndexById.get(id);
      if (idx === undefined) continue;
      const baseItem = base.items[idx];
      if (baseItem.kind !== 'album' && baseItem.kind !== 'playlist') continue;
      const current = updatedById?.get(id) ?? baseItem;
      if (played > current.lastPlayedAtMs) {
        updatedById ??= new Map<string, PlayableCollectionItem>();
        updatedById.set(id, { ...current, lastPlayedAtMs: played });
      }
    }
  }

  if (!updatedById) return baseTop as PlayableCollectionItem[];

  const merged: PlayableCollectionItem[] = [];
  for (let i = 0; i < baseTop.length; i++) {
    const item = baseTop[i];
    if (!updatedById.has(item.id)) merged.push(item);
  }
  for (const item of updatedById.values()) merged.push(item);

  merged.sort((a, b) => compareLibraryItems(a, b, 'recents'));
  return merged.length > limit ? merged.slice(0, limit) : merged;
}

/**
 * Builds the 6-tile quick-resume grid from the top recent playables.
 */
export function buildQuickResumeTiles(
  recentPlayables: readonly PlayableCollectionItem[],
  opts: {
    admin: boolean;
    localTrackCount: number;
    localNeedsReviewCount: number;
    maxTiles?: number;
  }
): QuickResumeTile[] {
  const maxTiles = opts.maxTiles ?? 6;
  const tiles: QuickResumeTile[] = [
    { kind: 'liked', id: 'qr:liked', title: 'Liked Songs', href: '/tracks?f=mh-liked' }
  ];
  if (opts.admin && opts.localTrackCount > 0) {
    tiles.push({
      kind: 'local',
      id: 'qr:local',
      title: 'Local Files',
      href: '/tracks?f=local',
      needsReview: opts.localNeedsReviewCount
    });
  }
  for (let i = 0; i < recentPlayables.length && tiles.length < maxTiles; i++) {
    const item = recentPlayables[i];
    if (item.kind === 'playlist') {
      tiles.push({
        kind: 'playlist',
        id: `qr:${item.id}`,
        title: item.title,
        href: item.href,
        playlist: item.playlist
      });
    } else {
      tiles.push({
        kind: 'album',
        id: `qr:${item.id}`,
        title: item.title,
        href: item.href,
        album: item.album
      });
    }
  }
  return tiles;
}
