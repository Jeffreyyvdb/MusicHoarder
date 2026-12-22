import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it, vi } from 'vitest';
import {
  accumulatePaletteArtistSummaries,
  buildArtistGroups,
  finalizePaletteArtistSummaries,
  type AlbumSummary,
  type ApiSong,
  type LibraryPlaylist,
  type PaletteArtistSummary
} from '#lib/api-client.ts';
import * as match from '#lib/search/match.ts';
import {
  createPaletteSearchCaches,
  getPaletteArtistSummaries,
  indexPaletteArtists,
  warmPaletteSearchCache,
  WARM_SLICE
} from './command-palette-search.ts';

const COMMAND_PALETTE_PATH = resolve(import.meta.dirname, 'CommandPalette.svelte');

function makeSong(id: number, overrides: Partial<ApiSong> = {}): ApiSong {
  return {
    id,
    fileName: `${id}.flac`,
    sourcePath: `/src/${id}.flac`,
    destinationPath: `/music/Artist ${id}/Album ${id}/${id}.flac`,
    fileSizeBytes: 30_000_000,
    durationSeconds: 210,
    title: `Track ${id}`,
    artist: `Artist ${id}`,
    albumArtist: `Artist ${id}`,
    artists: `Artist ${id}`,
    album: `Album ${id}`,
    year: 2024,
    isBuilt: true,
    originKind: 'Scanned',
    enrichmentStatus: 'Matched',
    likedAtUtc: null,
    ...overrides
  } as ApiSong;
}

function makeManualScheduler() {
  const queue: { id: number; fn: () => void; cancelled: boolean }[] = [];
  let nextId = 1;
  const schedule = (fn: () => void) => {
    const entry = { id: nextId++, fn, cancelled: false };
    queue.push(entry);
    return () => {
      entry.cancelled = true;
    };
  };
  const runNext = (): boolean => {
    while (queue.length > 0) {
      const entry = queue.shift()!;
      if (entry.cancelled) continue;
      entry.fn();
      return true;
    }
    return false;
  };
  const drain = (): number => {
    let slices = 0;
    while (runNext()) slices++;
    return slices;
  };
  const pendingCount = () => queue.filter((e) => !e.cancelled).length;
  return { schedule, runNext, drain, pendingCount };
}

function summarizePaletteArtists(songs: readonly ApiSong[]): PaletteArtistSummary[] {
  const map = new Map<string, PaletteArtistSummary>();
  accumulatePaletteArtistSummaries(songs, map);
  return finalizePaletteArtistSummaries(map);
}

describe('accumulatePaletteArtistSummaries + finalizePaletteArtistSummaries', () => {
  it('matches buildArtistGroups key, label, trackCount, and sort order for single- and multi-artist songs', () => {
    const songs: ApiSong[] = [
      makeSong(1, { artists: '21 Savage; Travis Scott; Metro Boomin', album: 'Heroes & Villains' }),
      makeSong(2, { artists: 'travis scott; Beyoncé', album: 'Utopia' }),
      makeSong(3, { artists: 'Björk', album: 'Homogenic' }),
      makeSong(4, {
        artists: '',
        artist: 'Daft Punk',
        albumArtist: 'Daft Punk',
        album: 'Discovery'
      }),
      makeSong(5, { artists: '', artist: null, albumArtist: null, album: 'Mystery' }),
      makeSong(6, { artists: 'Beyoncé; JAY-Z', album: 'Everything Is Love' }),
      makeSong(7, { artists: '50 Cent', album: 'Get Rich or Die Tryin' }),
      makeSong(8, { artists: '21 Savage', album: 'American Dream' })
    ];

    const fullGroups = buildArtistGroups(songs).map(({ key, label, trackCount }) => ({
      key,
      label,
      trackCount
    }));
    const lightweight = summarizePaletteArtists(songs);

    expect(lightweight).toEqual(fullGroups);
    expect(lightweight.find((a) => a.label === 'Travis Scott')).toEqual({
      key: 'Travis Scott',
      label: 'Travis Scott',
      trackCount: 2
    });
    expect(lightweight.find((a) => a.label === '21 Savage')).toEqual({
      key: '21 Savage',
      label: '21 Savage',
      trackCount: 2
    });
  });

  it('produces identical rankBySearch results and tie-breaking order to buildArtistGroups', () => {
    const songs: ApiSong[] = [
      makeSong(1, { artists: 'Alpha Bravo' }),
      makeSong(2, { artists: 'Alpha Beta' }),
      makeSong(3, { artists: 'Alpha' }),
      makeSong(4, { artists: 'Alpha Zulu; Beta Alpha' })
    ];

    const fullIndex = match.indexForSearch(buildArtistGroups(songs), (a) => [a.label]);
    const caches = createPaletteSearchCaches();
    const lightIndex = indexPaletteArtists(summarizePaletteArtists(songs), caches.artists);

    const terms = match.searchTerms('alpha');
    expect(match.rankBySearch(lightIndex, terms, 8).map((a) => a.key)).toEqual(
      match.rankBySearch(fullIndex, terms, 8).map((a) => a.key)
    );
  });
});

describe('warmPaletteSearchCache and string-keyed artist cache', () => {
  it('pre-warms playlists, tracks, albums, artist summaries, and artist search entries in 300-row idle slices without blocking open', () => {
    const songs = Array.from({ length: WARM_SLICE * 2 + 50 }, (_, idx) =>
      makeSong(idx + 1, { artists: `Artist ${idx % 40}; Guest ${idx % 15}` })
    );
    const albums: AlbumSummary[] = [
      { key: 'a1', title: 'Discovery', artist: 'Daft Punk' } as AlbumSummary
    ];
    const playlists: LibraryPlaylist[] = [
      { id: 1, name: 'Favorites', source: null } as unknown as LibraryPlaylist
    ];

    const caches = createPaletteSearchCaches();
    const scheduler = makeManualScheduler();

    const cancel = warmPaletteSearchCache(songs, albums, playlists, caches, scheduler.schedule);

    // Must not run synchronously on dialog open.
    expect(caches.artistSummaries.has(songs)).toBe(false);
    expect(caches.artists.size).toBe(0);
    expect(caches.tracks.has(songs[0])).toBe(false);
    expect(scheduler.pendingCount()).toBe(1);

    // First idle slice warms playlists + partial songs, not yet finished.
    expect(scheduler.runNext()).toBe(true);
    expect(caches.playlists.has(playlists[0])).toBe(true);
    expect(caches.tracks.has(songs[0])).toBe(true);
    expect(caches.artistSummaries.has(songs)).toBe(false);

    // Drain remaining slices until complete.
    const remainingSlices = scheduler.drain();
    expect(remainingSlices).toBeGreaterThanOrEqual(2);
    expect(scheduler.pendingCount()).toBe(0);

    // Artist summaries and string-keyed artist search cache are now fully warm.
    expect(caches.artistSummaries.has(songs)).toBe(true);
    const summaries = caches.artistSummaries.get(songs)!;
    expect(summaries.length).toBe(55);
    expect(caches.albums.has(albums[0])).toBe(true);
    expect(caches.artists.size).toBe(summaries.length);
    for (const artist of summaries) {
      expect(caches.artists.has(artist.label)).toBe(true);
    }

    cancel();
  });

  it('cancels pending idle slices immediately when the palette closes or builtSongs changes', () => {
    const songs = Array.from({ length: WARM_SLICE * 3 }, (_, idx) =>
      makeSong(idx + 1, { artists: `Artist ${idx % 20}` })
    );
    const caches = createPaletteSearchCaches();
    const scheduler = makeManualScheduler();

    const cancel = warmPaletteSearchCache(songs, [], [], caches, scheduler.schedule);
    expect(scheduler.runNext()).toBe(true);
    expect(scheduler.pendingCount()).toBe(1);

    cancel();
    expect(scheduler.pendingCount()).toBe(0);
    expect(scheduler.drain()).toBe(0);
    expect(caches.artistSummaries.has(songs)).toBe(false);
  });

  it('finishes accurately without double-counting when user types mid-warm or reopens on the same dataset', () => {
    const songs = Array.from({ length: WARM_SLICE * 2 + 25 }, (_, idx) =>
      makeSong(idx + 1, { artists: `Artist ${idx % 10}` })
    );
    const expected = summarizePaletteArtists(songs);
    const caches = createPaletteSearchCaches();
    const scheduler = makeManualScheduler();

    // Start warming, process one slice, then cancel (simulating palette close mid-warm).
    const cancel1 = warmPaletteSearchCache(songs, [], [], caches, scheduler.schedule);
    expect(scheduler.runNext()).toBe(true);
    cancel1();

    // Reopen on the same songs array and process one more slice.
    const cancel2 = warmPaletteSearchCache(songs, [], [], caches, scheduler.schedule);
    expect(scheduler.runNext()).toBe(true);

    // User types before idle warming finishes: getPaletteArtistSummaries finishes remaining songs.
    const midWarmSummaries = getPaletteArtistSummaries(songs, caches);
    expect(midWarmSummaries).toEqual(expected);
    expect(caches.artistSummaries.get(songs)).toBe(midWarmSummaries);

    // Draining the remaining idle slices warms the artist search cache without corrupting counts.
    scheduler.drain();
    expect(caches.artistSummaries.get(songs)).toBe(midWarmSummaries);
    expect(caches.artists.size).toBe(expected.length);
    cancel2();
  });

  it('reuses >95% of cached folded artist labels across a builtSongs refresh and prunes removed labels', () => {
    const initialSongs = Array.from({ length: 200 }, (_, idx) =>
      makeSong(idx + 1, { artists: `Artist ${idx % 100}` })
    );
    const caches = createPaletteSearchCaches();
    const scheduler = makeManualScheduler();

    warmPaletteSearchCache(initialSongs, [], [], caches, scheduler.schedule);
    scheduler.drain();
    expect(caches.artists.size).toBe(100);

    // Refresh builtSongs: brand new ApiSong objects, 99 unchanged artist labels, 1 removed
    // ("Artist 0"), and 1 new ("Brand New Artist").
    const refreshedSongs = [
      ...Array.from({ length: 198 }, (_, idx) => {
        const artistNum = (idx % 99) + 1;
        return makeSong(idx + 1001, { artists: `Artist ${artistNum}` });
      }),
      makeSong(2000, { artists: 'Brand New Artist' }),
      makeSong(2001, { artists: 'Artist 1' })
    ];

    const normalizeSpy = vi.spyOn(match, 'normalizeFields');
    const refreshedArtists = getPaletteArtistSummaries(refreshedSongs, caches);
    const refreshedIndex = indexPaletteArtists(refreshedArtists, caches.artists);

    // Only the 1 new label should run Unicode normalization (99% cache hit rate).
    expect(normalizeSpy).toHaveBeenCalledTimes(1);
    expect(normalizeSpy).toHaveBeenCalledWith('Brand New Artist');
    normalizeSpy.mockRestore();

    // Updated trackCount is reflected on the fresh summary objects, and removed label is pruned.
    expect(refreshedArtists.find((a) => a.label === 'Artist 1')?.trackCount).toBe(3);
    expect(caches.artists.has('Artist 0')).toBe(false);
    expect(caches.artists.has('Brand New Artist')).toBe(true);
    expect(caches.artists.size).toBe(100);

    const hits = match.rankBySearch(refreshedIndex, match.searchTerms('brand new'), 8);
    expect(hits.map((a) => a.label)).toEqual(['Brand New Artist']);
  });
});

describe('CommandPalette.svelte artist search contracts', () => {
  it('uses lightweight artist summaries, string-keyed artist cache, and preserves artist row rendering', () => {
    const source = readFileSync(COMMAND_PALETTE_PATH, 'utf8');

    expect(source).not.toContain('buildArtistGroups');
    expect(source).not.toContain('new WeakMap<GroupSummary');
    expect(source).toContain('getPaletteArtistSummaries(builtSongs, paletteSearchCaches)');
    expect(source).toContain('indexPaletteArtists(artists, artistSearchCache)');
    expect(source).toContain(
      'warmPaletteSearchCache(currentSongs, currentAlbums, currentPlaylists)'
    );
    expect(source).toContain('navigate(`/library?artist=${encodeURIComponent(artist.key)}`)');
    expect(source).toContain('{artist.label}');
    expect(source).toContain('{artist.trackCount}');
  });
});
