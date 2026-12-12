import { describe, expect, it } from 'vitest';
import {
  catalogPaletteStatus,
  commandPaletteLabel,
  commandPaletteStatus
} from './command-palette-status.ts';

describe('commandPaletteLabel', () => {
  it('includes the catalog when the viewer can search it', () => {
    expect(commandPaletteLabel(true)).toBe(
      'Search playlists, tracks, albums, artists, pages, or catalog'
    );
  });

  it('omits the catalog when the viewer cannot search it', () => {
    expect(commandPaletteLabel(false)).toBe('Search playlists, tracks, albums, artists, or pages');
  });
});

describe('catalogPaletteStatus', () => {
  it('announces catalog loading', () => {
    expect(catalogPaletteStatus({ status: 'loading' }, 'daft punk')).toBe(
      'Searching catalog for “daft punk”…'
    );
  });

  it('announces catalog errors', () => {
    expect(
      catalogPaletteStatus({ status: 'error', message: 'Search is unavailable right now.' }, 'test')
    ).toBe('Search is unavailable right now.');
  });

  it('announces empty catalog results', () => {
    expect(
      catalogPaletteStatus({ status: 'ready', artists: [], albums: [], tracks: [] }, 'xyzzy')
    ).toBe('Nothing in the catalog for “xyzzy”.');
  });

  it('announces settled catalog result counts with singular and plural forms', () => {
    expect(
      catalogPaletteStatus({ status: 'ready', artists: [{}], albums: [], tracks: [] }, 'daft')
    ).toBe('1 catalog result for “daft”.');

    expect(
      catalogPaletteStatus(
        { status: 'ready', artists: [{}], albums: [{}, {}], tracks: [{}, {}, {}] },
        'daft'
      )
    ).toBe('6 catalog results for “daft”.');
  });
});

describe('commandPaletteStatus', () => {
  const base = {
    open: true,
    query: 'daft',
    hasQuery: true,
    catalogShown: false,
    catalogStatus: '',
    loading: false,
    hasResults: false,
    offersCatalog: false
  };

  it('stays empty when the palette is closed or the query is cleared', () => {
    expect(commandPaletteStatus({ ...base, open: false, loading: true })).toBe('');
    expect(commandPaletteStatus({ ...base, hasQuery: false, query: '', loading: true })).toBe('');
  });

  it('announces library loading while a query is active', () => {
    expect(commandPaletteStatus({ ...base, loading: true })).toBe('Loading library…');
  });

  it('announces empty results when nothing matches and catalog is not offered', () => {
    expect(commandPaletteStatus(base)).toBe('No results for “daft”.');
  });

  it('clears the status when results return or the catalog search action is offered', () => {
    expect(commandPaletteStatus({ ...base, hasResults: true })).toBe('');
    expect(commandPaletteStatus({ ...base, offersCatalog: true })).toBe('');
  });

  it('forwards catalog status updates while catalog results are shown', () => {
    expect(
      commandPaletteStatus({
        ...base,
        catalogShown: true,
        catalogStatus: 'Search is unavailable right now.',
        loading: true
      })
    ).toBe('Search is unavailable right now.');
  });

  it('announces library load errors instead of empty results', () => {
    expect(
      commandPaletteStatus({
        ...base,
        libraryError: 'Couldn’t load your library.'
      })
    ).toBe('Couldn’t load your library.');

    expect(
      commandPaletteStatus({
        ...base,
        hasResults: true,
        offersCatalog: true,
        libraryError: 'Couldn’t load your playlists.'
      })
    ).toBe('Couldn’t load your playlists.');
  });

  it('prefers catalog status and loading over library load errors', () => {
    expect(
      commandPaletteStatus({
        ...base,
        catalogShown: true,
        catalogStatus: 'Searching catalog for “daft”…',
        libraryError: 'Couldn’t load your library.'
      })
    ).toBe('Searching catalog for “daft”…');

    expect(
      commandPaletteStatus({
        ...base,
        loading: true,
        libraryError: 'Couldn’t load your library.'
      })
    ).toBe('Loading library…');
  });

  it('stays empty when closed or query is cleared even with a library error', () => {
    expect(
      commandPaletteStatus({
        ...base,
        open: false,
        libraryError: 'Couldn’t load your library.'
      })
    ).toBe('');

    expect(
      commandPaletteStatus({
        ...base,
        hasQuery: false,
        query: '',
        libraryError: 'Couldn’t load your library.'
      })
    ).toBe('');
  });
});
