import { describe, expect, it } from 'vitest';
import {
  hydrateAlbums,
  sortAlbumsByLastPlayed,
  type AlbumSummary,
  type ApiSong
} from './api-client';
import { albumCard as card } from '#lib/testing/library-fixtures.ts';

function song(over: Partial<ApiSong>): ApiSong {
  return { id: 0, fileName: 'track.flac', artist: 'Artist', album: 'Album', ...over } as ApiSong;
}

/** An album card hydrated against real song rows, so `.songs` (and lastPlayedAtUtc) is populated. */
function albumWithSongs(title: string, lastPlayedTimes: (string | null)[]): AlbumSummary {
  const songs = lastPlayedTimes.map((t, i) => song({ id: i, lastPlayedAtUtc: t }));
  const byId = new Map(songs.map((s) => [s.id, s]));
  const dto = card({ title, trackIds: songs.map((s) => s.id) });
  return hydrateAlbums([dto], byId)[0];
}

describe('sortAlbumsByLastPlayed', () => {
  it('most recently played first, ties in input order, never-played left out', () => {
    const albums = [
      albumWithSongs('Never played', [null, null]),
      albumWithSongs('Played once', ['2024-01-01T00:00:00Z']),
      albumWithSongs('Played twice, most recent wins', [
        '2023-01-01T00:00:00Z',
        '2026-06-01T00:00:00Z'
      ]),
      albumWithSongs('Tied with "Played once"', ['2024-01-01T00:00:00Z']),
      albumWithSongs('Missing timestamp only', [null])
    ];

    expect(sortAlbumsByLastPlayed(albums).map((a) => a.title)).toEqual([
      'Played twice, most recent wins',
      'Played once',
      'Tied with "Played once"'
    ]);
  });
});
