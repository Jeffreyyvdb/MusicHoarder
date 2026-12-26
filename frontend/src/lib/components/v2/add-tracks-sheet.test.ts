import { describe, expect, it } from 'vitest';
import type { ApiSong, LibraryPlaylist, PlaylistSongsResult } from '#lib/api-client.ts';
import {
  MAX_PLAYLIST_ADD_SONGS,
  formatAddTracksToast,
  matchLibrarySongs,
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
    const midnight = matchLibrarySongs(songs, 'midnight city');
    expect(midnight.hasQuery).toBe(true);
    expect(midnight.totalMatches).toBe(2);
    expect(midnight.matches.map((s) => s.id)).toEqual([2, 1]);

    // Multi-term query spanning track artist and album succeeds even when albumArtist differs.
    const drive = matchLibrarySongs(songs, 'kavinsky drive');
    expect(drive.totalMatches).toBe(1);
    expect(drive.matches.map((s) => s.id)).toEqual([3]);

    // Diacritics are folded.
    const beyonce = matchLibrarySongs(songs, 'beyonce deja vu');
    expect(beyonce.totalMatches).toBe(1);
    expect(beyonce.matches.map((s) => s.id)).toEqual([4]);
  });

  it('returns the library itself without a query and every match with one', () => {
    const songs = Array.from({ length: 120 }, (_, i) =>
      makeSong(i + 1, { title: `Synthwave Track ${i + 1}`, artist: 'Artist' })
    );

    const unfiltered = matchLibrarySongs(songs, '');
    expect(unfiltered.hasQuery).toBe(false);
    expect(unfiltered.totalMatches).toBe(120);
    expect(unfiltered.matches).toBe(songs);

    const filtered = matchLibrarySongs(songs, 'synthwave');
    expect(filtered.hasQuery).toBe(true);
    expect(filtered.totalMatches).toBe(120);
    expect(filtered.matches).toHaveLength(120);

    // Bounded top-k returns the exact prefix while preserving totalMatches.
    const bounded = matchLibrarySongs(songs, 'synthwave', 50);
    expect(bounded.hasQuery).toBe(true);
    expect(bounded.totalMatches).toBe(120);
    expect(bounded.matches).toHaveLength(50);
    expect(bounded.matches.map((s) => s.id)).toEqual(
      filtered.matches.slice(0, 50).map((s) => s.id)
    );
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
