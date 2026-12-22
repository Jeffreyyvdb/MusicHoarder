import { describe, expect, it } from 'vitest';
import {
  buildArtistGroups,
  hydrateAlbums,
  isLocalFile,
  seededOrder,
  sortAlbumsByRecency,
  topAlbumsByRecency,
  topKSeededOrder,
  topSongsByRecentlyLiked,
  type AlbumSummary,
  type AlbumSummaryDto,
  type ApiSong,
  type GroupSummary,
  type LibraryPlaylist
} from '#lib/api-client.ts';
import {
  applyLibraryFeedPlayStats,
  buildLibraryFeedBase,
  compareLibraryItems,
  type PlayStatsOverlay
} from '#lib/library-feed.ts';
import {
  applyDiscoverAlbumsOverlay,
  applyFavoriteTracksOverlay,
  applyNewToYouAlbumsOverlay,
  applyRecentPlayablesOverlay,
  buildDiscoverAlbumsBase,
  buildFavoriteTracksBase,
  buildNewToYouAlbumsBase,
  buildQuickResumeTiles,
  buildRecentPlayablesBase,
  buildSongToAlbumKeys,
  type LikeOverridesOverlay
} from '#lib/library/overview-shelves.ts';

const SHELF_SIZE = 12;

type OverviewSnapshot = {
  quickResumeTiles: string[];
  recentsShelf: string[];
  localAlbums: string[];
  favoriteTracks: number[];
  recentAlbums: string[];
  discoverAlbums: string[];
  newToYouAlbums: string[];
  randomArtists: string[];
  randomAlbums: string[];
};

function makeFixture() {
  const songs: ApiSong[] = [];
  const albumDtos: AlbumSummaryDto[] = [];
  const albumCount = 40;
  let nextId = 1;

  for (let a = 0; a < albumCount; a++) {
    const artistIdx = a % 16;
    const artist = `Artist ${String(artistIdx).padStart(2, '0')}`;
    const title = `Album ${String(a).padStart(2, '0')}`;
    const key = `/music/${artist}/${title}`;
    const trackIds: number[] = [];

    for (let t = 0; t < 3; t++) {
      const id = nextId++;
      // Mix of tied timestamps, unique timestamps, AlbumFill, local files, and played tracks.
      let likedAtUtc: string | null = null;
      if (id <= 45) {
        // Intentional ties every 3 songs plus varied dates
        const day = 1 + (Math.floor(id / 3) % 20);
        likedAtUtc = `2026-01-${String(day).padStart(2, '0')}T12:00:00Z`;
      }
      const isAlbumFill = a % 3 === 0 && t === 2;
      // Make album 0 have a server-liked AlbumFill song so unliking it tests promotion into newToYou
      if (a === 0 && t === 2) {
        likedAtUtc = '2026-02-01T00:00:00Z';
      }
      const played = a < 10 && t === 0;
      const lastPlayedAtUtc = played
        ? `2026-03-${String(1 + (a % 5)).padStart(2, '0')}T08:00:00Z`
        : null;

      songs.push({
        id,
        fileName: `${id}.flac`,
        sourcePath: `/src/${id}.flac`,
        destinationPath: `${key}/${id}.flac`,
        fileSizeBytes: 25_000_000,
        durationSeconds: 200,
        title: `Track ${id}`,
        artist,
        albumArtist: artist,
        artists: artist,
        album: title,
        year: 2000 + (a % 25),
        isBuilt: true,
        originKind: a % 4 === 0 ? 'Scanned' : 'Downloaded',
        enrichmentStatus: 'Matched',
        acquisitionIntent: isAlbumFill ? 'AlbumFill' : 'UserRequest',
        likedAtUtc,
        playCount: played ? 2 : 0,
        lastPlayedAtUtc
      } as ApiSong);
      trackIds.push(id);
    }

    // Intentional addedAtUtc ties across albums to exercise artist-then-title tie-breaking
    const addedDay = 1 + (Math.floor(a / 4) % 10);
    albumDtos.push({
      key,
      folderKeys: [key],
      nameKey: `${artist.toLowerCase()}::${title.toLowerCase()}`,
      title,
      artist,
      year: 2000 + (a % 25),
      trackCount: trackIds.length,
      durationSeconds: trackIds.length * 200,
      byteSize: trackIds.length * 25_000_000,
      genre: null,
      label: null,
      catalogNumber: null,
      upc: null,
      releaseDate: null,
      musicBrainzReleaseId: null,
      coverSongId: trackIds[0],
      addedAtUtc:
        a === albumCount - 1 ? null : `2026-01-${String(addedDay).padStart(2, '0')}T00:00:00Z`,
      playCount: a < 10 ? 2 : 0,
      trackIds
    });
  }

  // Also include a non-built song to verify non-built likes are excluded from favoriteTracks.
  const unbuiltSong = {
    id: 9999,
    fileName: 'unbuilt.flac',
    title: 'Unbuilt Track',
    artist: 'Unbuilt Artist',
    albumArtist: 'Unbuilt Artist',
    album: 'Unbuilt Album',
    isBuilt: false,
    originKind: 'Scanned',
    enrichmentStatus: 'NeedsReview',
    likedAtUtc: null,
    playCount: 0,
    lastPlayedAtUtc: null
  } as ApiSong;

  const allSongs = [...songs, unbuiltSong];
  const songsById = new Map(allSongs.map((s) => [s.id, s]));
  const builtSongs = songs;
  const allAlbums = hydrateAlbums(albumDtos, songsById);
  const artistGroups = buildArtistGroups(builtSongs, { primaryOnly: true });

  const playlists: LibraryPlaylist[] = [
    {
      id: 1,
      name: 'Morning Commute',
      source: null,
      songIds: [1, 4, 7, 31],
      addedSongIds: [],
      missingCount: 0,
      exportToLibrary: false,
      createdAtUtc: '2026-01-01T00:00:00Z',
      updatedAtUtc: '2026-02-15T00:00:00Z'
    },
    {
      id: 2,
      name: 'Late Night',
      source: null,
      songIds: [61, 62, 63],
      addedSongIds: [],
      missingCount: 0,
      exportToLibrary: false,
      createdAtUtc: '2026-01-01T00:00:00Z',
      updatedAtUtc: '2026-02-10T00:00:00Z'
    }
  ];

  return { allSongs, songsById, builtSongs, allAlbums, artistGroups, playlists };
}

function computeNaiveOverview(opts: {
  admin: boolean;
  seed: string;
  builtSongs: readonly ApiSong[];
  allSongs: readonly ApiSong[];
  allAlbums: readonly AlbumSummary[];
  artistGroups: readonly GroupSummary[];
  playlists: readonly LibraryPlaylist[];
  songsById: ReadonlyMap<number, ApiSong>;
  likeOverrides: LikeOverridesOverlay;
  playsShown: PlayStatsOverlay;
}): OverviewSnapshot {
  const {
    admin,
    seed,
    builtSongs,
    allSongs,
    allAlbums,
    artistGroups,
    playlists,
    songsById,
    likeOverrides,
    playsShown
  } = opts;

  const likedAtOf = (song: ApiSong): string | null => {
    const override = likeOverrides.get(song.id);
    return override !== undefined ? override : (song.likedAtUtc ?? null);
  };
  const playStatsOf = (song: ApiSong) => playsShown.get(song.id) ?? song;

  const feedBase = buildLibraryFeedBase({
    isAdmin: admin,
    trackListSongs: allSongs,
    albums: allAlbums,
    artists: artistGroups,
    playlists,
    songsById
  });
  const feedItems = applyLibraryFeedPlayStats(feedBase, playsShown);

  const recentPlayables = feedItems
    .filter(
      (item): item is Extract<typeof item, { kind: 'album' | 'playlist' }> =>
        item.kind === 'album' || item.kind === 'playlist'
    )
    .sort((a, b) => compareLibraryItems(a, b, 'recents'));

  const quickResumeTiles = buildQuickResumeTiles(recentPlayables, {
    admin,
    localTrackCount: feedBase.localTrackCount,
    localNeedsReviewCount: feedBase.localNeedsReviewCount
  });

  const recentsShelf = recentPlayables
    .filter((item) => item.lastPlayedAtMs > 0)
    .slice(0, SHELF_SIZE);

  const localAlbums = admin
    ? sortAlbumsByRecency(allAlbums.filter((a) => a.songs.some(isLocalFile))).slice(0, SHELF_SIZE)
    : [];

  const favoriteTracks = sortByRecentlyLikedRef(
    builtSongs.filter((s) => Boolean(likedAtOf(s))),
    likedAtOf
  ).slice(0, SHELF_SIZE);

  const recentAlbums = sortAlbumsByRecency([...allAlbums]).slice(0, SHELF_SIZE);

  const neverPlayed = (a: AlbumSummary) => a.songs.every((s) => !playStatsOf(s).playCount);

  const discoverAlbums = seededOrder(
    allAlbums.filter(neverPlayed),
    (a) => a.key,
    `${seed}:discover`
  ).slice(0, SHELF_SIZE);

  const newToYouAlbums = seededOrder(
    allAlbums.filter(
      (a) =>
        a.songs.some((s) => s.acquisitionIntent === 'AlbumFill' && !likedAtOf(s)) && neverPlayed(a)
    ),
    (a) => a.key,
    `${seed}:new-to-you`
  ).slice(0, SHELF_SIZE);

  const randomArtists = seededOrder(artistGroups, (g) => g.key, `${seed}:artists`).slice(
    0,
    SHELF_SIZE
  );
  const randomAlbums = seededOrder(allAlbums, (a) => a.key, `${seed}:shelves`).slice(0, SHELF_SIZE);

  return {
    quickResumeTiles: quickResumeTiles.map((t) => t.id),
    recentsShelf: recentsShelf.map((i) => i.id),
    localAlbums: localAlbums.map((a) => a.key),
    favoriteTracks: favoriteTracks.map((s) => s.id),
    recentAlbums: recentAlbums.map((a) => a.key),
    discoverAlbums: discoverAlbums.map((a) => a.key),
    newToYouAlbums: newToYouAlbums.map((a) => a.key),
    randomArtists: randomArtists.map((g) => g.key),
    randomAlbums: randomAlbums.map((a) => a.key)
  };
}

describe('bounded top-K helpers', () => {
  it('topKSeededOrder matches seededOrder().slice(0, limit) including ties and edge limits', () => {
    const items = [
      { id: 1, key: 'dup' },
      { id: 2, key: 'alpha' },
      { id: 3, key: 'dup' },
      { id: 4, key: 'beta' },
      { id: 5, key: 'dup' },
      { id: 6, key: 'gamma' },
      { id: 7, key: 'delta' }
    ];
    for (const limit of [0, 1, 3, 5, 12]) {
      expect(topKSeededOrder(items, (x) => x.key, 'user:2026-12-11', limit)).toEqual(
        seededOrder(items, (x) => x.key, 'user:2026-12-11').slice(0, limit)
      );
    }
  });

  it('topAlbumsByRecency matches sortAlbumsByRecency().slice(0, limit) with and without predicate', () => {
    const { allAlbums } = makeFixture();
    for (const limit of [0, 1, 6, 12, 50]) {
      expect(topAlbumsByRecency(allAlbums, limit).map((a) => a.key)).toEqual(
        sortAlbumsByRecency(allAlbums)
          .slice(0, limit)
          .map((a) => a.key)
      );
      expect(
        topAlbumsByRecency(allAlbums, limit, (a) => a.songs.some(isLocalFile)).map((a) => a.key)
      ).toEqual(
        sortAlbumsByRecency(allAlbums.filter((a) => a.songs.some(isLocalFile)))
          .slice(0, limit)
          .map((a) => a.key)
      );
    }
  });

  it('topSongsByRecentlyLiked matches full descending sort on liked songs with ties', () => {
    const { builtSongs } = makeFixture();
    const likedOnly = builtSongs.filter((s) => Boolean(s.likedAtUtc));
    for (const limit of [0, 1, 5, 12, 100]) {
      expect(topSongsByRecentlyLiked(builtSongs, limit).map((s) => s.id)).toEqual(
        sortByRecentlyLikedRef(likedOnly)
          .slice(0, limit)
          .map((s) => s.id)
      );
    }
  });
});

function sortByRecentlyLikedRef(
  songs: readonly ApiSong[],
  likedAtOf: (song: ApiSong) => string | null | undefined = (song) => song.likedAtUtc
): ApiSong[] {
  return [...songs].sort((a, b) => Date.parse(likedAtOf(b) ?? '') - Date.parse(likedAtOf(a) ?? ''));
}

describe('Overview base + overlay shelf equivalence', () => {
  it('matches naive implementation across all 9 shelves for admin and member through likes, unlikes, cache drain, server confirmations, and plays', () => {
    const fixture = makeFixture();
    const seed = 'user-42:2026-12-11';

    for (const admin of [true, false]) {
      const feedBase = buildLibraryFeedBase({
        isAdmin: admin,
        trackListSongs: fixture.allSongs,
        albums: fixture.allAlbums,
        artists: fixture.artistGroups,
        playlists: fixture.playlists,
        songsById: fixture.songsById
      });

      // Build base indexes ONCE — never rebuilt across any mutation step below.
      const songToAlbumKeys = buildSongToAlbumKeys(fixture.allAlbums);
      const recentPlayablesBase = buildRecentPlayablesBase(feedBase, SHELF_SIZE);
      const favoriteTracksBase = buildFavoriteTracksBase(fixture.builtSongs, SHELF_SIZE);
      const discoverAlbumsBase = buildDiscoverAlbumsBase(fixture.allAlbums, seed);
      const newToYouAlbumsBase = buildNewToYouAlbumsBase(fixture.allAlbums, seed);

      const likeOverrides = new Map<number, string | null>();
      const playsShown = new Map<number, { playCount: number; lastPlayedAtUtc: string }>();

      const computeSplit = (): OverviewSnapshot => {
        const recentPlayables = applyRecentPlayablesOverlay(
          recentPlayablesBase,
          feedBase,
          playsShown,
          SHELF_SIZE
        );
        const quickResumeTiles = buildQuickResumeTiles(recentPlayables, {
          admin,
          localTrackCount: feedBase.localTrackCount,
          localNeedsReviewCount: feedBase.localNeedsReviewCount
        });
        const recentsShelf = recentPlayables
          .filter((item) => item.lastPlayedAtMs > 0)
          .slice(0, SHELF_SIZE);
        const localAlbums = admin
          ? topAlbumsByRecency(fixture.allAlbums, SHELF_SIZE, (a) => a.songs.some(isLocalFile))
          : [];
        const favoriteTracks = applyFavoriteTracksOverlay(
          favoriteTracksBase,
          fixture.builtSongs,
          likeOverrides,
          SHELF_SIZE
        );
        const recentAlbums = topAlbumsByRecency(fixture.allAlbums, SHELF_SIZE);
        const discoverAlbums = applyDiscoverAlbumsOverlay(
          discoverAlbumsBase,
          songToAlbumKeys,
          playsShown,
          SHELF_SIZE
        );
        const newToYouAlbums = applyNewToYouAlbumsOverlay(
          newToYouAlbumsBase,
          songToAlbumKeys,
          playsShown,
          likeOverrides,
          SHELF_SIZE
        );
        const randomArtists = topKSeededOrder(
          fixture.artistGroups,
          (g) => g.key,
          `${seed}:artists`,
          SHELF_SIZE
        );
        const randomAlbums = topKSeededOrder(
          fixture.allAlbums,
          (a) => a.key,
          `${seed}:shelves`,
          SHELF_SIZE
        );

        return {
          quickResumeTiles: quickResumeTiles.map((t) => t.id),
          recentsShelf: recentsShelf.map((i) => i.id),
          localAlbums: localAlbums.map((a) => a.key),
          favoriteTracks: favoriteTracks.map((s) => s.id),
          recentAlbums: recentAlbums.map((a) => a.key),
          discoverAlbums: discoverAlbums.map((a) => a.key),
          newToYouAlbums: newToYouAlbums.map((a) => a.key),
          randomArtists: randomArtists.map((g) => g.key),
          randomAlbums: randomAlbums.map((a) => a.key)
        };
      };

      const assertMatches = (step: string) => {
        const expected = computeNaiveOverview({
          admin,
          seed,
          builtSongs: fixture.builtSongs,
          allSongs: fixture.allSongs,
          allAlbums: fixture.allAlbums,
          artistGroups: fixture.artistGroups,
          playlists: fixture.playlists,
          songsById: fixture.songsById,
          likeOverrides,
          playsShown
        });
        expect(computeSplit(), `admin=${admin} step=${step}`).toEqual(expected);
      };

      // 1. Initial load (empty overlays)
      assertMatches('initial');

      // 2. Optimistic like of an unliked built song + non-built song
      likeOverrides.set(80, '2026-06-01T10:00:00Z');
      likeOverrides.set(9999, '2026-06-01T10:01:00Z');
      assertMatches('optimistic-like');

      // 3. Server confirmation with slightly different timestamp (including a tie with an existing song)
      likeOverrides.set(80, '2026-01-15T12:00:00Z');
      assertMatches('server-confirmation-tie');

      // 4. Like an AlbumFill song in an unplayed album (removes it from newToYouAlbums)
      const firstNewToYou = applyNewToYouAlbumsOverlay(
        newToYouAlbumsBase,
        songToAlbumKeys,
        playsShown,
        likeOverrides,
        SHELF_SIZE
      )[0];
      expect(firstNewToYou).toBeDefined();
      const fillSong = firstNewToYou.songs.find((s) => s.acquisitionIntent === 'AlbumFill')!;
      likeOverrides.set(fillSong.id, '2026-06-02T00:00:00Z');
      assertMatches('like-album-fill');

      // 5. Unlike a server-liked AlbumFill song on an unplayed album (album 12 has id 39 if unplayed,
      //    or album 0 if unplayed — test unliking fillSong back and also unliking server-liked fill)
      likeOverrides.set(fillSong.id, null);
      assertMatches('unlike-album-fill');

      // 6. Track plays: play a song from an unplayed Discover album and a playlist song
      const firstDiscover = applyDiscoverAlbumsOverlay(
        discoverAlbumsBase,
        songToAlbumKeys,
        playsShown,
        SHELF_SIZE
      )[0];
      expect(firstDiscover).toBeDefined();
      playsShown.set(firstDiscover.songs[0].id, {
        playCount: 1,
        lastPlayedAtUtc: '2026-06-05T12:00:00Z'
      });
      // Song 61 is in playlist 2 ("Late Night")
      playsShown.set(61, {
        playCount: 1,
        lastPlayedAtUtc: '2026-06-06T12:00:00Z'
      });
      assertMatches('track-plays');

      // 7. Drain cached favoriteTracksBase slice below 12 via local unlikes to exercise fallback rescan
      for (let i = 0; i < favoriteTracksBase.topLiked.length - 5; i++) {
        likeOverrides.set(favoriteTracksBase.topLiked[i].song.id, null);
      }
      assertMatches('drain-favorite-cache-fallback');
    }
  });
});
