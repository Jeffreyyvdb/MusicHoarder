import type { LibraryPlaylist } from '#lib/api/playlists.ts';
import {
  decadeKeyForYear,
  discreteArtistsForSong,
  genresForSong,
  isLocalFile,
  isSpotifyLiked,
  mapEnrichmentStatus,
  songAddedTime,
  type AlbumSummary,
  type ApiSong,
  type GroupSummary
} from '#lib/api/songs.ts';
import { albumHref } from '#lib/library/last-played.ts';
import { playlistSubtitle, sourceLabel, isSynced } from '#lib/playlists.ts';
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

export type LibraryFilter =
  | 'playlists'
  | 'albums'
  | 'artists'
  | 'genres'
  | 'decades'
  | 'downloaded'
  | 'local'
  | 'synced';
export type LibrarySort = 'recents' | 'added' | 'alphabetical';
export type LibraryViewMode = 'list' | 'grid';

export const LIBRARY_FILTER_LABELS: Record<LibraryFilter, string> = {
  playlists: 'Playlists',
  albums: 'Albums',
  artists: 'Artists',
  genres: 'Genres',
  decades: 'Decades',
  downloaded: 'Downloaded',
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
      kind: 'downloaded-songs';
      id: 'virtual:downloaded-songs';
      title: 'Downloaded Songs' | 'Offline Songs';
      subtitle: string;
      href: '/tracks?f=downloaded' | '/tracks?f=downloaded&offline=1';
      trackCount: number;
      songIds: readonly number[];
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
    }
  | {
      kind: 'genre';
      id: string;
      title: string;
      subtitle: string;
      href: string;
      genre: GroupSummary;
      isSynced: false;
      hasLocal: boolean;
      lastPlayedAtMs: number;
      addedAtMs: number;
      searchTerms: string[];
    }
  | {
      kind: 'decade';
      id: string;
      title: string;
      subtitle: string;
      href: string;
      decade: GroupSummary;
      isSynced: false;
      hasLocal: boolean;
      lastPlayedAtMs: number;
      addedAtMs: number;
      searchTerms: string[];
    };

export type PlayStatsOverlay = ReadonlyMap<
  number,
  {
    playCount?: number | null;
    lastPlayedAtUtc?: string | null;
  }
>;

export type BuildLibraryFeedBaseInput = {
  /** Whether the active user is an admin (controls Local Files and Spotify Liked visibility). */
  isAdmin: boolean;
  /** The Tracks list's base (built songs + NeedsReview scanned local files). */
  trackListSongs: readonly ApiSong[];
  /** Built album cards. */
  albums: readonly AlbumSummary[];
  /** Built lead artist groups. */
  artists: readonly GroupSummary[];
  /** Built normalized genre groups. */
  genres?: readonly GroupSummary[];
  /** Built release decade groups. */
  decades?: readonly GroupSummary[];
  /** Own and synced playlists. */
  playlists: readonly LibraryPlaylist[];
  /** Lookup for resolving playlist song ids. */
  songsById: ReadonlyMap<number, ApiSong>;
};

export type LibraryFeedBase = {
  isAdmin: boolean;
  /** Base collection items computed from server-fetched song fields. */
  items: readonly LibraryCollectionItem[];
  /** O(1) lookup from collection item id to its index in {@link items}. */
  itemIndexById: ReadonlyMap<string, number>;
  /** Reverse index from song id to affected collection item ids. */
  songToCollectionIds: ReadonlyMap<number, readonly string[]>;
  /** Scanned local files (`originKind === 'Scanned'`) count, for Local Files banner/badge. */
  localTrackCount: number;
  /** Scanned local files currently at `NeedsReview`. */
  localNeedsReviewCount: number;
  /** Whether at least one synced playlist or Spotify Liked collection is present. */
  hasSynced: boolean;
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

const baseLastPlayedAtUtc: (song: ApiSong) => string | null | undefined = (song) =>
  song.lastPlayedAtUtc;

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
 * Builds the structural base of the Library feed plus a reverse index from song id to affected
 * collection item ids. Reads only server-fetched song fields (never live like or play overlays),
 * so standard likes and track plays never trigger a full-library rebuild.
 */
export function buildLibraryFeedBase(input: BuildLibraryFeedBaseInput): LibraryFeedBase {
  const {
    isAdmin,
    trackListSongs,
    albums,
    artists,
    genres = [],
    decades = [],
    playlists,
    songsById
  } = input;

  const songCollections = new Map<number, Set<string>>();
  function indexSong(songId: number, collectionId: string) {
    let set = songCollections.get(songId);
    if (!set) {
      set = new Set<string>();
      songCollections.set(songId, set);
    }
    set.add(collectionId);
  }

  let spotifyLikedCount = 0;
  let spotifyLikedLastPlayed = 0;
  let spotifyLikedAdded = 0;
  let spotifyLikedHasLocal = false;

  if (isAdmin) {
    for (const song of trackListSongs) {
      if (!isSpotifyLiked(song)) continue;
      spotifyLikedCount += 1;
      const played = parseUtcMs(baseLastPlayedAtUtc(song));
      if (played > spotifyLikedLastPlayed) spotifyLikedLastPlayed = played;
      const added = parseUtcMs(song.spotifyLikedAtUtc ?? song.spotifyAddedAtUtc);
      if (added > spotifyLikedAdded) spotifyLikedAdded = added;
      if (isLocalFile(song)) spotifyLikedHasLocal = true;
      indexSong(song.id, 'virtual:spotify-liked');
    }
  }

  const localStats = isAdmin
    ? summarizeScannedLocalFiles(trackListSongs)
    : { total: 0, needsReview: 0 };

  const artistIdsByLabelKey = new Map<string, string[]>();
  const fallbackArtistKeys = new Map<string, { labelKey: string; itemId: string }[]>();
  for (const artist of artists) {
    const itemId = `artist:${artist.key}`;
    const labelKey = artist.label.trim().toLowerCase();
    const keyKey = artist.key.trim().toLowerCase();
    let list = artistIdsByLabelKey.get(labelKey);
    if (!list) {
      list = [];
      artistIdsByLabelKey.set(labelKey, list);
    }
    list.push(itemId);
    if (keyKey !== labelKey) {
      let fb = fallbackArtistKeys.get(keyKey);
      if (!fb) {
        fb = [];
        fallbackArtistKeys.set(keyKey, fb);
      }
      fb.push({ labelKey, itemId });
    }
  }

  const songIdsByFallbackKey = new Map<string, Set<number>>();
  function recordFallbackSong(key: string, songId: number) {
    let set = songIdsByFallbackKey.get(key);
    if (!set) {
      set = new Set<number>();
      songIdsByFallbackKey.set(key, set);
    }
    set.add(songId);
  }

  // Artist signals follow the same credited-song membership as buildArtistGroups: every artist
  // credited on a song (guest spots included) inherits its plays and scanned-local presence, and
  // the album's added date. One pass over the album songs, not a re-scan per artist.
  const artistMeta = new Map<
    string,
    { lastPlayedAtMs: number; addedAtMs: number; hasLocal: boolean }
  >();
  function credit(key: string, played: number, addedAtMs: number, local: boolean) {
    const prev = artistMeta.get(key);
    if (!prev) {
      artistMeta.set(key, { lastPlayedAtMs: played, addedAtMs, hasLocal: local });
      return;
    }
    if (played > prev.lastPlayedAtMs) prev.lastPlayedAtMs = played;
    if (addedAtMs > prev.addedAtMs) prev.addedAtMs = addedAtMs;
    if (local) prev.hasLocal = true;
  }

  const genreMeta = new Map<
    string,
    { lastPlayedAtMs: number; addedAtMs: number; hasLocal: boolean }
  >();
  const decadeMeta = new Map<
    string,
    { lastPlayedAtMs: number; addedAtMs: number; hasLocal: boolean }
  >();
  function creditBucket(
    map: Map<string, { lastPlayedAtMs: number; addedAtMs: number; hasLocal: boolean }>,
    key: string,
    played: number,
    addedAtMs: number,
    local: boolean
  ) {
    const prev = map.get(key);
    if (!prev) {
      map.set(key, { lastPlayedAtMs: played, addedAtMs, hasLocal: local });
      return;
    }
    if (played > prev.lastPlayedAtMs) prev.lastPlayedAtMs = played;
    if (addedAtMs > prev.addedAtMs) prev.addedAtMs = addedAtMs;
    if (local) prev.hasLocal = true;
  }
  const hasGenres = genres.length > 0;
  const hasDecades = decades.length > 0;
  const genreIds = new Map(genres.map((g) => [g.key.trim().toLowerCase(), `genre:${g.key}`]));
  const decadeIds = new Map(decades.map((d) => [d.key.trim().toLowerCase(), `decade:${d.key}`]));

  const albumItems: LibraryCollectionItem[] = albums.map((album) => {
    const albumId = `album:${album.key}`;
    const albumArtistKey = album.artist.trim().toLowerCase();
    const albumArtistIds = artistIdsByLabelKey.get(albumArtistKey);
    const trackAlbumArtistFallback = fallbackArtistKeys.has(albumArtistKey);
    let lastPlayedAtMs = 0;
    let hasLocal = false;
    const addedAtMs = parseUtcMs(album.addedAtUtc);
    for (const song of album.songs) {
      const played = parseUtcMs(baseLastPlayedAtUtc(song));
      const local = isLocalFile(song);
      if (played > lastPlayedAtMs) lastPlayedAtMs = played;
      if (local) hasLocal = true;
      indexSong(song.id, albumId);
      if (albumArtistIds) {
        for (const artistId of albumArtistIds) indexSong(song.id, artistId);
      }
      if (trackAlbumArtistFallback) recordFallbackSong(albumArtistKey, song.id);
      for (const label of discreteArtistsForSong(song)) {
        const normKey = label.trim().toLowerCase();
        credit(normKey, played, addedAtMs, local);
        const artistIds = artistIdsByLabelKey.get(normKey);
        if (artistIds) {
          for (const artistId of artistIds) indexSong(song.id, artistId);
        }
        if (fallbackArtistKeys.has(normKey)) recordFallbackSong(normKey, song.id);
      }
      if (hasGenres) {
        for (const g of genresForSong(song)) {
          creditBucket(genreMeta, g.toLowerCase(), played, addedAtMs, local);
          const genreId = genreIds.get(g.toLowerCase());
          if (genreId) indexSong(song.id, genreId);
        }
      }
      if (hasDecades) {
        const decadeKey = decadeKeyForYear(song.year);
        creditBucket(decadeMeta, decadeKey, played, addedAtMs, local);
        const decadeId = decadeIds.get(decadeKey);
        if (decadeId) indexSong(song.id, decadeId);
      }
    }
    credit(albumArtistKey, lastPlayedAtMs, addedAtMs, hasLocal);

    return {
      kind: 'album',
      id: albumId,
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

  if (fallbackArtistKeys.size > 0) {
    for (const [keyKey, entries] of fallbackArtistKeys) {
      const songIds = songIdsByFallbackKey.get(keyKey);
      if (!songIds) continue;
      for (const { labelKey, itemId } of entries) {
        if (artistMeta.has(labelKey)) continue;
        for (const songId of songIds) indexSong(songId, itemId);
      }
    }
  }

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
    const playlistId = `playlist:${playlist.id}`;
    let lastPlayedAtMs = 0;
    let hasLocal = false;
    for (const songId of playlist.songIds) {
      const song = songsById.get(songId);
      if (!song) continue;
      const played = parseUtcMs(baseLastPlayedAtUtc(song));
      if (played > lastPlayedAtMs) lastPlayedAtMs = played;
      if (isLocalFile(song)) hasLocal = true;
      indexSong(songId, playlistId);
    }
    const addedAtMs = Math.max(
      parseUtcMs(playlist.updatedAtUtc),
      parseUtcMs(playlist.createdAtUtc),
      parseUtcMs(playlist.source?.lastSyncedAtUtc)
    );
    const synced = isSynced(playlist);
    const provider = playlist.source ? sourceLabel(playlist.source.type) : 'You';

    return {
      kind: 'playlist',
      id: playlistId,
      title: playlist.name,
      subtitle: synced ? 'Playlist · Synced' : 'Playlist · You',
      href: `/playlists/${playlist.id}`,
      playlist,
      isSynced: synced,
      hasLocal,
      lastPlayedAtMs,
      addedAtMs,
      searchTerms: [
        playlist.name,
        'Playlist',
        provider,
        synced ? 'Synced' : 'You',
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

  const genreItems: LibraryCollectionItem[] = genres.map((genre) => {
    const meta = genreMeta.get(genre.key.trim().toLowerCase()) ?? {
      lastPlayedAtMs: 0,
      addedAtMs: 0,
      hasLocal: false
    };
    const albumCountLabel = `${genre.albumCount.toLocaleString()} ${genre.albumCount === 1 ? 'album' : 'albums'}`;
    return {
      kind: 'genre',
      id: `genre:${genre.key}`,
      title: genre.label,
      subtitle: `Genre · ${albumCountLabel} · ${trackCountText(genre.trackCount)}`,
      href: `/library?genre=${encodeURIComponent(genre.key)}`,
      genre,
      isSynced: false,
      hasLocal: meta.hasLocal,
      lastPlayedAtMs: meta.lastPlayedAtMs,
      addedAtMs: meta.addedAtMs,
      searchTerms: [genre.label, 'Genre']
    };
  });

  const decadeItems: LibraryCollectionItem[] = decades.map((decade) => {
    const meta = decadeMeta.get(decade.key.trim().toLowerCase()) ?? {
      lastPlayedAtMs: 0,
      addedAtMs: 0,
      hasLocal: false
    };
    const albumCountLabel = `${decade.albumCount.toLocaleString()} ${decade.albumCount === 1 ? 'album' : 'albums'}`;
    return {
      kind: 'decade',
      id: `decade:${decade.key}`,
      title: decade.label,
      subtitle: `Decade · ${albumCountLabel} · ${trackCountText(decade.trackCount)}`,
      href: `/library?decade=${encodeURIComponent(decade.key)}`,
      decade,
      isSynced: false,
      hasLocal: meta.hasLocal,
      lastPlayedAtMs: meta.lastPlayedAtMs,
      addedAtMs: meta.addedAtMs,
      searchTerms: [decade.label, 'Decade']
    };
  });

  const items: LibraryCollectionItem[] = [
    ...playlistItems,
    ...extraVirtuals,
    ...albumItems,
    ...artistItems,
    ...genreItems,
    ...decadeItems
  ];

  const itemIndexById = new Map<string, number>();
  for (let i = 0; i < items.length; i++) {
    itemIndexById.set(items[i].id, i);
  }

  const songToCollectionIds = new Map<number, readonly string[]>();
  for (const [songId, ids] of songCollections) {
    songToCollectionIds.set(songId, [...ids]);
  }

  const hasSynced =
    playlistItems.some((item) => item.isSynced) || (isAdmin && spotifyLikedCount > 0);

  return {
    isAdmin,
    items,
    itemIndexById,
    songToCollectionIds,
    localTrackCount: localStats.total,
    localNeedsReviewCount: localStats.needsReview,
    hasSynced
  };
}

/**
 * Builds the pinned virtual rows (Liked Songs, plus Local Files for admins) in O(1) time.
 */
export function buildLibraryPinned(
  base: Pick<LibraryFeedBase, 'isAdmin' | 'localTrackCount' | 'localNeedsReviewCount'>,
  likedCount: number
): LibraryPinnedItem[] {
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

  if (base.isAdmin) {
    pinned.push({
      kind: 'pinned-local',
      id: 'pinned:local',
      title: 'Local Files',
      subtitle: `Watched folder · ${trackCountText(base.localTrackCount, 'file')}`,
      href: '/tracks?f=local',
      trackCount: base.localTrackCount,
      needsReviewCount: base.localNeedsReviewCount,
      pinned: true,
      searchTerms: ['Local Files', 'Watched folder', 'Scanned', 'Folder', 'Local']
    });
  }

  return pinned;
}

/**
 * Layers live play-stat overrides onto a {@link LibraryFeedBase} in O(|playStats|) time using the
 * reverse index. Returns `base.items` directly when no collection timestamp changes.
 */
export function applyLibraryFeedPlayStats(
  base: LibraryFeedBase,
  playStats: PlayStatsOverlay
): LibraryCollectionItem[] {
  if (playStats.size === 0) return base.items as LibraryCollectionItem[];

  let nextItems: LibraryCollectionItem[] | null = null;
  for (const [songId, stats] of playStats) {
    const collectionIds = base.songToCollectionIds.get(songId);
    if (!collectionIds) continue;
    const played = parseUtcMs(stats.lastPlayedAtUtc);
    if (played === 0) continue;
    for (const id of collectionIds) {
      const idx = base.itemIndexById.get(id);
      if (idx === undefined) continue;
      const current = (nextItems ?? base.items)[idx];
      if (played > current.lastPlayedAtMs) {
        nextItems ??= base.items.slice();
        nextItems[idx] = { ...current, lastPlayedAtMs: played };
      }
    }
  }

  return nextItems ?? (base.items as LibraryCollectionItem[]);
}

/**
 * Builds the synthetic "Downloaded Songs" virtual collection for individually downloaded tracks
 * (the `PICKED` collection in `downloadsStore`).
 */
export function buildDownloadedSongsItem(
  songIds: readonly number[],
  songsById: ReadonlyMap<number, ApiSong>,
  playStatsOf?: PlayStatsLookup
): Extract<LibraryCollectionItem, { kind: 'downloaded-songs' }> {
  let lastPlayedAtMs = 0;
  let addedAtMs = 0;
  let hasLocal = false;
  for (const id of songIds) {
    const song = songsById.get(id);
    if (!song) continue;
    const played = parseUtcMs(
      playStatsOf ? playStatsOf(song).lastPlayedAtUtc : baseLastPlayedAtUtc(song)
    );
    if (played > lastPlayedAtMs) lastPlayedAtMs = played;
    const added = songAddedTime(song);
    if (added > addedAtMs) addedAtMs = added;
    if (isLocalFile(song)) hasLocal = true;
  }
  const count = songIds.length;
  return {
    kind: 'downloaded-songs',
    id: 'virtual:downloaded-songs',
    title: 'Downloaded Songs',
    subtitle: `${count.toLocaleString()} individual ${count === 1 ? 'song' : 'songs'}`,
    href: '/tracks?f=downloaded',
    trackCount: count,
    songIds,
    isSynced: false,
    hasLocal,
    lastPlayedAtMs,
    addedAtMs,
    searchTerms: ['Downloaded Songs', 'Downloaded', 'Offline', 'Songs']
  };
}

/**
 * Filter pills available for this user's Library. Non-admins never see `local`.
 */
export function availableLibraryFilters(opts: {
  isAdmin: boolean;
  hasSynced: boolean;
  hasDownloaded?: boolean;
}): LibraryFilter[] {
  const pills: LibraryFilter[] = ['playlists', 'albums', 'artists', 'genres', 'decades'];
  if (opts.hasDownloaded) pills.push('downloaded');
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

function pinnedMatchesFilter(
  item: LibraryPinnedItem,
  filter: LibraryFilter | null,
  downloadedCollectionIds?: ReadonlySet<string>
): boolean {
  if (filter === null) return true;
  if (filter === 'playlists') return item.kind === 'pinned-liked';
  if (filter === 'local') return item.kind === 'pinned-local';
  if (filter === 'downloaded') {
    return item.kind === 'pinned-liked' && Boolean(downloadedCollectionIds?.has('favourites'));
  }
  return false;
}

function itemMatchesFilter(
  item: LibraryCollectionItem,
  filter: LibraryFilter | null,
  downloadedCollectionIds?: ReadonlySet<string>
): boolean {
  if (item.kind === 'downloaded-songs' && item.title === 'Offline Songs') {
    return filter === null || filter === 'playlists' || filter === 'downloaded';
  }
  if (filter === null) {
    return item.kind !== 'downloaded-songs' && item.kind !== 'genre' && item.kind !== 'decade';
  }
  switch (filter) {
    case 'playlists':
      return item.kind === 'playlist' || item.kind === 'spotify-liked';
    case 'albums':
      return item.kind === 'album';
    case 'artists':
      return item.kind === 'artist';
    case 'genres':
      return item.kind === 'genre';
    case 'decades':
      return item.kind === 'decade';
    case 'downloaded':
      if (item.kind === 'downloaded-songs') return true;
      if (item.kind === 'album' || item.kind === 'playlist') {
        return Boolean(downloadedCollectionIds?.has(item.id));
      }
      return false;
    case 'local':
      return item.hasLocal && item.kind !== 'genre' && item.kind !== 'decade';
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

export type QueryLibraryPinnedOptions = {
  filter: LibraryFilter | null;
  query: string;
  downloadedCollectionIds?: ReadonlySet<string>;
};

export type QueryLibraryFeedOptions = QueryLibraryPinnedOptions & {
  sort: LibrarySort;
};

/**
 * Applies the active filter pill and multi-term search query to pinned rows without touching or
 * re-sorting collection items.
 */
export function queryLibraryPinned(
  pinned: readonly LibraryPinnedItem[],
  options: QueryLibraryPinnedOptions
): LibraryPinnedItem[] {
  const terms = searchTerms(options.query);
  const filteredPinned = pinned.filter((item) =>
    pinnedMatchesFilter(item, options.filter, options.downloadedCollectionIds)
  );
  return terms.length === 0
    ? filteredPinned
    : filterBySearch(indexForSearch(filteredPinned, pinnedSearchFields, pinnedSearchCache), terms);
}

/**
 * Applies the active filter pill, sort order, and multi-term search query to collection items.
 */
export function queryLibraryItems(
  items: readonly LibraryCollectionItem[],
  options: QueryLibraryFeedOptions
): LibraryCollectionItem[] {
  const terms = searchTerms(options.query);
  const filteredItems = items.filter((item) =>
    itemMatchesFilter(item, options.filter, options.downloadedCollectionIds)
  );
  const matchedItems =
    terms.length === 0
      ? filteredItems
      : filterBySearch(indexForSearch(filteredItems, itemSearchFields, itemSearchCache), terms);
  return [...matchedItems].sort((a, b) => compareLibraryItems(a, b, options.sort));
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
