import { describe, expect, it } from 'vitest';
import {
  hydrateAlbums,
  sortAlbumsByLastPlayed,
  type AlbumSummary,
  type AlbumSummaryDto,
  type ApiSong
} from './api-client';

function song(over: Partial<ApiSong>): ApiSong {
  return { id: 0, fileName: 'track.flac', artist: 'Artist', album: 'Album', ...over } as ApiSong;
}

/** Minimal album card as the API sends it — see album-grouping.test.ts for the fuller version. */
function card(over: Partial<AlbumSummaryDto> = {}): AlbumSummaryDto {
  const artist = over.artist ?? 'Artist';
  const title = over.title ?? 'Album';
  return {
    key: `${artist.toLowerCase()}::${title.toLowerCase()}`,
    folderKeys: [],
    nameKey: `${artist.toLowerCase()}::${title.toLowerCase()}`,
    title,
    artist,
    year: null,
    trackCount: 0,
    durationSeconds: 0,
    byteSize: 0,
    genre: null,
    label: null,
    catalogNumber: null,
    upc: null,
    releaseDate: null,
    musicBrainzReleaseId: null,
    coverSongId: null,
    addedAtUtc: null,
    playCount: 0,
    trackIds: [],
    ...over
  };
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
