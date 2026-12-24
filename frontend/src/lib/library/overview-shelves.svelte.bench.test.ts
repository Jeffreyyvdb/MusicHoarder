import { flushSync } from 'svelte';
import { afterEach, describe, expect, it, vi } from 'vitest';
import * as apiClient from '#lib/api-client.ts';
import type { AlbumSummaryDto, ApiSong, LibraryPlaylist } from '#lib/api-client.ts';
import * as libraryFeedModule from '#lib/library-feed.ts';
import * as overviewShelves from '#lib/library/overview-shelves.ts';

const SONG_COUNT = 10_000;
const SHELF_SIZE = 12;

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
    const played = albumIdx < 120 && i % 4 === 0;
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
      acquisitionIntent: albumIdx % 3 === 0 && i % 5 === 0 ? 'AlbumFill' : 'UserRequest',
      likedAtUtc: i % 10 === 0 ? '2026-01-01T00:00:00Z' : null,
      lastPlayedAtUtc: played ? '2026-01-15T12:00:00Z' : null,
      playCount: played ? 2 : 0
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

describe('Overview shelves 10,000-song regression test', () => {
  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('does not trigger full-library scans or full sorts on toggleLike or notePlayed', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    vi.setSystemTime(new Date('2026-06-01T00:00:00Z'));

    const buildFavBaseSpy = vi.spyOn(overviewShelves, 'buildFavoriteTracksBase');
    const buildDiscoverBaseSpy = vi.spyOn(overviewShelves, 'buildDiscoverAlbumsBase');
    const buildNewToYouBaseSpy = vi.spyOn(overviewShelves, 'buildNewToYouAlbumsBase');
    const buildRecentBaseSpy = vi.spyOn(overviewShelves, 'buildRecentPlayablesBase');
    const buildReverseIdxSpy = vi.spyOn(overviewShelves, 'buildSongToAlbumKeys');
    const buildFeedBaseSpy = vi.spyOn(libraryFeedModule, 'buildLibraryFeedBase');
    const seededOrderSpy = vi.spyOn(apiClient, 'seededOrder');
    const sortAlbumsRecencySpy = vi.spyOn(apiClient, 'sortAlbumsByRecency');
    const topSongsFavSpy = vi.spyOn(apiClient, 'topSongsByRecentlyLiked');

    const { songsStore } = await import('#lib/stores/songs.svelte.ts');
    const { playlistsStore } = await import('#lib/stores/playlists.svelte.ts');
    const { libraryFeedStore } = await import('#lib/stores/library-feed.svelte.ts');

    await songsStore.loadSongs();
    await playlistsStore.load();
    const release = songsStore.retainViews();

    const seed = 'user-1:2026-06-01';
    let latestFavoriteTracks: ApiSong[] = [];
    let latestDiscoverAlbums: apiClient.AlbumSummary[] = [];
    let latestNewToYouAlbums: apiClient.AlbumSummary[] = [];
    let latestRecentPlayables: overviewShelves.PlayableCollectionItem[] = [];
    let latestQuickResume: overviewShelves.QuickResumeTile[] = [];

    const stop = $effect.root(() => {
      const feedBase = $derived(libraryFeedStore.baseFor(true));
      const songToAlbumKeys = $derived(overviewShelves.buildSongToAlbumKeys(songsStore.albums));
      const recentPlayablesBase = $derived(
        overviewShelves.buildRecentPlayablesBase(feedBase, SHELF_SIZE)
      );
      const favoriteTracksBase = $derived(
        overviewShelves.buildFavoriteTracksBase(songsStore.builtSongs, SHELF_SIZE)
      );
      const discoverAlbumsBase = $derived(
        overviewShelves.buildDiscoverAlbumsBase(songsStore.albums, seed)
      );
      const newToYouAlbumsBase = $derived(
        overviewShelves.buildNewToYouAlbumsBase(songsStore.albums, seed)
      );

      const recentPlayables = $derived(
        overviewShelves.applyRecentPlayablesOverlay(
          recentPlayablesBase,
          feedBase,
          songsStore.playsShown,
          SHELF_SIZE
        )
      );
      const quickResumeTiles = $derived(
        overviewShelves.buildQuickResumeTiles(recentPlayables, {
          admin: true,
          localTrackCount: feedBase.localTrackCount,
          localNeedsReviewCount: feedBase.localNeedsReviewCount
        })
      );
      const favoriteTracks = $derived(
        overviewShelves.applyFavoriteTracksOverlay(
          favoriteTracksBase,
          songsStore.builtSongs,
          songsStore.likeOverrides,
          SHELF_SIZE
        )
      );
      const discoverAlbums = $derived(
        overviewShelves.applyDiscoverAlbumsOverlay(
          discoverAlbumsBase,
          songToAlbumKeys,
          songsStore.playsShown,
          SHELF_SIZE
        )
      );
      const newToYouAlbums = $derived(
        overviewShelves.applyNewToYouAlbumsOverlay(
          newToYouAlbumsBase,
          songToAlbumKeys,
          songsStore.playsShown,
          songsStore.likeOverrides,
          SHELF_SIZE
        )
      );

      $effect(() => {
        latestFavoriteTracks = favoriteTracks;
        latestDiscoverAlbums = discoverAlbums;
        latestNewToYouAlbums = newToYouAlbums;
        latestRecentPlayables = recentPlayables;
        latestQuickResume = quickResumeTiles;
      });
    });

    flushSync();

    expect(latestFavoriteTracks).toHaveLength(SHELF_SIZE);
    expect(latestDiscoverAlbums).toHaveLength(SHELF_SIZE);
    expect(latestNewToYouAlbums).toHaveLength(SHELF_SIZE);
    expect(latestRecentPlayables).toHaveLength(SHELF_SIZE);
    expect(latestQuickResume).toHaveLength(6);

    // Clear spies after initial mount so we assert strictly on interaction work.
    buildFavBaseSpy.mockClear();
    buildDiscoverBaseSpy.mockClear();
    buildNewToYouBaseSpy.mockClear();
    buildRecentBaseSpy.mockClear();
    buildReverseIdxSpy.mockClear();
    buildFeedBaseSpy.mockClear();
    seededOrderSpy.mockClear();
    sortAlbumsRecencySpy.mockClear();
    topSongsFavSpy.mockClear();

    // 10 heart taps on a standard track (song 1 is not AlbumFill)
    const discoverBeforeLikes = latestDiscoverAlbums;
    const recentBeforeLikes = latestRecentPlayables;
    for (let i = 0; i < 10; i++) {
      await songsStore.toggleLike(1);
      flushSync();
      if (i % 2 === 0) {
        expect(latestFavoriteTracks[0].id).toBe(1);
      } else {
        expect(latestFavoriteTracks.some((s) => s.id === 1)).toBe(false);
      }
    }

    expect(latestDiscoverAlbums).toBe(discoverBeforeLikes);
    expect(latestRecentPlayables).toBe(recentBeforeLikes);
    expect(buildFavBaseSpy).not.toHaveBeenCalled();
    expect(buildDiscoverBaseSpy).not.toHaveBeenCalled();
    expect(buildNewToYouBaseSpy).not.toHaveBeenCalled();
    expect(buildRecentBaseSpy).not.toHaveBeenCalled();
    expect(buildReverseIdxSpy).not.toHaveBeenCalled();
    expect(buildFeedBaseSpy).not.toHaveBeenCalled();
    expect(seededOrderSpy).not.toHaveBeenCalled();
    expect(sortAlbumsRecencySpy).not.toHaveBeenCalled();
    expect(topSongsFavSpy).not.toHaveBeenCalled();

    // 10 track plays on unplayed Discover albums
    const favBeforePlays = latestFavoriteTracks;
    for (let i = 0; i < 10; i++) {
      const targetAlbum = latestDiscoverAlbums[0];
      const songToPlay = targetAlbum.songs[0];
      vi.advanceTimersByTime(1000);
      songsStore.notePlayed(songToPlay.id);
      vi.advanceTimersByTime(1000);
      flushSync();
      expect(latestDiscoverAlbums.some((a) => a.key === targetAlbum.key)).toBe(false);
      expect(latestRecentPlayables[0].id).toBe(`album:${targetAlbum.key}`);
    }

    expect(latestFavoriteTracks).toBe(favBeforePlays);
    expect(buildFavBaseSpy).not.toHaveBeenCalled();
    expect(buildDiscoverBaseSpy).not.toHaveBeenCalled();
    expect(buildNewToYouBaseSpy).not.toHaveBeenCalled();
    expect(buildRecentBaseSpy).not.toHaveBeenCalled();
    expect(buildReverseIdxSpy).not.toHaveBeenCalled();
    expect(buildFeedBaseSpy).not.toHaveBeenCalled();
    expect(seededOrderSpy).not.toHaveBeenCalled();
    expect(sortAlbumsRecencySpy).not.toHaveBeenCalled();
    expect(topSongsFavSpy).not.toHaveBeenCalled();

    stop();
    release();
  });
});
