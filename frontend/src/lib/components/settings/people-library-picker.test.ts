import { parse, type AST } from 'svelte/compiler';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import type { AlbumSummaryDto, FriendGrantView } from '#lib/api-client.ts';
import { indexForSearch, rankBySearch, searchTerms, type SearchEntry } from '#lib/search/match.ts';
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
  sortPickerAlbums,
  type PickerArtist
} from './people-library-picker.ts';

function getAttr(element: AST.RegularElement, name: string): string | undefined {
  for (const attr of element.attributes) {
    if (attr.type !== 'Attribute' || attr.name !== name) continue;
    if (attr.value === true) return '';
    if (Array.isArray(attr.value) && attr.value.length === 1 && attr.value[0]?.type === 'Text') {
      return attr.value[0].data;
    }
  }
  return undefined;
}

function findElement(
  nodes: AST.Fragment['nodes'],
  predicate: (el: AST.RegularElement) => boolean
): AST.RegularElement | undefined {
  for (const node of nodes) {
    if (node.type !== 'RegularElement') continue;
    if (predicate(node)) return node;
    const found = findElement(node.fragment.nodes, predicate);
    if (found) return found;
  }
  return undefined;
}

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

  it('skips normalization on empty queries, reuses WeakMap entries on appends, and matches rankBySearch', () => {
    const albums = sortPickerAlbums(SAMPLE_ALBUMS);
    const albumCache = new WeakMap<AlbumSummaryDto, SearchEntry<AlbumSummaryDto>>();
    expect(filterPickerAlbums(albums, '', MAX_PICKER_RESULTS, albumCache)).toEqual(albums);
    expect(filterPickerAlbums(albums, '   ', MAX_PICKER_RESULTS, albumCache)).toEqual(albums);
    for (const album of albums) expect(albumCache.has(album)).toBe(false);

    const matchedAlbums = filterPickerAlbums(albums, 'rainbows', MAX_PICKER_RESULTS, albumCache);
    const expectedAlbums = rankBySearch(
      indexForSearch(albums, (a) => [a.title, a.artist]),
      searchTerms('rainbows'),
      MAX_PICKER_RESULTS
    );
    expect(matchedAlbums).toEqual(expectedAlbums);
    const cachedFirst = albumCache.get(albums[0]);
    expect(cachedFirst).toBeDefined();

    const appendedAlbum = makeAlbum({
      key: 'rh-rain',
      title: 'Rainbow Live',
      artist: 'Radiohead'
    });
    const appendedAlbums = [...albums, appendedAlbum];
    expect(filterPickerAlbums(appendedAlbums, 'rainbow', MAX_PICKER_RESULTS, albumCache)).toEqual(
      rankBySearch(
        indexForSearch(appendedAlbums, (a) => [a.title, a.artist]),
        searchTerms('rainbow'),
        MAX_PICKER_RESULTS
      )
    );
    expect(albumCache.get(albums[0])).toBe(cachedFirst);
    expect(albumCache.has(appendedAlbum)).toBe(true);

    const artists = derivePickerArtists(SAMPLE_ALBUMS);
    const artistCache = new WeakMap<PickerArtist, SearchEntry<PickerArtist>>();
    expect(filterPickerArtists(artists, '', MAX_PICKER_RESULTS, artistCache)).toEqual(artists);
    for (const artist of artists) expect(artistCache.has(artist)).toBe(false);

    expect(filterPickerArtists(artists, 'bjork', MAX_PICKER_RESULTS, artistCache)).toEqual(
      rankBySearch(
        indexForSearch(artists, (a) => [a.name]),
        searchTerms('bjork'),
        MAX_PICKER_RESULTS
      )
    );
    expect(artistCache.has(artists[0])).toBe(true);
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

  it('renders artist combobox with artist portrait URL and album counts', () => {
    const { body } = render(PeopleLibraryPicker, {
      props: {
        id: 'grant-picker-2',
        scope: 'artist',
        albums: SAMPLE_ALBUMS,
        artists,
        grants,
        onRetry: () => {},
        selected: null,
        onSelect: () => {},
        onClear: () => {},
        open: true,
        query: ''
      }
    });

    expect(body).toContain('aria-label="Matching artists"');
    expect(body).toContain('/api/artists/image?name=Radiohead');
    expect(body).toContain('3 albums');
    expect(body).toContain('Björk');
    expect(body).toContain('Already shared');
  });

  it('renders clear empty states for non-matching album and artist queries', () => {
    const albumEmpty = render(PeopleLibraryPicker, {
      props: {
        id: 'grant-picker-3',
        scope: 'album',
        albums: SAMPLE_ALBUMS,
        artists,
        grants: [],
        onRetry: () => {},
        selected: null,
        onSelect: () => {},
        onClear: () => {},
        open: true,
        query: 'zzz-does-not-exist'
      }
    }).body;
    expect(albumEmpty).toContain('No matching albums in your library');

    const artistEmpty = render(PeopleLibraryPicker, {
      props: {
        id: 'grant-picker-4',
        scope: 'artist',
        albums: SAMPLE_ALBUMS,
        artists,
        grants: [],
        onRetry: () => {},
        selected: null,
        onSelect: () => {},
        onClear: () => {},
        open: true,
        query: 'zzz-does-not-exist'
      }
    }).body;
    expect(artistEmpty).toContain('No matching artists in your library');
  });

  it('renders selected chip with clear button', () => {
    const { body } = render(PeopleLibraryPicker, {
      props: {
        id: 'grant-picker-5',
        scope: 'album',
        albums: SAMPLE_ALBUMS,
        artists,
        grants: [],
        onRetry: () => {},
        selected: {
          scope: 'album',
          key: 'rh-ir',
          artist: 'Radiohead',
          album: 'In Rainbows',
          year: 2007,
          trackCount: 10,
          coverSongId: 42
        },
        onSelect: () => {},
        onClear: () => {}
      }
    });

    expect(body).toContain('data-slot="library-picker-chip"');
    expect(body).toContain('In Rainbows');
    expect(body).toContain('Radiohead · 2007 · 10 tracks');
    expect(body).toContain('aria-label="Clear selected album In Rainbows"');
  });

  it('renders selected artist chip with portrait URL, album count, and clear button', () => {
    const { body } = render(PeopleLibraryPicker, {
      props: {
        id: 'grant-picker-5b',
        scope: 'artist',
        albums: SAMPLE_ALBUMS,
        artists,
        grants: [],
        onRetry: () => {},
        selected: {
          scope: 'artist',
          key: 'radiohead',
          artist: 'Radiohead',
          albumCount: 3
        },
        onSelect: () => {},
        onClear: () => {}
      }
    });

    expect(body).toContain('data-slot="library-picker-chip"');
    expect(body).toContain('/api/artists/image?name=Radiohead');
    expect(body).toContain('Radiohead');
    expect(body).toContain('3 albums');
    expect(body).toContain('aria-label="Clear selected artist Radiohead"');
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

  it('emits aria-expanded="false" and omits aria-labelledby and listbox when collapsed', () => {
    const { body } = render(PeopleLibraryPicker, {
      props: {
        id: 'grant-picker-7',
        scope: 'album',
        albums: SAMPLE_ALBUMS,
        artists,
        grants: [],
        onRetry: () => {},
        selected: null,
        onSelect: () => {},
        onClear: () => {},
        open: false
      }
    });

    const ast = parse(body, { modern: true });
    const input = findElement(
      ast.fragment.nodes,
      (el) => el.name === 'input' && getAttr(el, 'role') === 'combobox'
    );

    expect(input).toBeDefined();
    expect(getAttr(input!, 'id')).toBe('grant-picker-7');
    expect(getAttr(input!, 'aria-expanded')).toBe('false');
    expect(getAttr(input!, 'aria-labelledby')).toBeUndefined();
    expect(body).not.toContain('role="listbox"');
  });

  it('emits aria-expanded="true", omits hidden aria-labelledby, and mounts listbox when open', () => {
    const { body } = render(PeopleLibraryPicker, {
      props: {
        id: 'grant-picker-8',
        scope: 'album',
        albums: SAMPLE_ALBUMS,
        artists,
        grants: [],
        onRetry: () => {},
        selected: null,
        onSelect: () => {},
        onClear: () => {},
        open: true
      }
    });

    const ast = parse(body, { modern: true });
    const input = findElement(
      ast.fragment.nodes,
      (el) => el.name === 'input' && getAttr(el, 'role') === 'combobox'
    );

    expect(input).toBeDefined();
    expect(getAttr(input!, 'id')).toBe('grant-picker-8');
    expect(getAttr(input!, 'aria-expanded')).toBe('true');
    expect(getAttr(input!, 'aria-labelledby')).toBeUndefined();
    expect(body).toContain('role="listbox"');
  });

  it('renders a disabled busy input with the control id alongside a status message while loading', () => {
    const { body } = render(PeopleLibraryPicker, {
      props: {
        id: 'grant-picker-9',
        scope: 'album',
        albums: [],
        artists: [],
        grants: [],
        loading: true,
        describedBy: 'grant-picker-9-hint',
        onRetry: () => {},
        selected: null,
        onSelect: () => {},
        onClear: () => {}
      }
    });

    const ast = parse(body, { modern: true });
    const input = findElement(
      ast.fragment.nodes,
      (el) => el.name === 'input' && getAttr(el, 'id') === 'grant-picker-9'
    );
    const status = findElement(ast.fragment.nodes, (el) => getAttr(el, 'role') === 'status');

    expect(input).toBeDefined();
    expect(getAttr(input!, 'disabled')).toBe('');
    expect(getAttr(input!, 'aria-busy')).toBe('true');
    expect(getAttr(input!, 'aria-describedby')).toBe('grant-picker-9-hint');
    expect(getAttr(input!, 'class')).toContain('text-base');
    expect(status).toBeDefined();
    expect(body).toContain('Loading your library…');
  });
});
