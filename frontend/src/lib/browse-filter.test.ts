import { describe, expect, it } from 'vitest';
import type { ApiSong } from './api/songs';
import {
  buildDecadeGroups,
  buildGenreGroups,
  decadeKeyForYear,
  genresForSong,
  isLosslessSong,
  isLossySong
} from './api/songs';
import {
  applyBrowseFilter,
  browseFilterChips,
  browseFilterLabel,
  parseBrowseFilter
} from './browse-filter';

function song(id: number, over: Partial<ApiSong> = {}): ApiSong {
  return {
    id,
    fileName: `track-${id}.flac`,
    extension: '.flac',
    title: `Track ${id}`,
    artist: 'Artist A',
    album: 'Album A',
    year: 1995,
    genre: 'Electronic',
    durationSeconds: 180,
    fileSizeBytes: 5_000_000,
    isBuilt: true,
    ...over
  } as ApiSong;
}

describe('genresForSong', () => {
  it('splits multi-value semicolon-joined genre tags and deduplicates case-insensitively', () => {
    expect(
      genresForSong(song(1, { genre: 'Electronic; Ambient ; electronic; Synth-Pop;  ; IDM' }))
    ).toEqual(['Electronic', 'Ambient', 'Synth-Pop', 'IDM']);
    expect(genresForSong(song(2, { genre: '  ' }))).toEqual([]);
    expect(genresForSong(song(3, { genre: null }))).toEqual([]);
  });
});

describe('decadeKeyForYear', () => {
  it('maps decade boundaries accurately and falls back to unknown', () => {
    expect(decadeKeyForYear(1990)).toBe('1990s');
    expect(decadeKeyForYear(1999)).toBe('1990s');
    expect(decadeKeyForYear(2000)).toBe('2000s');
    expect(decadeKeyForYear(2024)).toBe('2020s');
    expect(decadeKeyForYear(null)).toBe('unknown');
    expect(decadeKeyForYear(0)).toBe('unknown');
    expect(decadeKeyForYear(-5)).toBe('unknown');
  });
});

describe('audio format detection', () => {
  it('distinguishes lossless and lossy extensions case-insensitively', () => {
    expect(isLosslessSong(song(1, { extension: '.flac' }))).toBe(true);
    expect(isLossySong(song(1, { extension: '.flac' }))).toBe(false);
    expect(isLosslessSong(song(2, { extension: 'WAV' }))).toBe(true);
    expect(isLosslessSong(song(3, { extension: '.aiff' }))).toBe(true);

    expect(isLosslessSong(song(4, { extension: '.mp3' }))).toBe(false);
    expect(isLossySong(song(4, { extension: '.mp3' }))).toBe(true);
    expect(isLossySong(song(5, { extension: 'opus' }))).toBe(true);
    expect(isLosslessSong(song(6, { extension: '' }))).toBe(false);
    expect(isLossySong(song(6, { extension: '' }))).toBe(false);
  });
});

describe('buildGenreGroups and buildDecadeGroups', () => {
  it('aggregates normalized genres and decades with accurate album and track counts', () => {
    const rows = [
      song(1, { album: 'Homogenic', artist: 'Bjork', genre: 'Electronic; Trip-Hop', year: 1997 }),
      song(2, { album: 'Homogenic', artist: 'Bjork', genre: 'electronic', year: 1997 }),
      song(3, { album: 'Vespertine', artist: 'Bjork', genre: 'Electronic', year: 2001 }),
      song(4, { album: 'Untitled', artist: 'Mystery', genre: null, year: null })
    ];

    const genres = buildGenreGroups(rows);
    expect(
      genres.map((g) => ({ label: g.label, albums: g.albumCount, tracks: g.trackCount }))
    ).toEqual([
      { label: 'Electronic', albums: 2, tracks: 3 },
      { label: 'Trip-Hop', albums: 1, tracks: 1 }
    ]);

    const decades = buildDecadeGroups(rows);
    expect(
      decades.map((d) => ({
        key: d.key,
        label: d.label,
        albums: d.albumCount,
        tracks: d.trackCount
      }))
    ).toEqual([
      { key: '2000s', label: '2000s', albums: 1, tracks: 1 },
      { key: '1990s', label: '1990s', albums: 1, tracks: 2 },
      { key: 'unknown', label: 'Unknown', albums: 1, tracks: 1 }
    ]);
  });
});

describe('browse-filter URL parsing, application, and labeling', () => {
  const rows = [
    song(1, {
      artist: 'Bjork',
      album: 'Homogenic',
      genre: 'Electronic; Trip-Hop',
      year: 1997,
      extension: '.flac'
    }),
    song(2, {
      artist: 'Bjork',
      album: 'Homogenic',
      genre: 'Electronic',
      year: 1997,
      extension: '.mp3',
      fileName: 't2.mp3'
    }),
    song(3, {
      artist: 'Daft Punk',
      album: 'Discovery',
      genre: 'Electronic',
      year: 2001,
      extension: '.flac'
    }),
    song(4, {
      artist: 'Miles Davis',
      album: 'Kind of Blue',
      genre: 'Jazz',
      year: 1959,
      extension: '.wav'
    })
  ];

  it('parses genre, decade, format, artist, and year from URLSearchParams', () => {
    const filter = parseBrowseFilter(
      new URLSearchParams('genre=Electronic&decade=1990s&format=lossless&artist=Bjork')
    );
    expect(filter).toEqual({
      artist: 'Bjork',
      genre: 'Electronic',
      decade: 1990,
      format: 'lossless'
    });
    expect(browseFilterLabel(filter!)).toBe('Bjork · Electronic · 1990s · Lossless');
  });

  it('ignores invalid format values and combines active filters with AND semantics', () => {
    const badFormat = parseBrowseFilter(new URLSearchParams('format=bogus&decade=1990s'));
    expect(badFormat?.format).toBeUndefined();
    expect(applyBrowseFilter(rows, badFormat).map((s) => s.id)).toEqual([1, 2]);

    const combined = parseBrowseFilter(
      new URLSearchParams('genre=electronic&decade=1990s&format=lossless')
    );
    expect(applyBrowseFilter(rows, combined).map((s) => s.id)).toEqual([1]);

    const lossy = parseBrowseFilter(new URLSearchParams('format=lossy'));
    expect(applyBrowseFilter(rows, lossy).map((s) => s.id)).toEqual([2]);
  });

  it('builds individual removable chips for every active browse facet including unknown year and decade', () => {
    const allFacets = parseBrowseFilter(
      new URLSearchParams('artist=Bjork&genre=Electronic&decade=1990s&year=1997&format=lossless')
    );
    expect(browseFilterChips(allFacets!)).toEqual([
      { key: 'artist', label: 'Bjork', ariaLabel: 'Remove artist filter Bjork' },
      { key: 'genre', label: 'Electronic', ariaLabel: 'Remove genre filter Electronic' },
      { key: 'decade', label: '1990s', ariaLabel: 'Remove decade filter 1990s' },
      { key: 'year', label: '1997', ariaLabel: 'Remove year filter 1997' },
      { key: 'format', label: 'Lossless', ariaLabel: 'Remove format filter Lossless' }
    ]);

    const unknownYear = parseBrowseFilter(new URLSearchParams('year=unknown'));
    expect(browseFilterChips(unknownYear!)).toEqual([
      { key: 'year', label: 'Unknown', ariaLabel: 'Remove year filter Unknown' }
    ]);

    const unknownDecade = parseBrowseFilter(new URLSearchParams('decade=unknown&format=lossy'));
    expect(browseFilterChips(unknownDecade!)).toEqual([
      { key: 'decade', label: 'Unknown', ariaLabel: 'Remove decade filter Unknown' },
      { key: 'format', label: 'Lossy', ariaLabel: 'Remove format filter Lossy' }
    ]);
  });
});
