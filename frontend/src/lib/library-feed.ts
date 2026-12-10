import {
  discreteArtistsForSong,
  isLocalFile,
  isSpotifyLiked,
  mapEnrichmentStatus,
  type AlbumSummary,
  type ApiSong,
  type GroupSummary,
  type LibraryPlaylist
} from '#lib/api-client.ts';
import { albumHref } from '#lib/library/last-played.ts';
import { playlistSubtitle, sourceLabel } from '#lib/playlists.ts';
import {
  filterBySearch,
  indexForSearch,
  searchTerms,
  type SearchEntry
} from '#lib/search/match.ts';

/**
 * Unified, interleaved "Your Library" collection model.
 *
 * Combines pinned virtual collections (Liked Songs, and Local Files for admins) with playlists,
 * albums, and artists into one filterable, sortable list used by both the `/library` view and the
 * desktop sidebar. Pure TypeScript with no store imports so it stays trivially unit-testable.
 */

export type LibraryFilter = 'playlists' | 'albums' | 'artists' | 'local' | 'synced';
export type LibrarySort = 'recents' | 'added' | 'alphabetical';
export type LibraryViewMode = 'list' | 'grid';

export const LIBRARY_FILTER_LABELS: Record<LibraryFilter, string> = {
  playlists: 'Playlists',
  albums: 'Albums',
  artists: 'Artists',
  local: 'Local',
  synced: 'Synced'
};

export const LIBRARY_SORT_LABELS: Record<LibrarySort, string> = {
  recents: 'Recents',
  added: 'Recently added',
  alphabetical: 'Alphabetical'
};

export const LIBRARY_SORT_KEYS: readonly LibrarySort[] = ['recents', 'added', 'alphabetical'];

export type PlayStatsLookup = (song: ApiSong) => {
  playCount?: number | null;
  lastPlayedAtUtc?: string | null;
};

export type LibraryPinnedItem =
  | {
      kind: 'pinned-liked';
      id: 'pinned:liked';
      title: 'Liked Songs';
      subtitle: string;
      href: '/tracks?f=mh-liked';
      trackCount: number;
      pinned: true;
      searchTerms: string[];
    }
  | {
      kind: 'pinned-local';
      id: 'pinned:local';
      title: 'Local Files';
      subtitle: string;
      href: '/tracks?f=local';
      trackCount: number;
      needsReviewCount: number;
      pinned: true;
      searchTerms: string[];
    };

export type LibraryCollectionItem =
  | {
      kind: 'playlist';
      id: string;
      title: string;
      subtitle: string;
      href: string;
      playlist: LibraryPlaylist;
      isSynced: boolean;
      hasLocal: boolean;
      lastPlayedAtMs: number;
      addedAtMs: number;
      searchTerms: string[];
    }
  | {
      kind: 'spotify-liked';
      id: 'virtual:spotify-liked';
      title: 'Spotify Liked';
      subtitle: string;
      href: '/tracks?f=spotify-liked';
      trackCount: number;
      isSynced: true;
      hasLocal: boolean;
      lastPlayedAtMs: number;
      addedAtMs: number;
      searchTerms: string[];
    }
  | {
      kind: 'album';
      id: string;
      title: string;
      subtitle: string;
      href: string;
      album: AlbumSummary;
      isSynced: false;
      hasLocal: boolean;
      lastPlayedAtMs: number;
      addedAtMs: number;
      searchTerms: string[];
    }
  | {
      kind: 'artist';
      id: string;
      title: string;
      subtitle: string;
      href: string;
      artist: GroupSummary;
      isSynced: false;
      hasLocal: boolean;
      lastPlayedAtMs: number;
      addedAtMs: number;
      searchTerms: string[];
    };

export type BuildLibraryFeedInput = {
  /** Whether the active user is an admin (controls Local Files and Spotify Liked visibility). */
  isAdmin: boolean;
  /** The Tracks list's base (built songs + NeedsReview scanned local files). */
  trackListSongs: readonly ApiSong[];
  /** Built album cards. */
  albums: readonly AlbumSummary[];
  /** Built lead artist groups. */
  artists: readonly GroupSummary[];
  /** Own and synced playlists. */
  playlists: readonly LibraryPlaylist[];
  /** Lookup for resolving playlist song ids. */
  songsById: ReadonlyMap<number, ApiSong>;
  /** Play-stats reader (live overlay over fetched songs). */
  playStatsOf: PlayStatsLookup;
  /** Like-timestamp reader (live overlay over fetched songs). */
  likedAtOf?: (song: ApiSong) => string | null | undefined;
};

export type LibraryFeed = {
  pinned: LibraryPinnedItem[];
  items: LibraryCollectionItem[];
  /** Scanned local files (`originKind === 'Scanned'`) count, for Local Files banner/badge. */
  localTrackCount: number;
  /** Scanned local files currently at `NeedsReview`. */
  localNeedsReviewCount: number;
  /** Favourite tracks (`likedAtUtc`) count. */
  likedCount: number;
  /** Whether at least one synced playlist or Spotify Liked collection is present. */
  hasSynced: boolean;
};

function parseUtcMs(value: string | null | undefined): number {
  if (!value) return 0;
  const ms = Date.parse(value);
  return Number.isFinite(ms) ? ms : 0;
}

function trackCountText(count: number, noun = 'song'): string {
  return `${count.toLocaleString()} ${count === 1 ? noun : `${noun}s`}`;
}

/**
 * Counts scanned local files (`originKind === 'Scanned'`) and how many of them are waiting in
 * `NeedsReview`. Used by the pinned Local Files row, the sidebar, and the `/tracks?f=local`
 * inline tag-review banner so all three agree on the exact same numbers.
 */
export function summarizeScannedLocalFiles(songs: readonly ApiSong[]): {
  total: number;
  needsReview: number;
} {
  let total = 0;
  let needsReview = 0;
  for (const song of songs) {
    if (!isLocalFile(song)) continue;
    total += 1;
    if (mapEnrichmentStatus(song.enrichmentStatus) === 'needsreview') {
      needsReview += 1;
    }
  }
  return { total, needsReview };
}

/**
 * Builds the complete, un-filtered Library feed (pinned items + interleaved collections) with
 * recency and added timestamps computed consistently across playlists, albums, and artists.
 */
export function buildLibraryFeed(input: BuildLibraryFeedInput): LibraryFeed {
  const {
    isAdmin,
    trackListSongs,
    albums,
    artists,
    playlists,
    songsById,
    playStatsOf,
    likedAtOf = (song: ApiSong) => song.likedAtUtc
  } = input;

  let likedCount = 0;
  let spotifyLikedCount = 0;
  let spotifyLikedLastPlayed = 0;
  let spotifyLikedAdded = 0;
  let spotifyLikedHasLocal = false;

  for (const song of trackListSongs) {
    if (likedAtOf(song)) likedCount += 1;
    if (isAdmin && isSpotifyLiked(song)) {
      spotifyLikedCount += 1;
      const played = parseUtcMs(playStatsOf(song).lastPlayedAtUtc);
      if (played > spotifyLikedLastPlayed) spotifyLikedLastPlayed = played;
      const added = parseUtcMs(song.spotifyLikedAtUtc ?? song.spotifyAddedAtUtc);
      if (added > spotifyLikedAdded) spotifyLikedAdded = added;
      if (isLocalFile(song)) spotifyLikedHasLocal = true;
    }
  }

  const localStats = isAdmin
    ? summarizeScannedLocalFiles(trackListSongs)
    : { total: 0, needsReview: 0 };

  const pinned: LibraryPinnedItem[] = [
    {
      kind: 'pinned-liked',
      id: 'pinned:liked',
      title: 'Liked Songs',
      subtitle: `Playlist · ${trackCountText(likedCount)}`,
      href: '/tracks?f=mh-liked',
      trackCount: likedCount,
      pinned: true,
      searchTerms: ['Liked Songs', 'Favourites', 'Favorites', 'Hearts', 'Playlist']
    }
  ];

  if (isAdmin) {
    pinned.push({
      kind: 'pinned-local',
      id: 'pinned:local',
      title: 'Local Files',
      subtitle: `Watched folder · ${trackCountText(localStats.total, 'file')}`,
      href: '/tracks?f=local',
      trackCount: localStats.total,
      needsReviewCount: localStats.needsReview,
      pinned: true,
      searchTerms: ['Local Files', 'Watched folder', 'Scanned', 'Folder', 'Local']
    });
  }

  // Artist signals follow the same credited-song membership as buildArtistGroups: every artist
  // credited on a song (guest spots included) inherits its plays and scanned-local presence, and
  // the album's added date. One pass over the album songs, not a re-scan per artist.
  const artistMeta = new Map<
    string,
    { lastPlayedAtMs: number; addedAtMs: number; hasLocal: boolean }
  >();
  function credit(label: string, played: number, addedAtMs: number, local: boolean) {
    const key = label.trim().toLowerCase();
    const prev = artistMeta.get(key);
    if (!prev) {
      artistMeta.set(key, { lastPlayedAtMs: played, addedAtMs, hasLocal: local });
      return;
    }
    if (played > prev.lastPlayedAtMs) prev.lastPlayedAtMs = played;
    if (addedAtMs > prev.addedAtMs) prev.addedAtMs = addedAtMs;
    if (local) prev.hasLocal = true;
  }

  const albumItems: LibraryCollectionItem[] = albums.map((album) => {
    let lastPlayedAtMs = 0;
    let hasLocal = false;
    const addedAtMs = parseUtcMs(album.addedAtUtc);
    for (const song of album.songs) {
      const played = parseUtcMs(playStatsOf(song).lastPlayedAtUtc);
      const local = isLocalFile(song);
      if (played > lastPlayedAtMs) lastPlayedAtMs = played;
      if (local) hasLocal = true;
      for (const label of discreteArtistsForSong(song)) credit(label, played, addedAtMs, local);
    }
    credit(album.artist, lastPlayedAtMs, addedAtMs, hasLocal);

    return {
      kind: 'album',
      id: `album:${album.key}`,
      title: album.title,
      subtitle: `Album · ${album.artist}`,
      href: albumHref(album),
      album,
      isSynced: false,
      hasLocal,
      lastPlayedAtMs,
      addedAtMs,
      searchTerms: [album.title, album.artist, 'Album']
    };
  });

  const artistItems: LibraryCollectionItem[] = artists.map((artist) => {
    const meta = artistMeta.get(artist.label.trim().toLowerCase()) ??
      artistMeta.get(artist.key.trim().toLowerCase()) ?? {
        lastPlayedAtMs: 0,
        addedAtMs: 0,
        hasLocal: false
      };
    const albumCountLabel = `${artist.albumCount.toLocaleString()} ${artist.albumCount === 1 ? 'album' : 'albums'}`;
    return {
      kind: 'artist',
      id: `artist:${artist.key}`,
      title: artist.label,
      subtitle: `Artist · ${albumCountLabel}`,
      href: `/library?artist=${encodeURIComponent(artist.key)}`,
      artist,
      isSynced: false,
      hasLocal: meta.hasLocal,
      lastPlayedAtMs: meta.lastPlayedAtMs,
      addedAtMs: meta.addedAtMs,
      searchTerms: [artist.label, 'Artist']
    };
  });

  const playlistItems: LibraryCollectionItem[] = playlists.map((playlist) => {
    let lastPlayedAtMs = 0;
    let hasLocal = false;
    for (const songId of playlist.songIds) {
      const song = songsById.get(songId);
      if (!song) continue;
      const played = parseUtcMs(playStatsOf(song).lastPlayedAtUtc);
      if (played > lastPlayedAtMs) lastPlayedAtMs = played;
      if (isLocalFile(song)) hasLocal = true;
    }
    const addedAtMs = Math.max(
      parseUtcMs(playlist.updatedAtUtc),
      parseUtcMs(playlist.createdAtUtc),
      parseUtcMs(playlist.source?.lastSyncedAtUtc)
    );
    const isSynced = Boolean(playlist.source);
    const provider = playlist.source ? sourceLabel(playlist.source.type) : 'You';

    return {
      kind: 'playlist',
      id: `playlist:${playlist.id}`,
      title: playlist.name,
      subtitle: isSynced ? 'Playlist · Synced' : 'Playlist · You',
      href: `/playlists/${playlist.id}`,
      playlist,
      isSynced,
      hasLocal,
      lastPlayedAtMs,
      addedAtMs,
      searchTerms: [
        playlist.name,
        'Playlist',
        provider,
        isSynced ? 'Synced' : 'You',
        playlistSubtitle(playlist)
      ]
    };
  });

  const extraVirtuals: LibraryCollectionItem[] = [];
  if (isAdmin && spotifyLikedCount > 0) {
    extraVirtuals.push({
      kind: 'spotify-liked',
      id: 'virtual:spotify-liked',
      title: 'Spotify Liked',
      subtitle: `Playlist · Synced · ${trackCountText(spotifyLikedCount)}`,
      href: '/tracks?f=spotify-liked',
      trackCount: spotifyLikedCount,
      isSynced: true,
      hasLocal: spotifyLikedHasLocal,
      lastPlayedAtMs: spotifyLikedLastPlayed,
      addedAtMs: spotifyLikedAdded,
      searchTerms: ['Spotify Liked', 'Spotify', 'Playlist', 'Synced', 'Liked']
    });
  }

  const items: LibraryCollectionItem[] = [
    ...playlistItems,
    ...extraVirtuals,
    ...albumItems,
    ...artistItems
  ];

  const hasSynced =
    playlistItems.some((item) => item.isSynced) || (isAdmin && spotifyLikedCount > 0);

  return {
    pinned,
    items,
    localTrackCount: localStats.total,
    localNeedsReviewCount: localStats.needsReview,
    likedCount,
    hasSynced
  };
}

/**
 * Filter pills available for this user's Library. Non-admins never see `local`.
 */
export function availableLibraryFilters(opts: {
  isAdmin: boolean;
  hasSynced: boolean;
}): LibraryFilter[] {
  const pills: LibraryFilter[] = ['playlists', 'albums', 'artists'];
  if (opts.isAdmin) pills.push('local');
  if (opts.hasSynced) pills.push('synced');
  return pills;
}

/** Spotify toggle behavior: tapping the active pill clears the filter back to `null`. */
export function toggleLibraryFilter(
  current: LibraryFilter | null,
  clicked: LibraryFilter
): LibraryFilter | null {
  return current === clicked ? null : clicked;
}

function pinnedMatchesFilter(item: LibraryPinnedItem, filter: LibraryFilter | null): boolean {
  if (filter === null) return true;
  if (filter === 'playlists') return item.kind === 'pinned-liked';
  if (filter === 'local') return item.kind === 'pinned-local';
  return false;
}

function itemMatchesFilter(item: LibraryCollectionItem, filter: LibraryFilter | null): boolean {
  if (filter === null) return true;
  switch (filter) {
    case 'playlists':
      return item.kind === 'playlist' || item.kind === 'spotify-liked';
    case 'albums':
      return item.kind === 'album';
    case 'artists':
      return item.kind === 'artist';
    case 'local':
      return item.hasLocal;
    case 'synced':
      return item.isSynced;
  }
}

const titleCollator = new Intl.Collator(undefined, { sensitivity: 'base' });
const idCollator = new Intl.Collator();

// Per-row search entry caches keyed by object identity. `LibraryFeedStore` memoizes the feed via
// `$derived`, so unchanged item objects skip Unicode normalization across keystrokes and filter
// toggles while replaced feeds remain eligible for garbage collection.
const pinnedSearchCache = new WeakMap<LibraryPinnedItem, SearchEntry<LibraryPinnedItem>>();
const itemSearchCache = new WeakMap<LibraryCollectionItem, SearchEntry<LibraryCollectionItem>>();

const pinnedSearchFields = (item: LibraryPinnedItem) => [
  item.title,
  item.subtitle,
  ...item.searchTerms
];
const itemSearchFields = (item: LibraryCollectionItem) => [
  item.title,
  item.subtitle,
  ...item.searchTerms
];

export function compareLibraryItems(
  a: LibraryCollectionItem,
  b: LibraryCollectionItem,
  sort: LibrarySort
): number {
  const byTitle = () => titleCollator.compare(a.title, b.title) || idCollator.compare(a.id, b.id);

  if (sort === 'alphabetical') return byTitle();

  if (sort === 'added') {
    if (b.addedAtMs !== a.addedAtMs) return b.addedAtMs - a.addedAtMs;
    return byTitle();
  }

  // 'recents': most recently played first, falling back to recently added/updated, then A-Z.
  if (b.lastPlayedAtMs !== a.lastPlayedAtMs) return b.lastPlayedAtMs - a.lastPlayedAtMs;
  if (b.addedAtMs !== a.addedAtMs) return b.addedAtMs - a.addedAtMs;
  return byTitle();
}

export type QueryLibraryFeedOptions = {
  filter: LibraryFilter | null;
  sort: LibrarySort;
  query: string;
};

/**
 * Applies the active filter pill, sort order, and multi-term search query to a {@link LibraryFeed}.
 * Pinned items stay pinned above the interleaved collection when they match both filter and search.
 */
export function queryLibraryFeed(
  feed: LibraryFeed,
  options: QueryLibraryFeedOptions
): { pinned: LibraryPinnedItem[]; items: LibraryCollectionItem[]; totalCount: number } {
  const terms = searchTerms(options.query);

  const filteredPinned = feed.pinned.filter((item) => pinnedMatchesFilter(item, options.filter));
  const matchedPinned =
    terms.length === 0
      ? filteredPinned
      : filterBySearch(
          indexForSearch(filteredPinned, pinnedSearchFields, pinnedSearchCache),
          terms
        );

  const filteredItems = feed.items.filter((item) => itemMatchesFilter(item, options.filter));
  const matchedItems =
    terms.length === 0
      ? filteredItems
      : filterBySearch(indexForSearch(filteredItems, itemSearchFields, itemSearchCache), terms);

  const sortedItems = [...matchedItems].sort((a, b) => compareLibraryItems(a, b, options.sort));

  return {
    pinned: matchedPinned,
    items: sortedItems,
    totalCount: matchedPinned.length + sortedItems.length
  };
}

// ── Persisted UI preferences (safe against SSR, private-mode, quota errors) ──

const VIEW_MODE_KEY = 'mh:library-view-mode';
const SORT_KEY = 'mh:library-sort';

export function isLibraryViewMode(value: string | null | undefined): value is LibraryViewMode {
  return value === 'list' || value === 'grid';
}

export function isLibrarySort(value: string | null | undefined): value is LibrarySort {
  return value === 'recents' || value === 'added' || value === 'alphabetical';
}

function safeStorageGet(key: string): string | null {
  try {
    if (typeof localStorage !== 'undefined') {
      const value = localStorage.getItem(key);
      if (value !== null) return value;
    }
  } catch {
    // ignore private-mode/storage errors
  }
  try {
    if (typeof sessionStorage !== 'undefined') {
      return sessionStorage.getItem(key);
    }
  } catch {
    // ignore private-mode/storage errors
  }
  return null;
}

function safeStorageSet(key: string, value: string): void {
  try {
    if (typeof localStorage !== 'undefined') {
      localStorage.setItem(key, value);
      return;
    }
  } catch {
    // fall through to sessionStorage
  }
  try {
    if (typeof sessionStorage !== 'undefined') {
      sessionStorage.setItem(key, value);
    }
  } catch {
    // best-effort persistence
  }
}

export function readLibraryViewMode(): LibraryViewMode {
  const raw = safeStorageGet(VIEW_MODE_KEY);
  return isLibraryViewMode(raw) ? raw : 'list';
}

export function writeLibraryViewMode(mode: LibraryViewMode): void {
  safeStorageSet(VIEW_MODE_KEY, mode);
}

export function readLibrarySort(): LibrarySort {
  const raw = safeStorageGet(SORT_KEY);
  return isLibrarySort(raw) ? raw : 'recents';
}

export function writeLibrarySort(sort: LibrarySort): void {
  safeStorageSet(SORT_KEY, sort);
}
