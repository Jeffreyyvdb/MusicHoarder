import type { AlbumSummary, ApiSong, GroupSummary, LibraryPlaylist } from '#lib/api-client.ts';
import { isLocalFile, isSpotifyLiked, mapEnrichmentStatus } from '#lib/api-client.ts';
import { matchesTerms, normalizeFields, searchTerms } from '#lib/search/match.ts';

/**
 * Your Library as one list: the Spotify-shaped model behind `/library`, the desktop sidebar's
 * library and the Home quick-resume grid.
 *
 * Two virtual collections are pinned on top (Liked Songs, and an admin's Local Files), and below
 * them playlists, albums and artists are interleaved in one order, narrowed by a filter pill and a
 * text query. Pure: the callers hand in the songs store's own rows and play stats, so this module
 * has no store, no DOM and no clock of its own.
 */

export type LibraryKind = 'playlist' | 'album' | 'artist';
export type LibraryFilter = 'playlists' | 'albums' | 'artists' | 'local' | 'synced';
export type LibrarySort = 'recents' | 'added' | 'alpha';
export type LibraryView = 'list' | 'grid';

export const LIBRARY_FILTERS: readonly { id: LibraryFilter; label: string }[] = [
  { id: 'playlists', label: 'Playlists' },
  { id: 'albums', label: 'Albums' },
  { id: 'artists', label: 'Artists' },
  { id: 'local', label: 'Local' },
  { id: 'synced', label: 'Synced' }
];

export const LIBRARY_SORTS: readonly { id: LibrarySort; label: string }[] = [
  { id: 'recents', label: 'Recents' },
  { id: 'added', label: 'Recently added' },
  { id: 'alpha', label: 'Alphabetical' }
];

type FeedBase = {
  /** Unique across kinds: `${kind}:${id}`. */
  key: string;
  title: string;
  subtitle: string;
  href: string;
  /** Follows a Spotify / Deezer / YouTube collection rather than being made here. */
  synced: boolean;
  /** Holds at least one file a scan found in a watched folder. */
  local: boolean;
  /** Epoch ms of the last play of any of its tracks, 0 when never played. */
  playedAt: number;
  /** Epoch ms it entered the library (or was created), 0 when unknown. */
  addedAt: number;
  /** The title and subtitle folded for search once, not on every keystroke (#lib/search/match.ts). */
  searchFields: string[];
};

export type LibraryFeedItem =
  | (FeedBase & { kind: 'playlist'; playlist: LibraryPlaylist; songs: ApiSong[] })
  | (FeedBase & { kind: 'album'; album: AlbumSummary })
  | (FeedBase & { kind: 'artist'; artist: GroupSummary })
  /** A synced collection with no playlist row of its own: the admin's Spotify Liked Songs. */
  | (FeedBase & { kind: 'collection'; songs: ApiSong[] });

export type PinnedId = 'liked' | 'local';

export type PinnedItem = {
  id: PinnedId;
  title: string;
  href: string;
  /** Tracks it opens. */
  count: number;
  /** Scanned files waiting on tag review — Local Files only. */
  reviewCount: number;
  searchFields: string[];
};

export type LibraryFeedInput = {
  playlists: readonly LibraryPlaylist[];
  albums: readonly AlbumSummary[];
  artists: readonly GroupSummary[];
  songsById: ReadonlyMap<number, ApiSong>;
  /** The songs store's view of a song's last play, which includes plays counted since the fetch. */
  lastPlayedOf: (song: ApiSong) => string | null | undefined;
  /** Rows of My tracks, to count the admin's Spotify Liked Songs; empty to leave it out. */
  spotifyLiked?: readonly ApiSong[];
};

function ms(iso: string | null | undefined): number {
  if (!iso) return 0;
  const t = Date.parse(iso);
  return Number.isNaN(t) ? 0 : t;
}

function lastPlayed(songs: readonly ApiSong[], lastPlayedOf: LibraryFeedInput['lastPlayedOf']) {
  let max = 0;
  for (const s of songs) max = Math.max(max, ms(lastPlayedOf(s)));
  return max;
}

const PLAYLIST_SOURCE: Record<string, string> = {
  spotifyLiked: 'Spotify',
  spotifyPlaylist: 'Spotify',
  deezer: 'Deezer',
  youtube: 'YouTube'
};

function plural(n: number, word: string): string {
  return `${n.toLocaleString()} ${word}${n === 1 ? '' : 's'}`;
}

function playlistItem(p: LibraryPlaylist, input: LibraryFeedInput): LibraryFeedItem {
  const songs = p.songIds
    .map((id) => input.songsById.get(id))
    .filter((s): s is ApiSong => s !== undefined);
  const synced = p.source !== null;
  const played = lastPlayed(songs, input.lastPlayedOf);
  return {
    kind: 'playlist',
    key: `playlist:${p.id}`,
    title: p.name,
    subtitle: synced
      ? `Playlist · ${PLAYLIST_SOURCE[p.source?.type ?? ''] ?? 'Synced'}`
      : 'Playlist · You',
    href: `/playlists/${p.id}`,
    synced,
    local: songs.some(isLocalFile),
    // A playlist nobody has played yet still moved when it was edited or synced.
    playedAt: played || ms(p.updatedAtUtc),
    addedAt: ms(p.createdAtUtc),
    searchFields: [],
    playlist: p,
    songs
  };
}

function albumItem(a: AlbumSummary, input: LibraryFeedInput): LibraryFeedItem {
  return {
    kind: 'album',
    key: `album:${a.key}`,
    title: a.title,
    subtitle: `Album · ${a.artist}`,
    href: `/library?album=${encodeURIComponent(a.key)}`,
    synced: false,
    local: a.songs.some(isLocalFile),
    playedAt: lastPlayed(a.songs, input.lastPlayedOf),
    addedAt: ms(a.addedAtUtc),
    searchFields: [],
    album: a
  };
}

function artistItems(input: LibraryFeedInput): LibraryFeedItem[] {
  // An artist's recency is its albums': a group carries no rows of its own.
  const byArtist = new Map<string, AlbumSummary[]>();
  for (const a of input.albums) {
    const list = byArtist.get(a.artist) ?? [];
    list.push(a);
    byArtist.set(a.artist, list);
  }
  return input.artists.map((g) => {
    const albums = byArtist.get(g.key) ?? [];
    const songs = albums.flatMap((a) => a.songs);
    return {
      kind: 'artist',
      key: `artist:${g.key}`,
      title: g.label,
      subtitle: `Artist · ${plural(g.albumCount, 'album')}`,
      href: `/library?artist=${encodeURIComponent(g.key)}`,
      synced: false,
      local: songs.some(isLocalFile),
      playedAt: lastPlayed(songs, input.lastPlayedOf),
      addedAt: Math.max(0, ...albums.map((a) => ms(a.addedAtUtc))),
      searchFields: [],
      artist: g
    };
  });
}

/** Every collection item, in no particular order. Pinned items are separate: {@link pinnedItems}. */
export function libraryFeedItems(input: LibraryFeedInput): LibraryFeedItem[] {
  const items: LibraryFeedItem[] = [
    ...input.playlists.map((p) => playlistItem(p, input)),
    ...input.albums.map((a) => albumItem(a, input)),
    ...artistItems(input)
  ];
  const liked = input.spotifyLiked ?? [];
  // Spotify Liked Songs reach the library without a playlist row; listing them as a synced
  // collection keeps them one tap away now that the Overview rows that linked them are gone.
  if (liked.length > 0) {
    items.push({
      kind: 'collection',
      key: 'collection:spotify-liked',
      title: 'Spotify Liked',
      subtitle: `Synced · ${plural(liked.length, 'song')}`,
      href: '/tracks?f=spotify-liked',
      synced: true,
      local: liked.some(isLocalFile),
      playedAt: lastPlayed(liked, input.lastPlayedOf),
      addedAt: Math.max(0, ...liked.map((s) => ms(s.spotifyLikedAtUtc))),
      searchFields: [],
      songs: [...liked]
    });
  }
  for (const item of items) item.searchFields = normalizeFields(item.title, item.subtitle);
  return items;
}

/** Whether `item` passes the filter pill. */
export function matchesFilter(item: LibraryFeedItem, filter: LibraryFilter | null): boolean {
  switch (filter) {
    case null:
      return true;
    case 'playlists':
      return item.kind === 'playlist' || item.kind === 'collection';
    case 'albums':
      return item.kind === 'album';
    case 'artists':
      return item.kind === 'artist';
    case 'local':
      return item.local;
    case 'synced':
      return item.synced;
  }
}

const collator = new Intl.Collator(undefined, { sensitivity: 'base', numeric: true });

/** A new array in `sort` order. Ties fall back to the title, so the order is total and stable. */
export function sortFeed(items: readonly LibraryFeedItem[], sort: LibrarySort): LibraryFeedItem[] {
  const byTitle = (a: LibraryFeedItem, b: LibraryFeedItem) =>
    collator.compare(a.title, b.title) || a.key.localeCompare(b.key);
  const sorted = [...items];
  if (sort === 'alpha') return sorted.sort(byTitle);
  if (sort === 'added') return sorted.sort((a, b) => b.addedAt - a.addedAt || byTitle(a, b));
  // Recents: what you played last, then — for what you never played — what arrived last.
  return sorted.sort((a, b) => b.playedAt - a.playedAt || b.addedAt - a.addedAt || byTitle(a, b));
}

/** Filter, search and sort in one pass — what every Library surface renders. */
export function libraryFeed(
  items: readonly LibraryFeedItem[],
  opts: { filter: LibraryFilter | null; query?: string; sort: LibrarySort }
): LibraryFeedItem[] {
  const terms = searchTerms(opts.query ?? '');
  return sortFeed(
    items.filter(
      (i) =>
        matchesFilter(i, opts.filter) && (terms.length === 0 || matchesTerms(i.searchFields, terms))
    ),
    opts.sort
  );
}

/** Spotify's pill behaviour: tapping the active pill clears it. */
export function toggleFilter(
  current: LibraryFilter | null,
  tapped: LibraryFilter
): LibraryFilter | null {
  return current === tapped ? null : tapped;
}

/** Scanned watched-folder files: what Local Files lists. */
export function localFiles(songs: readonly ApiSong[]): ApiSong[] {
  return songs.filter(isLocalFile);
}

/** Scanned watched-folder files whose tags still wait on a human decision. */
export function localFilesNeedingReview(songs: readonly ApiSong[]): ApiSong[] {
  return songs.filter(
    (s) => isLocalFile(s) && mapEnrichmentStatus(s.enrichmentStatus) === 'needsreview'
  );
}

/**
 * The pinned rows. Liked Songs for everyone; Local Files only for an admin (a member's library is
 * what was shared with them, not anyone's watched folders) and only once a scan has found any.
 * `trackListSongs` is the Tracks list's own base, so each count is what its row opens.
 */
export function pinnedItems(opts: {
  trackListSongs: readonly ApiSong[];
  admin: boolean;
}): PinnedItem[] {
  const liked: PinnedItem = {
    id: 'liked',
    title: 'Liked Songs',
    href: '/tracks?f=mh-liked',
    count: opts.trackListSongs.filter((s) => Boolean(s.likedAtUtc)).length,
    reviewCount: 0,
    searchFields: normalizeFields('Liked Songs')
  };
  if (!opts.admin) return [liked];
  const local = localFiles(opts.trackListSongs);
  if (local.length === 0) return [liked];
  return [
    liked,
    {
      id: 'local',
      title: 'Local Files',
      href: '/tracks?f=local',
      count: local.length,
      reviewCount: localFilesNeedingReview(local).length,
      searchFields: normalizeFields('Local Files')
    }
  ];
}

/** The admin's Spotify Liked Songs among My tracks (empty for anyone else). */
export function spotifyLikedSongs(trackListSongs: readonly ApiSong[], admin: boolean): ApiSong[] {
  return admin ? trackListSongs.filter(isSpotifyLiked) : [];
}

const VIEW_KEY = 'mh:library-view';
const SORT_KEY = 'mh:library-sort';

/** A stored view preference, or the default when it is missing or not one we wrote. */
export function parseView(raw: string | null | undefined): LibraryView {
  return raw === 'grid' ? 'grid' : 'list';
}

export function parseSort(raw: string | null | undefined): LibrarySort {
  return LIBRARY_SORTS.some((s) => s.id === raw) ? (raw as LibrarySort) : 'recents';
}

/** Read a preference; storage can be missing or throw (private mode, blocked site data). */
export function readPref(key: 'view' | 'sort', storage: Storage | undefined): string | null {
  try {
    return storage?.getItem(key === 'view' ? VIEW_KEY : SORT_KEY) ?? null;
  } catch {
    return null;
  }
}

export function writePref(key: 'view' | 'sort', value: string, storage: Storage | undefined) {
  try {
    storage?.setItem(key === 'view' ? VIEW_KEY : SORT_KEY, value);
  } catch {
    // A preference that cannot be saved is only forgotten on the next visit.
  }
}

/** One row of Your Library: a pinned virtual collection, or a playlist / album / artist. */
export type LibraryEntry =
  | { type: 'pinned'; pinned: PinnedItem }
  | { type: 'item'; item: LibraryFeedItem };

export function entryKey(entry: LibraryEntry): string {
  return entry.type === 'pinned' ? `pinned:${entry.pinned.id}` : entry.item.key;
}

export function entryTitle(entry: LibraryEntry): string {
  return entry.type === 'pinned' ? entry.pinned.title : entry.item.title;
}

export function entryHref(entry: LibraryEntry): string {
  return entry.type === 'pinned' ? entry.pinned.href : entry.item.href;
}

/** The muted second line: "Playlist · 12 songs" for a pinned row, the item's own otherwise. */
export function entrySubtitle(entry: LibraryEntry): string {
  if (entry.type === 'item') return entry.item.subtitle;
  const n = entry.pinned.count;
  return `${entry.pinned.id === 'local' ? 'Watched folders' : 'Playlist'} · ${plural(n, 'song')}`;
}
