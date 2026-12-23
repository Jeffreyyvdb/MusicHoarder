import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { ApiSong, LibraryPlaylist, PlaylistSongsResult } from '#lib/api-client.ts';
import type { SearchEntry } from '#lib/search/match.ts';
import {
  ADD_TRACKS_PAGE_SIZE,
  MAX_PLAYLIST_ADD_SONGS,
  formatAddTracksToast,
  matchLibrarySongs,
  queryLibrarySongs,
  toggleTrackSelection
} from './add-tracks-picker.ts';

function makeSong(
  id: number,
  overrides: Partial<Pick<ApiSong, 'title' | 'artist' | 'albumArtist' | 'album' | 'fileName'>> = {}
): ApiSong {
  return {
    id,
    title: overrides.title ?? `Track ${id}`,
    artist: overrides.artist ?? 'Default Artist',
    albumArtist: overrides.albumArtist ?? overrides.artist ?? 'Default Artist',
    album: overrides.album ?? 'Default Album',
    fileName: overrides.fileName ?? `track-${id}.flac`,
    durationSeconds: 185,
    originKind: 'Downloaded',
    isBuilt: true
  } as unknown as ApiSong;
}

const basePlaylist: LibraryPlaylist = {
  id: 7,
  name: 'Late Night Drive',
  songIds: [1, 2],
  addedSongIds: [1, 2],
  missingCount: 0,
  source: null,
  exportToLibrary: false,
  createdAtUtc: '2026-12-01T00:00:00Z',
  updatedAtUtc: '2026-12-01T00:00:00Z'
} as unknown as LibraryPlaylist;

const mockSongsState = {
  songs: [] as ApiSong[],
  builtSongs: [] as ApiSong[],
  songsById: new Map<number, ApiSong>(),
  isLoading: false,
  hasLoaded: true,
  error: null as string | null,
  hasMixedSources: false,
  loadSongs: vi.fn(),
  revalidate: vi.fn(),
  likedAtOf: vi.fn(() => null)
};

const mockPlaylistsState = {
  byId: new Map<number, LibraryPlaylist>([[7, basePlaylist]]),
  addSongs: vi.fn()
};

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/playlists/7'),
    data: {
      user: { id: 'u1', email: 'owner@example.com', role: 'Admin', isAdmin: true, capabilities: [] }
    }
  }
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: mockSongsState
}));
vi.mock('#lib/stores/playlists.svelte.ts', () => ({
  playlistsStore: mockPlaylistsState
}));

const { default: AddTracksSheet } = await import('./AddTracksSheet.svelte');

beforeEach(() => {
  mockSongsState.songs = [];
  mockSongsState.builtSongs = [];
  mockSongsState.songsById = new Map();
  mockSongsState.isLoading = false;
  mockSongsState.hasLoaded = true;
  mockSongsState.error = null;
  mockSongsState.loadSongs.mockReset();
  mockSongsState.revalidate.mockReset();
  mockPlaylistsState.addSongs.mockReset();
});

describe('add-tracks-picker helpers', () => {
  it('filters and ranks library songs across title, artist, albumArtist, and album', () => {
    const songs = [
      makeSong(1, {
        title: 'Midnight City (Remix)',
        artist: 'M83',
        album: 'Hurry Up, We’re Dreaming'
      }),
      makeSong(2, {
        title: 'Midnight City',
        artist: 'M83',
        album: 'Hurry Up, We’re Dreaming'
      }),
      makeSong(3, {
        title: 'Nightcall',
        artist: 'Kavinsky',
        albumArtist: 'Various Artists',
        album: 'Drive OST'
      }),
      makeSong(4, {
        title: 'Déjà Vu',
        artist: 'Beyoncé',
        album: 'B’Day'
      })
    ];

    // Exact title match outranks remix.
    const midnight = queryLibrarySongs(songs, 'midnight city', ADD_TRACKS_PAGE_SIZE);
    expect(midnight.hasQuery).toBe(true);
    expect(midnight.totalMatches).toBe(2);
    expect(midnight.visible.map((s) => s.id)).toEqual([2, 1]);

    // Multi-term query spanning track artist and album succeeds even when albumArtist differs.
    const drive = queryLibrarySongs(songs, 'kavinsky drive', ADD_TRACKS_PAGE_SIZE);
    expect(drive.totalMatches).toBe(1);
    expect(drive.visible.map((s) => s.id)).toEqual([3]);

    // Diacritics are folded.
    const beyonce = queryLibrarySongs(songs, 'beyonce deja vu', ADD_TRACKS_PAGE_SIZE);
    expect(beyonce.totalMatches).toBe(1);
    expect(beyonce.visible.map((s) => s.id)).toEqual([4]);
  });

  it('caps visible rows to the requested page limit while reporting full match count', () => {
    const songs = Array.from({ length: 120 }, (_, i) =>
      makeSong(i + 1, { title: `Synthwave Track ${i + 1}`, artist: 'Artist' })
    );

    const unfiltered = queryLibrarySongs(songs, '', ADD_TRACKS_PAGE_SIZE);
    expect(unfiltered.hasQuery).toBe(false);
    expect(unfiltered.totalMatches).toBe(120);
    expect(unfiltered.visible).toHaveLength(ADD_TRACKS_PAGE_SIZE);

    const filtered = queryLibrarySongs(songs, 'synthwave', ADD_TRACKS_PAGE_SIZE);
    expect(filtered.hasQuery).toBe(true);
    expect(filtered.totalMatches).toBe(120);
    expect(filtered.visible).toHaveLength(ADD_TRACKS_PAGE_SIZE);

    const expanded = queryLibrarySongs(songs, 'synthwave', ADD_TRACKS_PAGE_SIZE * 2);
    expect(expanded.visible).toHaveLength(ADD_TRACKS_PAGE_SIZE * 2);
    expect(expanded.totalMatches).toBe(120);
    expect(expanded.visible.slice(0, ADD_TRACKS_PAGE_SIZE)).toEqual(filtered.visible);

    const matched = matchLibrarySongs(songs, 'synthwave');
    expect(matched.hasQuery).toBe(true);
    expect(matched.totalMatches).toBe(120);
    expect(matched.matches.slice(0, ADD_TRACKS_PAGE_SIZE)).toEqual(filtered.visible);
    expect(matched.matches.slice(0, ADD_TRACKS_PAGE_SIZE * 2)).toEqual(expanded.visible);
  });

  it('does not normalize songs on empty, whitespace, or punctuation-only queries', () => {
    const songs = [
      makeSong(1, { title: 'Déjà Vu', artist: 'Beyoncé' }),
      makeSong(2, { title: 'Nightcall', artist: 'Kavinsky' })
    ];
    const cache = new WeakMap<ApiSong, SearchEntry<ApiSong>>();

    for (const emptyQuery of ['', '   ', '!!!']) {
      const queried = queryLibrarySongs(songs, emptyQuery, 1, cache);
      expect(queried).toEqual({
        visible: [songs[0]],
        totalMatches: 2,
        hasQuery: false
      });

      const matched = matchLibrarySongs(songs, emptyQuery, cache);
      expect(matched.hasQuery).toBe(false);
      expect(matched.totalMatches).toBe(2);
      expect(matched.matches).toBe(songs);
    }

    for (const song of songs) {
      expect(cache.has(song)).toBe(false);
    }
  });

  it('reuses the module WeakMap cache across repeated queries and handles non-positive limits', () => {
    const songs = [
      makeSong(101, { title: 'Midnight City (Remix)', artist: 'M83' }),
      makeSong(102, { title: 'Midnight City', artist: 'M83' }),
      makeSong(103, { title: 'Nightcall', artist: 'Kavinsky' })
    ];

    const normalizeSpy = vi.spyOn(String.prototype, 'normalize');
    try {
      // First active query populates the module-level WeakMap for all songs (plus the query itself).
      const first = queryLibrarySongs(songs, 'midnight', 1);
      expect(first.totalMatches).toBe(2);
      expect(first.visible.map((s) => s.id)).toEqual([102]);
      expect(normalizeSpy.mock.calls.length).toBeGreaterThan(1);

      // Second query on the same song objects should only normalize the query string itself.
      normalizeSpy.mockClear();
      const second = queryLibrarySongs(songs, 'nightcall', 5);
      expect(second.totalMatches).toBe(1);
      expect(second.visible.map((s) => s.id)).toEqual([103]);
      expect(normalizeSpy).toHaveBeenCalledTimes(1);

      // Non-positive and NaN limits return empty visible rows while still reporting totalMatches.
      for (const limit of [0, -10, 0.5, Number.NaN]) {
        const res = queryLibrarySongs(songs, 'midnight', limit);
        expect(res).toEqual({ visible: [], totalMatches: 2, hasQuery: true });
      }
    } finally {
      normalizeSpy.mockRestore();
    }
  });

  it('preserves multi-select, blocks existing playlist tracks, and enforces the 1000-track cap', () => {
    const existing = new Set([1, 2]);
    let selected = new Set<number>();

    // Already in playlist -> ignored.
    selected = toggleTrackSelection(selected, 1, existing);
    expect([...selected]).toEqual([]);

    // Select and preserve insertion order across multiple picks.
    selected = toggleTrackSelection(selected, 10, existing);
    selected = toggleTrackSelection(selected, 20, existing);
    expect([...selected]).toEqual([10, 20]);

    // Deselect works.
    selected = toggleTrackSelection(selected, 10, existing);
    expect([...selected]).toEqual([20]);

    // Enforce cap of MAX_PLAYLIST_ADD_SONGS (1000).
    expect(MAX_PLAYLIST_ADD_SONGS).toBe(1000);
    const full = new Set(Array.from({ length: MAX_PLAYLIST_ADD_SONGS }, (_, i) => i + 100));
    const afterBlockedAdd = toggleTrackSelection(full, 99999, existing);
    expect(afterBlockedAdd.size).toBe(MAX_PLAYLIST_ADD_SONGS);
    expect(afterBlockedAdd.has(99999)).toBe(false);

    // Deselecting while at the cap is still allowed.
    const afterDeselect = toggleTrackSelection(full, 100, existing);
    expect(afterDeselect.size).toBe(MAX_PLAYLIST_ADD_SONGS - 1);
    expect(afterDeselect.has(100)).toBe(false);
  });

  it('formats toast summaries for added, partial already-present, and all already-present results', () => {
    const makeResult = (added: number, alreadyPresent: number): PlaylistSongsResult => ({
      added,
      alreadyPresent,
      playlist: basePlaylist
    });

    expect(formatAddTracksToast(makeResult(0, 2))).toEqual({
      kind: 'info',
      title: 'Already in Late Night Drive'
    });

    expect(formatAddTracksToast(makeResult(3, 1))).toEqual({
      kind: 'success',
      title: 'Added 3 to Late Night Drive',
      description: '1 was already on it.'
    });

    expect(formatAddTracksToast(makeResult(2, 4))).toEqual({
      kind: 'success',
      title: 'Added 2 to Late Night Drive',
      description: '4 were already on it.'
    });

    expect(formatAddTracksToast(makeResult(1, 0))).toEqual({
      kind: 'success',
      title: 'Added 1 track to Late Night Drive'
    });

    expect(formatAddTracksToast(makeResult(5, 0))).toEqual({
      kind: 'success',
      title: 'Added 5 tracks to Late Night Drive'
    });
  });
});

describe('AddTracksSheet SSR smoke', () => {
  it('mounts cleanly when closed and when open with built songs', () => {
    const songs = [makeSong(1, { title: 'Existing' }), makeSong(3, { title: 'Candidate' })];
    mockSongsState.songs = songs;
    mockSongsState.builtSongs = songs;
    mockSongsState.songsById = new Map(songs.map((s) => [s.id, s]));

    expect(() =>
      render(AddTracksSheet, { props: { open: false, playlist: basePlaylist } })
    ).not.toThrow();
    expect(() =>
      render(AddTracksSheet, { props: { open: true, playlist: basePlaylist } })
    ).not.toThrow();
  });

  it('publishes measured sticky header height plus 8px buffer into --mh-subheader-h', () => {
    const source = readFileSync(join(import.meta.dirname, 'AddTracksSheet.svelte'), 'utf8');
    expect(source).toContain('const STICKY_HEADER_FOCUS_BUFFER = 8;');
    expect(source).toContain('const DEFAULT_STICKY_HEADER_PAD = 72;');
    expect(source).toContain('bind:this={stickyHeaderEl}');
    expect(source).toContain('new ResizeObserver');
    expect(source).toContain('entry.borderBoxSize[0]?.blockSize');
    expect(source).toContain('height + STICKY_HEADER_FOCUS_BUFFER');
    expect(source).toContain('ro.disconnect()');
    expect(source).toContain('style="--mh-subheader-h: {stickyHeaderPad}px"');

    const bottomSheetSource = readFileSync(
      join(import.meta.dirname, '..', 'ui', 'bottom-sheet', 'bottom-sheet.svelte'),
      'utf8'
    );
    expect(bottomSheetSource).toContain('scroll-pt-(--mh-subheader-h,0px)');
  });
});
