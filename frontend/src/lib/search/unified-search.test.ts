import { describe, expect, it } from 'vitest';
import type {
  AlbumSummary,
  ApiSong,
  CatalogSearchResult,
  CatalogTrack,
  PaletteArtistSummary
} from '#lib/api-client.ts';
import { buildOwnedIndex } from '#lib/catalog-match.ts';
import { albumSearchFields, trackSearchFields } from '#lib/components/command-palette-search.ts';
import { indexForSearch, searchTerms } from './match';
import {
  mergeSearchResults,
  parseSearchView,
  searchLibrary,
  type SearchView
} from './unified-search';

const song = (id: number, title: string, artist: string) =>
  ({ id, title, artist, album: null, fileName: `${title}.flac` }) as unknown as ApiSong;
const track = (deezerId: string, title: string, artist: string) =>
  ({ deezerId, title, artist, album: null }) as unknown as CatalogTrack;
const catalogArtist = (deezerId: string, name: string) => ({
  deezerId,
  name,
  pictureUrl: null,
  fans: 1,
  albumCount: 1
});

function search(
  query: string,
  {
    songs = [],
    albums = [],
    artists = [],
    catalog = null,
    view = 'all'
  }: {
    songs?: ApiSong[];
    albums?: Partial<AlbumSummary>[];
    artists?: PaletteArtistSummary[];
    catalog?: Partial<CatalogSearchResult> | null;
    view?: SearchView;
  }
) {
  const terms = searchTerms(query);
  const library = searchLibrary(
    {
      songs: indexForSearch(songs, trackSearchFields),
      albums: indexForSearch(albums as AlbumSummary[], albumSearchFields),
      artists: indexForSearch(artists, (a) => [a.label]),
      playlists: []
    },
    terms,
    view
  );
  const {
    top,
    library: rest,
    catalog: beyond
  } = mergeSearchResults({
    library,
    catalog: catalog && { artists: [], albums: [], tracks: [], ...catalog },
    owned: buildOwnedIndex(songs),
    terms,
    view
  });
  return { top: top?.key, library: rest.map((h) => h.key), catalog: beyond.map((h) => h.key) };
}

describe('unified search', () => {
  it('finds a song only the catalog has', () => {
    const found = search('ebgditb', {
      songs: [song(1, 'Something else', 'Nobody')],
      catalog: { tracks: [track('9', 'EBGDITB', 'BabyChiefDoit'), track('8', 'Egdirb', 'X')] }
    });
    expect(found).toEqual({ top: 'catalog-song-9', library: [], catalog: ['catalog-song-8'] });
  });

  it('shows a song that is in both places once, as the library’s', () => {
    const found = search('one dance', {
      songs: [song(1, 'One Dance', 'Drake')],
      catalog: { tracks: [track('9', 'One Dance', 'Drake')] }
    });
    expect(found).toEqual({ top: 'library-song-1', library: [], catalog: [] });
  });

  it('lists an owned song the catalog found through a typo', () => {
    const found = search('one dnace', {
      songs: [song(1, 'One Dance', 'Drake')],
      catalog: { tracks: [track('9', 'One Dance', 'Drake')] }
    });
    expect(found.top).toBe('library-song-1');
    expect(found.catalog).toEqual([]);
  });

  it('keeps the library’s best match on top when the catalog has nothing exact', () => {
    const library = { songs: [song(1, 'Happy Together', 'The Turtles')] };
    expect(search('happy', library).top).toBe('library-song-1');
    expect(
      search('happy', { ...library, catalog: { tracks: [track('9', 'Happy Xmas', 'Lennon')] } }).top
    ).toBe('library-song-1');
    expect(
      search('happy', { ...library, catalog: { tracks: [track('9', 'Happy', 'Pharrell')] } })
    ).toEqual({ top: 'catalog-song-9', library: ['library-song-1'], catalog: [] });
  });

  it('puts a catalog artist first only when the best song is theirs', () => {
    const drake = { artists: [catalogArtist('5', 'Drake')] };
    expect(
      search('drake', { catalog: { ...drake, tracks: [track('9', 'One Dance', 'Drake')] } }).top
    ).toBe('catalog-artist-5');
    expect(
      search('drake', { catalog: { ...drake, tracks: [track('9', 'Drake', 'Someone')] } }).top
    ).toBe('catalog-song-9');
  });

  it('lists catalog artists the query does not name after the songs', () => {
    const found = search('dance', {
      catalog: {
        artists: [catalogArtist('5', 'Editbyjuck'), catalogArtist('6', 'Dance Crew')],
        tracks: [track('9', 'Dance', 'A'), track('8', 'Dance Again', 'B')]
      }
    });
    expect(found.top).toBe('catalog-song-9');
    expect(found.catalog).toEqual(['catalog-artist-6', 'catalog-song-8', 'catalog-artist-5']);
  });

  it('takes a title and its artist, in any order, as the song’s name', () => {
    const found = search('juice wrld lucid dreams', {
      catalog: {
        tracks: [
          track('1', 'Lucid Dreams (Remix)', 'Juice Wrld'),
          track('2', 'Lucid Dreams', 'Juice Wrld')
        ]
      }
    });
    expect(found.top).toBe('catalog-song-2');
  });

  it('shows one kind in a view of that kind', () => {
    const library = {
      songs: [song(1, 'Drake', 'Someone')],
      albums: [{ key: 'a', title: 'Drake', artist: 'Someone' }],
      artists: [{ key: 'Drake', label: 'Drake', trackCount: 2 }],
      catalog: {
        tracks: [track('9', 'One Dance', 'Drake')],
        artists: [catalogArtist('5', 'Drake')]
      }
    };
    expect(search('drake', { ...library, view: 'songs' })).toEqual({
      top: 'library-song-1',
      library: [],
      catalog: ['catalog-song-9']
    });
    expect(search('drake', library).top).toBe('library-artist-Drake');
  });

  it('reads an unknown view as All', () => {
    expect(parseSearchView('albums')).toBe('albums');
    expect(parseSearchView('nonsense')).toBe('all');
    expect(parseSearchView(null)).toBe('all');
  });
});
