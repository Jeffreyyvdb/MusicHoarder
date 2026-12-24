import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import type { AlbumSummaryDto, FriendGrantView } from '#lib/api-client.ts';
import PeopleLibraryPicker from './PeopleLibraryPicker.svelte';
import {
  derivePickerArtists,
  filterPickerAlbums,
  filterPickerArtists,
  formatAlbumMeta,
  formatArtistMeta,
  isAlbumCoveredByGrants,
  isArtistCoveredByGrants,
  MAX_PICKER_RESULTS,
  sortPickerAlbums
} from './people-library-picker.ts';

function makeAlbum(
  overrides: Partial<AlbumSummaryDto> & { title: string; artist: string }
): AlbumSummaryDto {
  const key =
    overrides.key ?? `${overrides.artist.toLowerCase()}::${overrides.title.toLowerCase()}`;
  return {
    key,
    folderKeys: [key],
    nameKey: key,
    year: 2007,
    trackCount: 10,
    durationSeconds: 2400,
    byteSize: 100_000,
    genre: null,
    label: null,
    catalogNumber: null,
    upc: null,
    releaseDate: null,
    musicBrainzReleaseId: null,
    coverSongId: 101,
    addedAtUtc: null,
    playCount: 0,
    trackIds: [101],
    ...overrides
  };
}

function makeGrant(
  overrides: Partial<FriendGrantView> & { scope: FriendGrantView['scope'] }
): FriendGrantView {
  return {
    id: 1,
    artist: null,
    album: null,
    createdAtUtc: '2026-12-01T00:00:00Z',
    ...overrides
  };
}

const SAMPLE_ALBUMS: AlbumSummaryDto[] = [
  makeAlbum({
    key: 'rh-ir',
    title: 'In Rainbows',
    artist: 'Radiohead',
    year: 2007,
    trackCount: 10,
    coverSongId: 42
  }),
  makeAlbum({
    key: 'rh-ir2',
    title: 'In Rainbows Disk 2',
    artist: 'Radiohead',
    year: 2007,
    trackCount: 8,
    coverSongId: 43
  }),
  makeAlbum({
    key: 'rh-ok',
    title: 'OK Computer',
    artist: 'Radiohead',
    year: 1997,
    trackCount: 12,
    coverSongId: 44
  }),
  makeAlbum({
    key: 'bj-hom',
    title: 'Homogenic',
    artist: 'Björk',
    year: 1997,
    trackCount: 10,
    coverSongId: 50
  }),
  makeAlbum({
    key: 'dp-dis',
    title: 'Discovery',
    artist: 'Daft Punk',
    year: 2001,
    trackCount: 14,
    coverSongId: null
  })
];

describe('people-library-picker helpers', () => {
  it('derives deduplicated artists case-insensitively with album counts and alphabetical order', () => {
    const albums = [
      makeAlbum({ key: 'a1', title: 'OK Computer', artist: 'Radiohead', trackCount: 12 }),
      makeAlbum({ key: 'a2', title: 'In Rainbows', artist: ' radiohead ', trackCount: 10 }),
      makeAlbum({ key: 'a3', title: 'Homogenic', artist: 'Björk', trackCount: 10 }),
      makeAlbum({ key: 'a4', title: 'Untitled', artist: '   ', trackCount: 1 })
    ];

    const artists = derivePickerArtists(albums);
    expect(artists).toEqual([
      { key: 'björk', name: 'Björk', albumCount: 1, trackCount: 10 },
      { key: 'radiohead', name: 'Radiohead', albumCount: 2, trackCount: 22 }
    ]);
  });

  it('detects direct, artist-level, and library-level grant coverage case-insensitively', () => {
    const directAlbum = makeGrant({
      id: 1,
      scope: 'Album',
      artist: 'radiohead',
      album: 'ok computer'
    });
    const artistGrant = makeGrant({ id: 2, scope: 'Artist', artist: 'Björk' });
    const libraryGrant = makeGrant({ id: 3, scope: 'Library' });

    expect(
      isAlbumCoveredByGrants({ artist: 'Radiohead', title: 'OK Computer' }, [directAlbum])
    ).toBe(true);
    expect(
      isAlbumCoveredByGrants({ artist: 'Radiohead', title: 'In Rainbows' }, [directAlbum])
    ).toBe(false);
    expect(isAlbumCoveredByGrants({ artist: 'Björk', title: 'Homogenic' }, [artistGrant])).toBe(
      true
    );
    expect(
      isAlbumCoveredByGrants({ artist: 'Daft Punk', title: 'Discovery' }, [libraryGrant])
    ).toBe(true);

    expect(isArtistCoveredByGrants('Radiohead', [directAlbum])).toBe(false);
    expect(isArtistCoveredByGrants('björk', [artistGrant])).toBe(true);
    expect(isArtistCoveredByGrants('Daft Punk', [libraryGrant])).toBe(true);
  });

  it('filters albums by title, artist, and folded diacritics and caps results at 25', () => {
    const sorted = sortPickerAlbums(SAMPLE_ALBUMS);

    expect(filterPickerAlbums(sorted, 'rainbows').map((a) => a.title)).toEqual([
      'In Rainbows',
      'In Rainbows Disk 2'
    ]);
    expect(filterPickerAlbums(sorted, 'bjork').map((a) => a.title)).toEqual(['Homogenic']);
    expect(filterPickerAlbums(sorted, 'radiohead ok').map((a) => a.title)).toEqual(['OK Computer']);
    expect(filterPickerAlbums(sorted, 'nonexistent')).toEqual([]);

    const manyAlbums = Array.from({ length: 40 }, (_, i) =>
      makeAlbum({ key: `k-${i}`, title: `Rainbow Session ${i}`, artist: 'Radiohead' })
    );
    expect(filterPickerAlbums(manyAlbums, '')).toHaveLength(MAX_PICKER_RESULTS);
    expect(filterPickerAlbums(manyAlbums, 'rainbow')).toHaveLength(MAX_PICKER_RESULTS);
  });

  it('filters artists by folded name and caps results at 25', () => {
    const artists = derivePickerArtists(SAMPLE_ALBUMS);

    expect(filterPickerArtists(artists, 'radio').map((a) => a.name)).toEqual(['Radiohead']);
    expect(filterPickerArtists(artists, 'bjork').map((a) => a.name)).toEqual(['Björk']);
    expect(filterPickerArtists(artists, 'unknown')).toEqual([]);

    const manyArtists = Array.from({ length: 35 }, (_, i) => ({
      key: `band-${i}`,
      name: `Band ${i}`,
      albumCount: 1,
      trackCount: 8
    }));
    expect(filterPickerArtists(manyArtists, 'band')).toHaveLength(MAX_PICKER_RESULTS);
  });

  it('formats album and artist secondary metadata lines', () => {
    expect(formatAlbumMeta({ artist: 'Radiohead', year: 2007, trackCount: 10 })).toBe(
      'Radiohead · 2007 · 10 tracks'
    );
    expect(formatAlbumMeta({ artist: 'Radiohead', year: null, trackCount: 1 })).toBe(
      'Radiohead · 1 track'
    );
    expect(formatArtistMeta({ albumCount: 1 })).toBe('1 album');
    expect(formatArtistMeta({ albumCount: 4 })).toBe('4 albums');
  });
});

describe('PeopleLibraryPicker SSR rendering', () => {
  const artists = derivePickerArtists(SAMPLE_ALBUMS);
  const grants: FriendGrantView[] = [
    makeGrant({ id: 1, scope: 'Album', artist: 'Radiohead', album: 'OK Computer' }),
    makeGrant({ id: 2, scope: 'Artist', artist: 'Björk' })
  ];

  it('renders album combobox with cover art, 16px mobile input, and Already shared disabled option', () => {
    const { body } = render(PeopleLibraryPicker, {
      props: {
        id: 'grant-picker-1',
        scope: 'album',
        albums: SAMPLE_ALBUMS,
        artists,
        grants,
        onRetry: () => {},
        selected: null,
        onSelect: () => {},
        onClear: () => {},
        open: true,
        query: 'radiohead'
      }
    });

    expect(body).toContain('id="grant-picker-1"');
    expect(body).toContain('role="combobox"');
    expect(body).toContain('role="listbox"');
    expect(body).toContain('aria-label="Matching albums"');
    expect(body).toContain('text-base');
    expect(body).toContain('In Rainbows');
    expect(body).toContain('Radiohead · 2007 · 10 tracks');
    expect(body).toContain('OK Computer');
    expect(body).toContain('Already shared');
    expect(body).toContain('aria-disabled="true"');
  });

  it('renders inline retry state on catalog load failure instead of free-text fallback', () => {
    const { body } = render(PeopleLibraryPicker, {
      props: {
        id: 'grant-picker-6',
        scope: 'album',
        albums: [],
        artists: [],
        grants: [],
        loadError: 'Could not load your library.',
        onRetry: () => {},
        selected: null,
        onSelect: () => {},
        onClear: () => {}
      }
    });

    expect(body).toContain('role="alert"');
    expect(body).toContain('Could not load your library.');
    expect(body).toContain('Retry');
    expect(body).not.toContain('<input');
  });
});
