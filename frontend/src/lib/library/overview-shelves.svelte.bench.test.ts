import { flushSync } from 'svelte';
import { afterEach, describe, expect, it, vi } from 'vitest';
import * as albumOrder from '#lib/api/album-order.ts';
import type { AlbumSummary, ApiSong } from '#lib/api-client.ts';
import * as libraryFeedModule from '#lib/library-feed.ts';
import * as overviewShelves from '#lib/library/overview-shelves.ts';
import { makeLibrary } from '#lib/testing/bench-library.ts';

const SONG_COUNT = 10_000;
const SHELF_SIZE = 12;

const dataset = makeLibrary(SONG_COUNT, (i, _artistIdx, albumIdx) => {
  const played = albumIdx < 120 && i % 4 === 0;
  return {
    acquisitionIntent: albumIdx % 3 === 0 && i % 5 === 0 ? 'AlbumFill' : 'UserRequest',
    lastPlayedAtUtc: played ? '2026-01-15T12:00:00Z' : null,
    playCount: played ? 2 : 0
  } as Partial<ApiSong>;
});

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
    const topSongsFavSpy = vi.spyOn(albumOrder, 'topSongsByRecentlyLiked');

    const { songsStore } = await import('#lib/stores/songs.svelte.ts');
    const { playlistsStore } = await import('#lib/stores/playlists.svelte.ts');
    const { libraryFeedStore } = await import('#lib/stores/library-feed.svelte.ts');

    await songsStore.loadSongs();
    await playlistsStore.load();
    const release = songsStore.retainViews();

    const seed = 'user-1:2026-06-01';
    let latestFavoriteTracks: ApiSong[] = [];
    let latestDiscoverAlbums: AlbumSummary[] = [];
    let latestNewToYouAlbums: AlbumSummary[] = [];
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
    expect(topSongsFavSpy).not.toHaveBeenCalled();

    stop();
    release();
  });
});
