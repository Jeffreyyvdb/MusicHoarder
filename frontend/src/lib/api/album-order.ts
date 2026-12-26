import { songLikedTime, type AlbumSummary, type ApiSong } from '#lib/api/songs.ts';

/** Sort albums newest-first by their `addedAtUtc`. Returns a new array. */
export function sortAlbumsByRecency(albums: AlbumSummary[]): AlbumSummary[] {
  return sortAlbums(albums, 'recent');
}

function byArtistThenTitle(a: AlbumSummary, b: AlbumSummary): number {
  const artistCmp = a.artist.localeCompare(b.artist);
  return artistCmp !== 0 ? artistCmp : a.title.localeCompare(b.title);
}

/** How the album grid is ordered. */
export type AlbumSortKey = 'recent' | 'artist' | 'title' | 'year' | 'played';

export const ALBUM_SORT_OPTIONS: { key: AlbumSortKey; label: string }[] = [
  { key: 'recent', label: 'Recently added' },
  { key: 'artist', label: 'Artist A–Z' },
  { key: 'title', label: 'Album title' },
  { key: 'year', label: 'Year (newest)' },
  { key: 'played', label: 'Most played' }
];

export function isAlbumSortKey(value: string | null | undefined): value is AlbumSortKey {
  return ALBUM_SORT_OPTIONS.some((o) => o.key === value);
}

/**
 * Order albums for the grid. Every comparator falls back to artist-then-title so albums that tie
 * (no play count, no year, same day added) keep a stable, alphabetical order instead of the
 * arbitrary one the grouping map happened to produce.
 */
export function sortAlbums(albums: AlbumSummary[], key: AlbumSortKey): AlbumSummary[] {
  if (key === 'recent') {
    // The default sort, and the one a ten-thousand-song library pays for most often: parsing
    // `addedAtUtc` from inside the comparator re-parses it on every one of a sort's ~n·log n
    // comparisons. Precompute it once per album instead; the tie-break stays on the items
    // themselves, since artist/title comparisons are cheap already.
    const withAdded = albums.map((album) => ({
      album,
      added: album.addedAtUtc ? Date.parse(album.addedAtUtc) : 0
    }));
    withAdded.sort((a, b) => b.added - a.added || byArtistThenTitle(a.album, b.album));
    return withAdded.map((a) => a.album);
  }
  const compare: Record<
    Exclude<AlbumSortKey, 'recent'>,
    (a: AlbumSummary, b: AlbumSummary) => number
  > = {
    artist: () => 0,
    title: (a, b) => a.title.localeCompare(b.title),
    year: (a, b) => (b.year ?? 0) - (a.year ?? 0),
    played: (a, b) => b.playCount - a.playCount
  };
  const primary = compare[key];
  return [...albums].sort((a, b) => primary(a, b) || byArtistThenTitle(a, b));
}

// ── Overview shelf ordering ──────────────────────────────────────────────────
// LibraryOverviewV2's shelves used to call their key function from inside the sort comparator —
// hashing a ~100-character key or parsing a date on every one of a comparator's ~n·log n calls,
// when the key is really a property of the item, computed once. These decorate (map to item +
// key), sort on the key, then undecorate; `Array.prototype.sort` is stable, so the order is
// exactly what calling the key function from the comparator gave, just without redoing the work.

/**
 * Shared 32-bit Murmur3-finalized djb2 hash used by {@link seededOrder} and
 * {@link topKSeededOrder}.
 */
function seededHash(s: string): number {
  let h = 5381;
  for (let i = 0; i < s.length; i++) h = ((h << 5) + h + s.charCodeAt(i)) >>> 0;
  h = Math.imul(h ^ (h >>> 16), 0x85ebca6b) >>> 0;
  h = Math.imul(h ^ (h >>> 13), 0xc2b2ae35) >>> 0;
  return (h ^ (h >>> 16)) >>> 0;
}

/**
 * A seeded "random" order that stays stable across silent background refetches and back
 * navigations: hashing the seed before each item's key and running a 32-bit Murmur3 finalizer
 * ensures consecutive seeds (such as adjacent calendar days) and prefix-sharing keys produce
 * independent shuffles while staying deterministic for the same seed.
 */
export function seededOrder<T>(items: readonly T[], keyOf: (item: T) => string, seed: string): T[] {
  return items
    .map((item) => ({ item, k: seededHash(`${seed}\0${keyOf(item)}`) }))
    .sort((a, b) => a.k - b.k)
    .map((d) => d.item);
}

/**
 * Bounded top-K equivalent of `seededOrder(items, keyOf, seed).slice(0, limit)`.
 * Preserves exact hash order and stable tie-breaking (earlier input index wins) in O(N) average
 * time without allocating or sorting the full array.
 */
export function topKSeededOrder<T>(
  items: readonly T[],
  keyOf: (item: T) => string,
  seed: string,
  limit: number
): T[] {
  if (limit <= 0 || items.length === 0) return [];
  const top: { item: T; k: number }[] = [];
  for (let i = 0; i < items.length; i++) {
    const item = items[i];
    const k = seededHash(`${seed}\0${keyOf(item)}`);
    if (top.length === limit && k >= top[limit - 1].k) continue;
    let pos = top.length;
    while (pos > 0 && k < top[pos - 1].k) pos--;
    if (top.length < limit) {
      top.splice(pos, 0, { item, k });
    } else {
      for (let j = limit - 1; j > pos; j--) top[j] = top[j - 1];
      top[pos] = { item, k };
    }
  }
  return top.map((d) => d.item);
}

/**
 * Bounded top-K equivalent of `sortAlbumsByRecency(albums.filter(predicate)).slice(0, limit)`.
 * Preserves exact `addedAtUtc` descending order, artist-then-title tie-breaking, and input-order
 * stability without sorting the entire album list.
 */
export function topAlbumsByRecency(
  albums: readonly AlbumSummary[],
  limit: number,
  predicate?: (album: AlbumSummary) => boolean
): AlbumSummary[] {
  if (limit <= 0 || albums.length === 0) return [];
  const top: { album: AlbumSummary; added: number }[] = [];
  const compare = (
    a: { album: AlbumSummary; added: number },
    b: { album: AlbumSummary; added: number }
  ): number => b.added - a.added || byArtistThenTitle(a.album, b.album);

  for (let i = 0; i < albums.length; i++) {
    const album = albums[i];
    if (predicate && !predicate(album)) continue;
    const added = album.addedAtUtc ? Date.parse(album.addedAtUtc) : 0;
    if (top.length === limit) {
      const worst = top[limit - 1];
      if (added < worst.added) continue;
      if (added === worst.added && byArtistThenTitle(album, worst.album) >= 0) continue;
      if (Number.isNaN(added) && compare({ album, added }, worst) >= 0) continue;
    }
    const entry = { album, added };
    let pos = top.length;
    while (pos > 0 && compare(entry, top[pos - 1]) < 0) pos--;
    if (top.length < limit) {
      top.splice(pos, 0, entry);
    } else {
      for (let j = limit - 1; j > pos; j--) top[j] = top[j - 1];
      top[pos] = entry;
    }
  }
  return top.map((d) => d.album);
}

type SongLikedAtReader = (song: ApiSong) => string | null | undefined;

/**
 * Server-fetched liked timestamp reader for building base shelf indexes before live
 * `likeOverrides` are layered on top.
 */
export const baseSongLikedAt: SongLikedAtReader = (song) => song.likedAtUtc;

/**
 * Returns up to `limit` liked songs ordered by most recently liked first,
 * preserving exact descending timestamp order and input-order stability on ties.
 */
export function topSongsByRecentlyLiked(
  songs: readonly ApiSong[],
  limit: number,
  likedAtOf: (song: ApiSong) => string | null | undefined = (song) => song.likedAtUtc
): ApiSong[] {
  if (limit <= 0 || songs.length === 0) return [];
  const top: { song: ApiSong; at: number }[] = [];
  for (let i = 0; i < songs.length; i++) {
    const song = songs[i];
    if (!likedAtOf(song)) continue;
    const at = songLikedTime(song, likedAtOf);
    if (top.length === limit && !(at > top[limit - 1].at)) continue;
    let pos = top.length;
    while (pos > 0 && at > top[pos - 1].at) pos--;
    if (top.length < limit) {
      top.splice(pos, 0, { song, at });
    } else {
      for (let j = limit - 1; j > pos; j--) top[j] = top[j - 1];
      top[pos] = { song, at };
    }
  }
  return top.map((d) => d.song);
}
