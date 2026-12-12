import { afterEach, describe, expect, it, vi } from 'vitest';
import type { AlbumSummary, ApiSong, GroupSummary, LibraryPlaylist } from '#lib/api-client.ts';
import {
  applyLibraryFeedPlayStats,
  availableLibraryFilters,
  buildDownloadedSongsItem,
  buildLibraryFeed,
  buildLibraryFeedBase,
  buildLibraryPinned,
  compareLibraryItems,
  queryLibraryFeed,
  queryLibraryItems,
  queryLibraryPinned,
  readLibrarySort,
  readLibraryViewMode,
  summarizeScannedLocalFiles,
  toggleLibraryFilter,
  writeLibrarySort,
  writeLibraryViewMode,
  type LibraryCollectionItem
} from './library-feed';

function song(overrides: Partial<ApiSong> & { id: number }): ApiSong {
  return {
    sourcePath: `/music/source/${overrides.id}.flac`,
    destinationPath: `/music/library/${overrides.id}.flac`,
    isBuilt: true,
    fileName: `${overrides.id}.flac`,
    fileSizeBytes: 10_000_000,
    artist: 'Neon Harbor',
    albumArtist: 'Neon Harbor',
    album: 'Midnight Transit',
    title: `Track ${overrides.id}`,
    enrichmentStatus: 'Enriched',
    originKind: 'Downloaded',
    originSource: 'DirectUrl',
    ...overrides
  };
}

function album(
  overrides: Partial<AlbumSummary> & { key: string; title: string; artist: string }
): AlbumSummary {
  const songs = overrides.songs ?? [];
  return {
    folderKeys: [overrides.key],
    nameKey: `${overrides.artist.toLowerCase()}::${overrides.title.toLowerCase()}`,
    year: 2024,
    trackCount: songs.length,
    durationSeconds: songs.length * 200,
    byteSize: songs.length * 10_000_000,
    genre: null,
    label: null,
    catalogNumber: null,
    upc: null,
    releaseDate: null,
    musicBrainzReleaseId: null,
    coverSongId: songs[0]?.id ?? null,
    addedAtUtc: '2026-01-10T00:00:00Z',
    playCount: 0,
    trackIds: songs.map((s) => s.id),
    coverUrl: null,
    songs,
    ...overrides
  };
}

function artist(overrides: Partial<GroupSummary> & { key: string; label: string }): GroupSummary {
  return {
    albumCount: 1,
    trackCount: 2,
    durationSeconds: 400,
    byteSize: 20_000_000,
    coverArtist: overrides.label,
    coverTitle: 'Album',
    coverUrl: null,
    ...overrides
  };
}

function playlist(
  overrides: Partial<LibraryPlaylist> & { id: number; name: string }
): LibraryPlaylist {
  return {
    source: null,
    songIds: [],
    addedSongIds: [],
    missingCount: 0,
    exportToLibrary: false,
    createdAtUtc: '2026-01-01T00:00:00Z',
    updatedAtUtc: '2026-01-05T00:00:00Z',
    ...overrides
  };
}

const defaultPlayStats = (s: ApiSong) => ({
  playCount: s.playCount ?? 0,
  lastPlayedAtUtc: s.lastPlayedAtUtc ?? null
});

describe('summarizeScannedLocalFiles', () => {
  it('strictly counts originKind === Scanned tracks and their NeedsReview subset', () => {
    const songs = [
      song({ id: 1, originKind: 'Scanned', enrichmentStatus: 'Enriched' }),
      song({ id: 2, originKind: 'Scanned', enrichmentStatus: 'NeedsReview', isBuilt: false }),
      song({ id: 3, originKind: 'Scanned', enrichmentStatus: 'needsreview', isBuilt: false }),
      song({ id: 4, originKind: 'Downloaded', enrichmentStatus: 'NeedsReview' }),
      song({ id: 5, originKind: 'Synced', enrichmentStatus: 'Enriched' }),
      song({ id: 6, originKind: null, enrichmentStatus: 'Enriched' })
    ];

    expect(summarizeScannedLocalFiles(songs)).toEqual({ total: 3, needsReview: 2 });
  });
});

describe('buildLibraryFeed & queryLibraryFeed', () => {
  const s1 = song({
    id: 1,
    artist: 'Neon Harbor',
    albumArtist: 'Neon Harbor',
    album: 'Midnight Transit',
    likedAtUtc: '2026-02-01T10:00:00Z',
    spotifyLikedAtUtc: '2026-01-20T10:00:00Z',
    lastPlayedAtUtc: '2026-03-10T12:00:00Z',
    playCount: 5,
    originKind: 'Downloaded'
  });
  const s2 = song({
    id: 2,
    artist: 'Kestrel Bay',
    albumArtist: 'Kestrel Bay',
    album: 'Paper Satellites',
    likedAtUtc: '2026-02-05T10:00:00Z',
    lastPlayedAtUtc: '2026-03-12T08:00:00Z',
    playCount: 3,
    originKind: 'Scanned',
    enrichmentStatus: 'Enriched'
  });
  const s3 = song({
    id: 3,
    artist: 'Kestrel Bay',
    albumArtist: 'Kestrel Bay',
    album: 'Tape Sketches',
    originKind: 'Scanned',
    enrichmentStatus: 'NeedsReview',
    isBuilt: false
  });
  const s4 = song({
    id: 4,
    artist: 'Björk',
    albumArtist: 'Björk',
    album: 'Homogenic',
    lastPlayedAtUtc: null,
    playCount: 0,
    originKind: 'Downloaded'
  });

  const albums: AlbumSummary[] = [
    album({
      key: '/music/neon-harbor/midnight-transit',
      title: 'Midnight Transit',
      artist: 'Neon Harbor',
      addedAtUtc: '2026-01-15T00:00:00Z',
      songs: [s1]
    }),
    album({
      key: '/music/kestrel-bay/paper-satellites',
      title: 'Paper Satellites',
      artist: 'Kestrel Bay',
      addedAtUtc: '2026-02-20T00:00:00Z',
      songs: [s2]
    }),
    album({
      key: '/music/bjork/homogenic',
      title: 'Homogenic',
      artist: 'Björk',
      addedAtUtc: '2026-03-01T00:00:00Z',
      songs: [s4]
    })
  ];

  const artists: GroupSummary[] = [
    artist({ key: 'Neon Harbor', label: 'Neon Harbor', albumCount: 1 }),
    artist({ key: 'Kestrel Bay', label: 'Kestrel Bay', albumCount: 2 }),
    artist({ key: 'Björk', label: 'Björk', albumCount: 1 })
  ];

  const playlists: LibraryPlaylist[] = [
    playlist({
      id: 10,
      name: 'Late Night Focus',
      songIds: [1],
      updatedAtUtc: '2026-03-05T00:00:00Z'
    }),
    playlist({
      id: 11,
      name: 'Midnight Grooves',
      source: {
        id: 50,
        type: 'spotifyPlaylist',
        name: 'Midnight Grooves',
        autoSync: true,
        lastSyncedAtUtc: '2026-03-11T00:00:00Z'
      },
      songIds: [2],
      updatedAtUtc: '2026-03-11T00:00:00Z'
    })
  ];

  const songsById = new Map<number, ApiSong>([
    [1, s1],
    [2, s2],
    [3, s3],
    [4, s4]
  ]);

  it('pins Liked Songs and Local Files for admins, and hides Local Files + Spotify Liked for friends', () => {
    const adminFeed = buildLibraryFeed({
      isAdmin: true,
      trackListSongs: [s1, s2, s3, s4],
      albums,
      artists,
      playlists,
      songsById,
      playStatsOf: defaultPlayStats
    });

    expect(adminFeed.pinned.map((p) => p.kind)).toEqual(['pinned-liked', 'pinned-local']);
    expect(adminFeed.likedCount).toBe(2);
    expect(adminFeed.localTrackCount).toBe(2);
    expect(adminFeed.localNeedsReviewCount).toBe(1);
    expect(adminFeed.items.some((i) => i.kind === 'spotify-liked')).toBe(true);

    const friendFeed = buildLibraryFeed({
      isAdmin: false,
      trackListSongs: [s1, s2, s4],
      albums,
      artists,
      playlists,
      songsById,
      playStatsOf: defaultPlayStats
    });

    expect(friendFeed.pinned.map((p) => p.kind)).toEqual(['pinned-liked']);
    expect(friendFeed.localTrackCount).toBe(0);
    expect(friendFeed.items.some((i) => i.kind === 'spotify-liked')).toBe(false);
    expect(availableLibraryFilters({ isAdmin: false, hasSynced: true })).not.toContain('local');
    expect(availableLibraryFilters({ isAdmin: true, hasSynced: true })).toEqual([
      'playlists',
      'albums',
      'artists',
      'local',
      'synced'
    ]);
  });

  it('sorts by Recents using live playStatsOf overrides, Recently added, and Alphabetical', () => {
    // Override s1 with a brand-new live play timestamp newer than s2
    const feed = buildLibraryFeed({
      isAdmin: true,
      trackListSongs: [s1, s2, s3, s4],
      albums,
      artists,
      playlists,
      songsById,
      playStatsOf: (s) =>
        s.id === 1 ? { playCount: 6, lastPlayedAtUtc: '2026-03-15T18:00:00Z' } : defaultPlayStats(s)
    });

    const recents = queryLibraryFeed(feed, { filter: 'albums', sort: 'recents', query: '' });
    expect(recents.items.map((i) => i.title)).toEqual([
      'Midnight Transit',
      'Paper Satellites',
      'Homogenic'
    ]);

    const added = queryLibraryFeed(feed, { filter: 'albums', sort: 'added', query: '' });
    expect(added.items.map((i) => i.title)).toEqual([
      'Homogenic',
      'Paper Satellites',
      'Midnight Transit'
    ]);

    const alpha = queryLibraryFeed(feed, { filter: 'albums', sort: 'alphabetical', query: '' });
    expect(alpha.items.map((i) => i.title)).toEqual([
      'Homogenic',
      'Midnight Transit',
      'Paper Satellites'
    ]);
  });

  it('filters cleanly by Playlists, Albums, Artists, Local, and Synced, and clears on re-tap', () => {
    const feed = buildLibraryFeed({
      isAdmin: true,
      trackListSongs: [s1, s2, s3, s4],
      albums,
      artists,
      playlists,
      songsById,
      playStatsOf: defaultPlayStats
    });

    expect(toggleLibraryFilter(null, 'albums')).toBe('albums');
    expect(toggleLibraryFilter('albums', 'albums')).toBeNull();
    expect(toggleLibraryFilter('albums', 'playlists')).toBe('playlists');

    const playlistsOnly = queryLibraryFeed(feed, {
      filter: 'playlists',
      sort: 'recents',
      query: ''
    });
    expect(playlistsOnly.pinned.map((p) => p.kind)).toEqual(['pinned-liked']);
    expect(
      playlistsOnly.items.every((i) => i.kind === 'playlist' || i.kind === 'spotify-liked')
    ).toBe(true);

    const localOnly = queryLibraryFeed(feed, { filter: 'local', sort: 'recents', query: '' });
    expect(localOnly.pinned.map((p) => p.kind)).toEqual(['pinned-local']);
    expect(localOnly.items.map((i) => i.title).sort()).toEqual([
      'Kestrel Bay',
      'Midnight Grooves',
      'Paper Satellites'
    ]);

    const syncedOnly = queryLibraryFeed(feed, { filter: 'synced', sort: 'recents', query: '' });
    expect(syncedOnly.pinned).toEqual([]);
    expect(syncedOnly.items.map((i) => i.title).sort()).toEqual([
      'Midnight Grooves',
      'Spotify Liked'
    ]);

    const artistsOnly = queryLibraryFeed(feed, {
      filter: 'artists',
      sort: 'alphabetical',
      query: ''
    });
    expect(artistsOnly.pinned).toEqual([]);
    expect(artistsOnly.items.map((i) => i.title)).toEqual(['Björk', 'Kestrel Bay', 'Neon Harbor']);
  });

  it('supports accent-folded multi-term search across pinned and collection items', () => {
    const feed = buildLibraryFeed({
      isAdmin: true,
      trackListSongs: [s1, s2, s3, s4],
      albums,
      artists,
      playlists,
      songsById,
      playStatsOf: defaultPlayStats
    });

    const accent = queryLibraryFeed(feed, { filter: null, sort: 'recents', query: 'bjork' });
    expect(accent.pinned).toEqual([]);
    expect(accent.items.map((i) => i.title).sort()).toEqual(['Björk', 'Homogenic']);

    const localSearch = queryLibraryFeed(feed, { filter: null, sort: 'recents', query: 'watched' });
    expect(localSearch.pinned.map((p) => p.kind)).toEqual(['pinned-local']);
  });
});

describe('persisted library view & sort preferences', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('reads and writes view mode and sort safely when localStorage works or throws', () => {
    const store = new Map<string, string>();
    vi.stubGlobal('localStorage', {
      getItem: (k: string) => store.get(k) ?? null,
      setItem: (k: string, v: string) => void store.set(k, v)
    });

    expect(readLibraryViewMode()).toBe('list');
    writeLibraryViewMode('grid');
    expect(readLibraryViewMode()).toBe('grid');

    expect(readLibrarySort()).toBe('recents');
    writeLibrarySort('alphabetical');
    expect(readLibrarySort()).toBe('alphabetical');

    // Throwing storage falls back cleanly without throwing
    vi.stubGlobal('localStorage', {
      getItem: () => {
        throw new Error('denied');
      },
      setItem: () => {
        throw new Error('denied');
      }
    });
    vi.stubGlobal('sessionStorage', {
      getItem: () => {
        throw new Error('denied');
      },
      setItem: () => {
        throw new Error('denied');
      }
    });
    expect(() => writeLibraryViewMode('list')).not.toThrow();
    expect(readLibraryViewMode()).toBe('list');
    expect(readLibrarySort()).toBe('recents');
  });
});

describe('artist signals', () => {
  it('credits a guest appearance to the guest artist, as buildArtistGroups does', () => {
    const solo = song({ id: 10, artist: 'Alice', albumArtist: 'Alice', album: 'Solo' });
    const guest = song({
      id: 11,
      artist: 'Bob feat. Alice',
      artists: 'Bob;Alice',
      albumArtist: 'Bob',
      album: 'Duets',
      originKind: 'Scanned',
      lastPlayedAtUtc: '2026-03-01T00:00:00Z'
    });
    const feed = buildLibraryFeed({
      isAdmin: true,
      trackListSongs: [solo, guest],
      albums: [
        album({ key: 'a', title: 'Solo', artist: 'Alice', songs: [solo] }),
        album({ key: 'b', title: 'Duets', artist: 'Bob', songs: [guest] })
      ],
      artists: [artist({ key: 'Alice', label: 'Alice' }), artist({ key: 'Bob', label: 'Bob' })],
      playlists: [],
      songsById: new Map([
        [10, solo],
        [11, guest]
      ]),
      playStatsOf: defaultPlayStats
    });
    const alice = feed.items.find((i) => i.kind === 'artist' && i.title === 'Alice');
    expect(alice?.hasLocal).toBe(true);
    expect(alice?.lastPlayedAtMs).toBe(Date.parse('2026-03-01T00:00:00Z'));
  });
});

describe('compareLibraryItems & search cache regressions', () => {
  afterEach(() => vi.restoreAllMocks());

  function collectionItem(
    id: string,
    title: string,
    overrides: { lastPlayedAtMs?: number; addedAtMs?: number } = {}
  ): LibraryCollectionItem {
    return {
      kind: 'artist',
      id,
      title,
      subtitle: 'Artist',
      href: `/artists/${id}`,
      artist: artist({ key: id, label: title }),
      isSynced: false,
      hasLocal: false,
      lastPlayedAtMs: overrides.lastPlayedAtMs ?? 0,
      addedAtMs: overrides.addedAtMs ?? 0,
      searchTerms: [title]
    };
  }

  it('matches localeCompare ordering across mixed-case, accented, and tied titles', () => {
    const items: LibraryCollectionItem[] = [
      collectionItem('artist:z', 'Éclair'),
      collectionItem('artist:b', 'eclair'),
      collectionItem('artist:a', 'eclair'),
      collectionItem('artist:c', 'Björk'),
      collectionItem('artist:d', 'bjork'),
      collectionItem('artist:e', 'Café'),
      collectionItem('artist:f', 'cafe'),
      collectionItem('artist:g', 'Alpha')
    ];

    const expectedByLocaleCompare = [...items].sort(
      (a, b) =>
        a.title.localeCompare(b.title, undefined, { sensitivity: 'base' }) ||
        a.id.localeCompare(b.id)
    );

    const alphaSorted = [...items].sort((a, b) => compareLibraryItems(a, b, 'alphabetical'));
    const addedSorted = [...items].sort((a, b) => compareLibraryItems(a, b, 'added'));
    const recentsSorted = [...items].sort((a, b) => compareLibraryItems(a, b, 'recents'));

    expect(alphaSorted.map((i) => i.id)).toEqual(expectedByLocaleCompare.map((i) => i.id));
    expect(addedSorted.map((i) => i.id)).toEqual(expectedByLocaleCompare.map((i) => i.id));
    expect(recentsSorted.map((i) => i.id)).toEqual(expectedByLocaleCompare.map((i) => i.id));
  });

  it('uses hoisted Intl.Collator instances instead of String.prototype.localeCompare', () => {
    const items: LibraryCollectionItem[] = [
      collectionItem('artist:2', 'Café'),
      collectionItem('artist:1', 'cafe'),
      collectionItem('artist:3', 'Björk'),
      collectionItem('artist:4', 'Alpha')
    ];

    const localeCompareSpy = vi.spyOn(String.prototype, 'localeCompare');

    [...items].sort((a, b) => compareLibraryItems(a, b, 'alphabetical'));
    [...items].sort((a, b) => compareLibraryItems(a, b, 'added'));
    [...items].sort((a, b) => compareLibraryItems(a, b, 'recents'));

    expect(localeCompareSpy).not.toHaveBeenCalled();
  });

  it('reuses WeakMap-cached search entries across repeated queryLibraryFeed calls on the same feed', () => {
    const s1 = song({
      id: 101,
      artist: 'Neon Harbor',
      albumArtist: 'Neon Harbor',
      album: 'Midnight Transit',
      likedAtUtc: '2026-02-01T10:00:00Z',
      originKind: 'Scanned'
    });
    const s2 = song({
      id: 102,
      artist: 'Björk',
      albumArtist: 'Björk',
      album: 'Homogenic'
    });

    const buildFeed = () =>
      buildLibraryFeed({
        isAdmin: true,
        trackListSongs: [s1, s2],
        albums: [
          album({ key: 'k1', title: 'Midnight Transit', artist: 'Neon Harbor', songs: [s1] }),
          album({ key: 'k2', title: 'Homogenic', artist: 'Björk', songs: [s2] })
        ],
        artists: [
          artist({ key: 'Neon Harbor', label: 'Neon Harbor' }),
          artist({ key: 'Björk', label: 'Björk' })
        ],
        playlists: [playlist({ id: 20, name: 'Late Night Focus', songIds: [101] })],
        songsById: new Map([
          [101, s1],
          [102, s2]
        ]),
        playStatsOf: defaultPlayStats
      });

    const feed = buildFeed();
    const normalizeSpy = vi.spyOn(String.prototype, 'normalize');

    // First search populates both pinned and collection item WeakMap caches.
    const first = queryLibraryFeed(feed, { filter: null, sort: 'recents', query: 'bjork' });
    expect(first.items.map((i) => i.title).sort()).toEqual(['Björk', 'Homogenic']);
    expect(normalizeSpy.mock.calls.length).toBeGreaterThan(1);

    // Subsequent queries on the same feed only normalize the query string itself.
    normalizeSpy.mockClear();
    const second = queryLibraryFeed(feed, { filter: null, sort: 'alphabetical', query: 'neon' });
    expect(second.items.map((i) => i.title)).toEqual(['Midnight Transit', 'Neon Harbor']);
    expect(normalizeSpy).toHaveBeenCalledTimes(1);

    // Filter changes on the same feed also hit both pinned and item caches.
    normalizeSpy.mockClear();
    const third = queryLibraryFeed(feed, { filter: 'local', sort: 'recents', query: 'watched' });
    expect(third.pinned.map((p) => p.kind)).toEqual(['pinned-local']);
    expect(normalizeSpy).toHaveBeenCalledTimes(1);

    // A rebuilt feed with fresh item objects indexes the new objects normally.
    normalizeSpy.mockClear();
    const rebuiltFeed = buildFeed();
    const fourth = queryLibraryFeed(rebuiltFeed, { filter: null, sort: 'recents', query: 'bjork' });
    expect(fourth.items.map((i) => i.title).sort()).toEqual(['Björk', 'Homogenic']);
    expect(normalizeSpy.mock.calls.length).toBeGreaterThan(1);
  });
});

describe('buildLibraryFeedBase + incremental overlays', () => {
  const s1 = song({
    id: 1,
    artist: 'Neon Harbor',
    albumArtist: 'Neon Harbor',
    album: 'Midnight Transit',
    likedAtUtc: '2026-02-01T10:00:00Z',
    spotifyLikedAtUtc: '2026-01-20T10:00:00Z',
    lastPlayedAtUtc: '2026-03-10T12:00:00Z',
    playCount: 5,
    originKind: 'Downloaded'
  });
  const s2 = song({
    id: 2,
    artist: 'Kestrel Bay feat. Neon Harbor',
    artists: 'Kestrel Bay;Neon Harbor',
    albumArtist: 'Kestrel Bay',
    album: 'Paper Satellites',
    likedAtUtc: null,
    lastPlayedAtUtc: '2026-03-12T08:00:00Z',
    playCount: 3,
    originKind: 'Scanned',
    enrichmentStatus: 'Enriched'
  });
  const s3 = song({
    id: 3,
    artist: 'Kestrel Bay',
    albumArtist: 'Kestrel Bay',
    album: 'Tape Sketches',
    originKind: 'Scanned',
    enrichmentStatus: 'NeedsReview',
    isBuilt: false
  });
  const s4 = song({
    id: 4,
    artist: 'Björk',
    albumArtist: 'Björk',
    album: 'Homogenic',
    lastPlayedAtUtc: null,
    playCount: 0,
    originKind: 'Downloaded'
  });

  const albums: AlbumSummary[] = [
    album({
      key: '/music/neon-harbor/midnight-transit',
      title: 'Midnight Transit',
      artist: 'Neon Harbor',
      addedAtUtc: '2026-01-15T00:00:00Z',
      songs: [s1]
    }),
    album({
      key: '/music/kestrel-bay/paper-satellites',
      title: 'Paper Satellites',
      artist: 'Kestrel Bay',
      addedAtUtc: '2026-02-20T00:00:00Z',
      songs: [s2]
    }),
    album({
      key: '/music/bjork/homogenic',
      title: 'Homogenic',
      artist: 'Björk',
      addedAtUtc: '2026-03-01T00:00:00Z',
      songs: [s4]
    })
  ];

  const artists: GroupSummary[] = [
    artist({ key: 'Neon Harbor', label: 'Neon Harbor', albumCount: 1 }),
    artist({ key: 'Kestrel Bay', label: 'Kestrel Bay', albumCount: 2 }),
    artist({ key: 'Björk', label: 'Björk', albumCount: 1 })
  ];

  const playlists: LibraryPlaylist[] = [
    playlist({
      id: 10,
      name: 'Late Night Focus',
      songIds: [1, 2],
      updatedAtUtc: '2026-03-05T00:00:00Z'
    }),
    playlist({
      id: 11,
      name: 'Midnight Grooves',
      source: {
        id: 50,
        type: 'spotifyPlaylist',
        name: 'Midnight Grooves',
        autoSync: true,
        lastSyncedAtUtc: '2026-03-11T00:00:00Z'
      },
      songIds: [4],
      updatedAtUtc: '2026-03-11T00:00:00Z'
    })
  ];

  const songsById = new Map<number, ApiSong>([
    [1, s1],
    [2, s2],
    [3, s3],
    [4, s4]
  ]);

  it('produces bit-for-bit identical output to buildLibraryFeed across admin/friend modes, likes, and plays', () => {
    const playOverrides = new Map([
      [1, { playCount: 6, lastPlayedAtUtc: '2026-03-15T18:00:00Z' }],
      [2, { playCount: 4, lastPlayedAtUtc: '2026-03-16T09:00:00Z' }]
    ]);
    const likeOverrides = new Map<number, string | null>([
      [1, null],
      [2, '2026-03-16T10:00:00Z'],
      [4, '2026-03-16T11:00:00Z']
    ]);

    const likedAtOf = (s: ApiSong) =>
      likeOverrides.has(s.id) ? likeOverrides.get(s.id) : (s.likedAtUtc ?? null);
    const playStatsOf = (s: ApiSong) => playOverrides.get(s.id) ?? defaultPlayStats(s);

    for (const isAdmin of [true, false]) {
      const trackListSongs = isAdmin ? [s1, s2, s3, s4] : [s1, s2, s4];
      const expected = buildLibraryFeed({
        isAdmin,
        trackListSongs,
        albums,
        artists,
        playlists,
        songsById,
        playStatsOf,
        likedAtOf
      });

      const base = buildLibraryFeedBase({
        isAdmin,
        trackListSongs,
        albums,
        artists,
        playlists,
        songsById
      });
      const likedCount = trackListSongs.filter((s) => Boolean(likedAtOf(s))).length;
      const actual = {
        pinned: buildLibraryPinned(base, likedCount),
        items: applyLibraryFeedPlayStats(base, playOverrides),
        localTrackCount: base.localTrackCount,
        localNeedsReviewCount: base.localNeedsReviewCount,
        likedCount,
        hasSynced: base.hasSynced
      };

      expect(actual).toEqual(expected);
    }
  });

  it('builds a complete reverse index and updates only affected collection items on play', () => {
    const base = buildLibraryFeedBase({
      isAdmin: true,
      trackListSongs: [s1, s2, s3, s4],
      albums,
      artists,
      playlists,
      songsById
    });

    // s1 is in Midnight Transit, artist Neon Harbor, playlist 10, and Spotify Liked.
    expect([...(base.songToCollectionIds.get(1) ?? [])].sort()).toEqual([
      'album:/music/neon-harbor/midnight-transit',
      'artist:Neon Harbor',
      'playlist:10',
      'virtual:spotify-liked'
    ]);
    // s2 is in Paper Satellites, credited to both Kestrel Bay and guest Neon Harbor, and playlist 10.
    expect([...(base.songToCollectionIds.get(2) ?? [])].sort()).toEqual([
      'album:/music/kestrel-bay/paper-satellites',
      'artist:Kestrel Bay',
      'artist:Neon Harbor',
      'playlist:10'
    ]);

    // Empty play overlay returns the exact base.items reference.
    expect(applyLibraryFeedPlayStats(base, new Map())).toBe(base.items);

    // Playing s4 only updates Homogenic, Björk, and playlist 11; all other items keep identity.
    const playedAt = '2026-04-01T12:00:00Z';
    const nextItems = applyLibraryFeedPlayStats(
      base,
      new Map([[4, { playCount: 1, lastPlayedAtUtc: playedAt }]])
    );
    expect(nextItems).not.toBe(base.items);
    const affected = new Set(['album:/music/bjork/homogenic', 'artist:Björk', 'playlist:11']);
    for (let i = 0; i < base.items.length; i++) {
      if (affected.has(base.items[i].id)) {
        expect(nextItems[i].lastPlayedAtMs).toBe(Date.parse(playedAt));
      } else {
        expect(nextItems[i]).toBe(base.items[i]);
      }
    }
  });

  it('split queryLibraryPinned and queryLibraryItems match queryLibraryFeed', () => {
    const feed = buildLibraryFeed({
      isAdmin: true,
      trackListSongs: [s1, s2, s3, s4],
      albums,
      artists,
      playlists,
      songsById,
      playStatsOf: defaultPlayStats
    });

    const cases = [
      { filter: null, sort: 'recents', query: '' },
      { filter: 'playlists', sort: 'added', query: '' },
      { filter: 'local', sort: 'alphabetical', query: '' },
      { filter: null, sort: 'recents', query: 'bjork' },
      { filter: null, sort: 'recents', query: 'watched' }
    ] as const;

    for (const opts of cases) {
      const combined = queryLibraryFeed(feed, opts);
      const pinned = queryLibraryPinned(feed.pinned, opts);
      const items = queryLibraryItems(feed.items, opts);
      expect({ pinned, items, totalCount: pinned.length + items.length }).toEqual(combined);
    }
  });

  it('exposes the Downloaded filter pill only when hasDownloaded is true and filters downloaded collections', () => {
    expect(
      availableLibraryFilters({ isAdmin: false, hasSynced: false, hasDownloaded: true })
    ).toEqual(['playlists', 'albums', 'artists', 'downloaded']);
    expect(
      availableLibraryFilters({ isAdmin: false, hasSynced: false, hasDownloaded: false })
    ).not.toContain('downloaded');

    const feed = buildLibraryFeed({
      isAdmin: true,
      trackListSongs: [s1, s2, s3, s4],
      albums,
      artists,
      playlists,
      songsById,
      playStatsOf: defaultPlayStats
    });

    const pickedItem = buildDownloadedSongsItem([s1.id, s4.id], songsById);
    expect(pickedItem).toMatchObject({
      kind: 'downloaded-songs',
      id: 'virtual:downloaded-songs',
      title: 'Downloaded Songs',
      subtitle: '2 individual songs',
      href: '/tracks?f=downloaded',
      trackCount: 2,
      songIds: [s1.id, s4.id]
    });

    const allItems = [...feed.items, pickedItem];
    const downloadedCollectionIds = new Set([
      'favourites',
      `album:${albums[0].key}`,
      `playlist:${playlists[0].id}`,
      'songs'
    ]);

    // Unfiltered feed hides the synthetic Downloaded Songs entry.
    const unfiltered = queryLibraryItems(allItems, {
      filter: null,
      sort: 'alphabetical',
      query: '',
      downloadedCollectionIds
    });
    expect(unfiltered.some((i) => i.kind === 'downloaded-songs')).toBe(false);

    // Downloaded filter shows downloaded Favourites (pinned), album, playlist, and Downloaded Songs.
    const dlPinned = queryLibraryPinned(feed.pinned, {
      filter: 'downloaded',
      query: '',
      downloadedCollectionIds
    });
    expect(dlPinned.map((p) => p.kind)).toEqual(['pinned-liked']);

    const dlItems = queryLibraryItems(allItems, {
      filter: 'downloaded',
      sort: 'alphabetical',
      query: '',
      downloadedCollectionIds
    });
    expect(dlItems.map((i) => i.id)).toEqual(
      [`album:${albums[0].key}`, `playlist:${playlists[0].id}`, 'virtual:downloaded-songs'].sort(
        (a, b) => {
          const titleOf = (id: string) => allItems.find((i) => i.id === id)!.title;
          return titleOf(a).localeCompare(titleOf(b));
        }
      )
    );
  });
});
