import { flushSync } from 'svelte';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { AlbumSummaryDto, ApiSong, LibraryPlaylist } from '#lib/api-client.ts';
import { decadeKeyForYear } from '#lib/api/songs.ts';
import * as libraryFeedModule from '#lib/library-feed.ts';

const SONG_COUNT = 10_000;

function makeLibrary(count: number): {
  songs: ApiSong[];
  albums: AlbumSummaryDto[];
  playlists: LibraryPlaylist[];
} {
  const songs: ApiSong[] = [];
  const albums: AlbumSummaryDto[] = [];
  const albumSongIds = new Map<string, number[]>();

  for (let i = 1; i <= count; i++) {
    const artistIdx = i % 250;
    const albumIdx = i % 800;
    const artist =
      artistIdx % 5 === 0 ? `Artist ${artistIdx};Guest ${artistIdx}` : `Artist ${artistIdx}`;
    const album = `Album ${albumIdx}`;
    const key = `/music/Artist ${artistIdx}/${album}`;
    songs.push({
      id: i,
      fileName: `${i}.flac`,
      sourcePath: `/src/${i}.flac`,
      destinationPath: `${key}/${i}.flac`,
      fileSizeBytes: 30_000_000,
      durationSeconds: 210,
      title: `Track ${i}`,
      artist: `Artist ${artistIdx}`,
      albumArtist: `Artist ${artistIdx}`,
      artists: artist,
      album,
      year: 2000 + (albumIdx % 26),
      isBuilt: true,
      originKind: 'Scanned',
      enrichmentStatus: 'Matched',
      likedAtUtc: i % 10 === 0 ? '2026-01-01T00:00:00Z' : null,
      spotifyLikedAtUtc: i <= 100 ? '2026-01-02T00:00:00Z' : null,
      lastPlayedAtUtc: i % 4 === 0 ? '2026-01-15T12:00:00Z' : null,
      playCount: i % 4 === 0 ? 2 : 0
    } as ApiSong);

    let ids = albumSongIds.get(key);
    if (!ids) {
      ids = [];
      albumSongIds.set(key, ids);
    }
    ids.push(i);
  }

  for (const [key, songIds] of albumSongIds) {
    const first = songs[songIds[0] - 1];
    albums.push({
      key,
      folderKeys: [key],
      title: first.album ?? 'Album',
      artist: first.albumArtist ?? 'Artist',
      year: first.year ?? 2020,
      trackIds: songIds,
      trackCount: songIds.length,
      discCount: 1,
      byteSize: songIds.length * 30_000_000,
      durationSeconds: songIds.length * 210,
      addedAtUtc: '2026-01-01T00:00:00Z',
      coverSongId: songIds[0]
    } as unknown as AlbumSummaryDto);
  }

  const playlists: LibraryPlaylist[] = [
    {
      id: 1,
      name: 'Heavy Rotation',
      source: null,
      songIds: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10],
      addedSongIds: [],
      missingCount: 0,
      exportToLibrary: false,
      createdAtUtc: '2026-01-01T00:00:00Z',
      updatedAtUtc: '2026-01-05T00:00:00Z'
    },
    {
      id: 2,
      name: 'Unrelated Mix',
      source: null,
      songIds: [500, 501, 502],
      addedSongIds: [],
      missingCount: 0,
      exportToLibrary: false,
      createdAtUtc: '2026-01-01T00:00:00Z',
      updatedAtUtc: '2026-01-05T00:00:00Z'
    }
  ];

  return { songs, albums, playlists };
}

const dataset = makeLibrary(SONG_COUNT);

vi.mock('#lib/api/songs.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/api/songs.ts')>()),
  currentGrantors: () => [],
  fetchAlbums: vi.fn(async () => dataset.albums),
  fetchAlbumsIfChanged: vi.fn(async () => ({
    notModified: false as const,
    data: dataset.albums,
    etag: '"a1"'
  })),
  fetchSongsIfChanged: vi.fn(async () => ({
    notModified: false as const,
    data: dataset.songs,
    etag: '"s1"'
  })),
  likeSong: vi.fn(async (id: number) => ({ id, likedAtUtc: '2026-09-24T10:00:00Z' })),
  unlikeSong: vi.fn(async (id: number) => ({ id, likedAtUtc: null }))
}));
vi.mock('#lib/api/playlists.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/api/playlists.ts')>()),
  fetchPlaylists: vi.fn(async () => ({ playlists: dataset.playlists, canExport: true }))
}));
vi.mock('#lib/api/overview.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/api/overview.ts')>()),
  openProgressStream: () => () => {}
}));

describe('libraryFeedStore 10,000-song regression & benchmark', () => {
  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('triggers 0 base rebuilds and 0 items ref changes on 10 toggleLike calls, and O(|playStats|) updates on 10 notePlayed cycles', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    vi.setSystemTime(new Date('2026-06-01T00:00:00Z'));

    const baseSpy = vi.spyOn(libraryFeedModule, 'buildLibraryFeedBase');

    const { songsStore } = await import('./songs.svelte.ts');
    const { playlistsStore } = await import('./playlists.svelte.ts');
    const { libraryFeedStore } = await import('./library-feed.svelte.ts');

    await songsStore.loadSongs();
    await playlistsStore.load();
    const release = songsStore.retainViews();
    const stopFeed = $effect.root(() => {
      $effect(() => {
        const feed = libraryFeedStore.feedFor(true);
        void feed.pinned;
        void feed.items;
      });
    });
    flushSync();

    const feed = libraryFeedStore.feedFor(true);
    const initialLikedCount = feed.likedCount;
    expect(initialLikedCount).toBe(1000);

    // Reset spy after initial load so we count only interaction-triggered rebuilds.
    baseSpy.mockClear();

    let likeItemsRefChanges = 0;
    let prevItems = feed.items;
    const ITERATIONS = 10;

    const tLike0 = performance.now();
    for (let i = 0; i < ITERATIONS; i++) {
      await songsStore.toggleLike(1);
      flushSync();
      const curItems = feed.items;
      if (curItems !== prevItems) likeItemsRefChanges++;
      prevItems = curItems;
      const expectedLiked = i % 2 === 0 ? initialLikedCount + 1 : initialLikedCount;
      expect(feed.likedCount).toBe(expectedLiked);
      expect(feed.pinned[0].trackCount).toBe(expectedLiked);
    }
    const likeElapsedMs = performance.now() - tLike0;
    const likeBaseRebuilds = baseSpy.mock.calls.length;
    baseSpy.mockClear();

    expect(likeBaseRebuilds).toBe(0);
    expect(likeItemsRefChanges).toBe(0);

    // 10 notePlayed cycles: each song updates only its linked collections and triggers 0 base rebuilds.
    const playedCollections = new Set<string>();
    let playElapsedMs = 0;
    for (let songId = 1; songId <= ITERATIONS; songId++) {
      const beforeById = new Map(feed.items.map((item) => [item.id, item]));
      vi.advanceTimersByTime(1000);
      const playedAtMs = Date.now();
      const tPlay0 = performance.now();
      songsStore.notePlayed(songId);
      vi.advanceTimersByTime(1000);
      flushSync();
      const afterItems = feed.items;
      playElapsedMs += performance.now() - tPlay0;

      const expectedAlbumId = `album:/music/Artist ${songId % 250}/Album ${songId % 800}`;
      const expectedArtistId = `artist:Artist ${songId % 250}`;
      const expectedPlaylistId = 'playlist:1';
      const expectedSpotifyId = 'virtual:spotify-liked';
      const expectedChanged = new Set([
        expectedAlbumId,
        expectedArtistId,
        expectedPlaylistId,
        expectedSpotifyId,
        `decade:${decadeKeyForYear(2000 + ((songId % 800) % 26))}`
      ]);
      if (songId % 5 === 0) {
        expectedChanged.add(`artist:Guest ${songId % 250}`);
      }
      for (const id of expectedChanged) playedCollections.add(id);

      for (const item of afterItems) {
        const before = beforeById.get(item.id);
        expect(before).toBeDefined();
        if (expectedChanged.has(item.id)) {
          expect(item.lastPlayedAtMs).toBe(playedAtMs);
        } else if (playedCollections.has(item.id)) {
          // Previously-played collections keep their prior timestamp unchanged.
          expect(item.lastPlayedAtMs).toBe(before?.lastPlayedAtMs);
        } else {
          // Unrelated collection items keep exact object identity and timestamp.
          expect(item).toBe(before);
        }
      }
    }
    const playBaseRebuilds = baseSpy.mock.calls.length;

    expect(playBaseRebuilds).toBe(0);

    console.log(
      `[10k libraryFeed] ${ITERATIONS} toggleLike: total=${likeElapsedMs.toFixed(2)}ms avg=${(likeElapsedMs / ITERATIONS).toFixed(2)}ms baseRebuilds=${likeBaseRebuilds} itemsRefChanges=${likeItemsRefChanges} | ${ITERATIONS} notePlayed: total=${playElapsedMs.toFixed(2)}ms avg=${(playElapsedMs / ITERATIONS).toFixed(2)}ms baseRebuilds=${playBaseRebuilds}`
    );

    stopFeed();
    release();
    expect(songsStore.songs).toHaveLength(SONG_COUNT);
  });
});
