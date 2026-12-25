import { afterEach, describe, expect, it, vi } from 'vitest';
import type { AlbumSummary, ApiSong, GroupSummary, LibraryPlaylist } from '#lib/api-client.ts';
import {
  applyLibraryFeedPlayStats,
  availableLibraryFilters,
  buildDownloadedSongsItem,
  buildLibraryFeedBase,
  buildLibraryPinned,
  compareLibraryItems,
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

describe('library feed building & querying', () => {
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
    const adminBase = buildLibraryFeedBase({
      isAdmin: true,
      trackListSongs: [s1, s2, s3, s4],
      albums,
      artists,
      playlists,
      songsById
    });
    const adminLikedCount = [s1, s2, s3, s4].filter((s) => Boolean(s.likedAtUtc)).length;
    const adminPinned = buildLibraryPinned(adminBase, adminLikedCount);

    expect(adminPinned.map((p) => p.kind)).toEqual(['pinned-liked', 'pinned-local']);
    expect(adminPinned[0].trackCount).toBe(2);
    expect(adminBase.localTrackCount).toBe(2);
    expect(adminBase.localNeedsReviewCount).toBe(1);
    expect(adminBase.items.some((i) => i.kind === 'spotify-liked')).toBe(true);

    const friendBase = buildLibraryFeedBase({
      isAdmin: false,
      trackListSongs: [s1, s2, s4],
      albums,
      artists,
      playlists,
      songsById
    });
    const friendLikedCount = [s1, s2, s4].filter((s) => Boolean(s.likedAtUtc)).length;
    const friendPinned = buildLibraryPinned(friendBase, friendLikedCount);

    expect(friendPinned.map((p) => p.kind)).toEqual(['pinned-liked']);
    expect(friendBase.localTrackCount).toBe(0);
    expect(friendBase.items.some((i) => i.kind === 'spotify-liked')).toBe(false);
    expect(availableLibraryFilters({ isAdmin: false, hasSynced: true })).not.toContain('local');
    expect(availableLibraryFilters({ isAdmin: true, hasSynced: true })).toEqual([
      'playlists',
      'albums',
      'artists',
      'genres',
      'decades',
      'local',
      'synced'
    ]);
  });

  it('sorts by Recents using live playStats overrides, Recently added, and Alphabetical', () => {
    // Override s1 with a brand-new live play timestamp newer than s2
    const base = buildLibraryFeedBase({
      isAdmin: true,
      trackListSongs: [s1, s2, s3, s4],
      albums,
      artists,
      playlists,
      songsById
    });
    const items = applyLibraryFeedPlayStats(
      base,
      new Map([[1, { playCount: 6, lastPlayedAtUtc: '2026-03-15T18:00:00Z' }]])
    );

    const recents = queryLibraryItems(items, { filter: 'albums', sort: 'recents', query: '' });
    expect(recents.map((i) => i.title)).toEqual([
      'Midnight Transit',
      'Paper Satellites',
      'Homogenic'
    ]);

    const added = queryLibraryItems(items, { filter: 'albums', sort: 'added', query: '' });
    expect(added.map((i) => i.title)).toEqual([
      'Homogenic',
      'Paper Satellites',
      'Midnight Transit'
    ]);

    const alpha = queryLibraryItems(items, { filter: 'albums', sort: 'alphabetical', query: '' });
    expect(alpha.map((i) => i.title)).toEqual([
      'Homogenic',
      'Midnight Transit',
      'Paper Satellites'
    ]);
  });

  it('filters cleanly by Playlists, Albums, Artists, Local, and Synced, and clears on re-tap', () => {
    const base = buildLibraryFeedBase({
      isAdmin: true,
      trackListSongs: [s1, s2, s3, s4],
      albums,
      artists,
      playlists,
      songsById
    });
    const pinned = buildLibraryPinned(base, 2);

    expect(toggleLibraryFilter(null, 'albums')).toBe('albums');
    expect(toggleLibraryFilter('albums', 'albums')).toBeNull();
    expect(toggleLibraryFilter('albums', 'playlists')).toBe('playlists');

    const playlistsPinned = queryLibraryPinned(pinned, { filter: 'playlists', query: '' });
    const playlistsItems = queryLibraryItems(base.items, {
      filter: 'playlists',
      sort: 'recents',
      query: ''
    });
    expect(playlistsPinned.map((p) => p.kind)).toEqual(['pinned-liked']);
    expect(playlistsItems.every((i) => i.kind === 'playlist' || i.kind === 'spotify-liked')).toBe(
      true
    );

    const localPinned = queryLibraryPinned(pinned, { filter: 'local', query: '' });
    const localItems = queryLibraryItems(base.items, {
      filter: 'local',
      sort: 'recents',
      query: ''
    });
    expect(localPinned.map((p) => p.kind)).toEqual(['pinned-local']);
    expect(localItems.map((i) => i.title).sort()).toEqual([
      'Kestrel Bay',
      'Midnight Grooves',
      'Paper Satellites'
    ]);

    const syncedPinned = queryLibraryPinned(pinned, { filter: 'synced', query: '' });
    const syncedItems = queryLibraryItems(base.items, {
      filter: 'synced',
      sort: 'recents',
      query: ''
    });
    expect(syncedPinned).toEqual([]);
    expect(syncedItems.map((i) => i.title).sort()).toEqual(['Midnight Grooves', 'Spotify Liked']);

    const artistsPinned = queryLibraryPinned(pinned, { filter: 'artists', query: '' });
    const artistsItems = queryLibraryItems(base.items, {
      filter: 'artists',
      sort: 'alphabetical',
      query: ''
    });
    expect(artistsPinned).toEqual([]);
    expect(artistsItems.map((i) => i.title)).toEqual(['Björk', 'Kestrel Bay', 'Neon Harbor']);
  });

  it('supports accent-folded multi-term search across pinned and collection items', () => {
    const base = buildLibraryFeedBase({
      isAdmin: true,
      trackListSongs: [s1, s2, s3, s4],
      albums,
      artists,
      playlists,
      songsById
    });
    const pinned = buildLibraryPinned(base, 2);

    const accentPinned = queryLibraryPinned(pinned, { filter: null, query: 'bjork' });
    const accentItems = queryLibraryItems(base.items, {
      filter: null,
      sort: 'recents',
      query: 'bjork'
    });
    expect(accentPinned).toEqual([]);
    expect(accentItems.map((i) => i.title).sort()).toEqual(['Björk', 'Homogenic']);

    const localSearchPinned = queryLibraryPinned(pinned, { filter: null, query: 'watched' });
    expect(localSearchPinned.map((p) => p.kind)).toEqual(['pinned-local']);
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
    const base = buildLibraryFeedBase({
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
      ])
    });
    const alice = base.items.find((i) => i.kind === 'artist' && i.title === 'Alice');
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

  it('exposes the Downloaded filter pill only when hasDownloaded is true and filters downloaded collections', () => {
    expect(
      availableLibraryFilters({ isAdmin: false, hasSynced: false, hasDownloaded: true })
    ).toEqual(['playlists', 'albums', 'artists', 'genres', 'decades', 'downloaded']);
    expect(
      availableLibraryFilters({ isAdmin: false, hasSynced: false, hasDownloaded: false })
    ).not.toContain('downloaded');

    const base = buildLibraryFeedBase({
      isAdmin: true,
      trackListSongs: [s1, s2, s3, s4],
      albums,
      artists,
      playlists,
      songsById
    });
    const pinned = buildLibraryPinned(base, 1);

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

    const allItems = [...base.items, pickedItem];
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
    const dlPinned = queryLibraryPinned(pinned, {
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
