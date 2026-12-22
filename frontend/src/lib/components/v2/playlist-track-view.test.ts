import { describe, expect, it } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';
import { playlistReorderBounds } from './playlist-reorder.ts';
import {
  applyPlaylistTrackView,
  filterPlaylistSongs,
  sortPlaylistSongs
} from './playlist-track-view.ts';

function makeSong(overrides: Partial<ApiSong> & { id: number; title: string }): ApiSong {
  return {
    fileName: `${overrides.title}.flac`,
    artist: 'Artist',
    albumArtist: null,
    album: 'Album',
    durationSeconds: 180,
    acquiredAtUtc: '2026-01-01T00:00:00Z',
    spotifyAddedAtUtc: null,
    originKind: 'Downloaded',
    isBuilt: true,
    ...overrides
  } as unknown as ApiSong;
}

describe('playlist-track-view', () => {
  const sampleSongs = [
    makeSong({
      id: 1,
      title: 'Zebra',
      artist: 'Beyoncé',
      album: 'Renaissance',
      durationSeconds: 240,
      acquiredAtUtc: '2026-01-02T00:00:00Z'
    }),
    makeSong({
      id: 2,
      title: 'Alpha (Remix)',
      artist: 'Daft Punk',
      album: 'Discovery',
      durationSeconds: 320,
      acquiredAtUtc: '2026-03-01T00:00:00Z'
    }),
    makeSong({
      id: 3,
      title: 'Midnight City',
      artist: 'M83',
      album: "Hurry Up, We're Dreaming",
      durationSeconds: 150,
      acquiredAtUtc: '2026-02-01T00:00:00Z'
    })
  ];

  it('filters across title, artist, and album with multi-term and diacritic-insensitive matching', () => {
    expect(filterPlaylistSongs(sampleSongs, 'beyonce').map((s) => s.id)).toEqual([1]);
    expect(filterPlaylistSongs(sampleSongs, 'daft discovery').map((s) => s.id)).toEqual([2]);
    expect(filterPlaylistSongs(sampleSongs, 'hurry were').map((s) => s.id)).toEqual([3]);
    expect(filterPlaylistSongs(sampleSongs, '   ').map((s) => s.id)).toEqual([1, 2, 3]);
    expect(filterPlaylistSongs(sampleSongs, 'nonexistent')).toEqual([]);
  });

  it('filters across the full playlist beyond the first 150 rows', () => {
    const longList: ApiSong[] = [];
    for (let i = 1; i <= 200; i++) {
      longList.push(
        makeSong({
          id: i,
          title: i === 187 ? 'Needle in a Haystack' : `Track ${i}`,
          artist: `Artist ${i}`,
          album: `Album ${i}`
        })
      );
    }

    const result = applyPlaylistTrackView(longList, {
      query: 'needle haystack',
      sortKey: 'custom',
      sortDir: 'asc'
    });
    expect(result.songs.map((s) => s.id)).toEqual([187]);
    expect(result.isFiltered).toBe(true);
    expect(result.canReorder).toBe(false);
  });

  it('sorts by custom, title, artist, album, date added, and duration in asc and desc', () => {
    expect(sortPlaylistSongs(sampleSongs, 'custom', 'asc').map((s) => s.id)).toEqual([1, 2, 3]);
    expect(sortPlaylistSongs(sampleSongs, 'custom', 'desc').map((s) => s.id)).toEqual([1, 2, 3]);

    expect(sortPlaylistSongs(sampleSongs, 'title', 'asc').map((s) => s.id)).toEqual([2, 3, 1]);
    expect(sortPlaylistSongs(sampleSongs, 'title', 'desc').map((s) => s.id)).toEqual([1, 3, 2]);

    expect(sortPlaylistSongs(sampleSongs, 'artist', 'asc').map((s) => s.id)).toEqual([1, 2, 3]);
    expect(sortPlaylistSongs(sampleSongs, 'artist', 'desc').map((s) => s.id)).toEqual([3, 2, 1]);

    expect(sortPlaylistSongs(sampleSongs, 'album', 'asc').map((s) => s.id)).toEqual([2, 3, 1]);
    expect(sortPlaylistSongs(sampleSongs, 'album', 'desc').map((s) => s.id)).toEqual([1, 3, 2]);

    expect(sortPlaylistSongs(sampleSongs, 'added', 'desc').map((s) => s.id)).toEqual([2, 3, 1]);
    expect(sortPlaylistSongs(sampleSongs, 'added', 'asc').map((s) => s.id)).toEqual([1, 3, 2]);

    expect(sortPlaylistSongs(sampleSongs, 'dur', 'desc').map((s) => s.id)).toEqual([2, 1, 3]);
    expect(sortPlaylistSongs(sampleSongs, 'dur', 'asc').map((s) => s.id)).toEqual([3, 1, 2]);
  });

  it('disables reordering whenever a search query or non-custom sort is active', () => {
    const customView = applyPlaylistTrackView(sampleSongs, {
      query: '',
      sortKey: 'custom',
      sortDir: 'asc'
    });
    expect(customView.canReorder).toBe(true);

    const searchView = applyPlaylistTrackView(sampleSongs, {
      query: 'alpha',
      sortKey: 'custom',
      sortDir: 'asc'
    });
    expect(searchView.canReorder).toBe(false);

    const sortedView = applyPlaylistTrackView(sampleSongs, {
      query: '',
      sortKey: 'title',
      sortDir: 'asc'
    });
    expect(sortedView.canReorder).toBe(false);

    const customPlaylist = { source: null, addedSongIds: [1, 2, 3] };
    expect(
      playlistReorderBounds(customPlaylist, sampleSongs, sampleSongs.length, customView.canReorder)
    ).toEqual({ start: 0, end: 3 });
    expect(
      playlistReorderBounds(customPlaylist, sampleSongs, sampleSongs.length, sortedView.canReorder)
    ).toBeNull();
  });
});
