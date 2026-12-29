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
    view = 'all',
    artistPageHasCatalog = false
  }: {
    songs?: ApiSong[];
    albums?: Partial<AlbumSummary>[];
    artists?: PaletteArtistSummary[];
    catalog?: Partial<CatalogSearchResult> | null;
    view?: SearchView;
    artistPageHasCatalog?: boolean;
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
  const { top, list } = mergeSearchResults({
    library,
    catalog: catalog && { artists: [], albums: [], tracks: [], ...catalog },
    owned: buildOwnedIndex(songs),
    terms,
    view,
    artistPageHasCatalog
  });
  return { top: top?.key, list: list.map((h) => h.key) };
}

describe('unified search', () => {
  it('finds a song only the catalog has', () => {
    const found = search('ebgditb', {
      songs: [song(1, 'Something else', 'Nobody')],
      catalog: { tracks: [track('9', 'EBGDITB', 'BabyChiefDoit'), track('8', 'Egdirb', 'X')] }
    });
    expect(found).toEqual({ top: 'catalog-song-9', list: ['catalog-song-8'] });
  });

  it('shows a song that is in both places once, as the library’s', () => {
    const found = search('one dance', {
      songs: [song(1, 'One Dance', 'Drake')],
      catalog: { tracks: [track('9', 'One Dance', 'Drake')] }
    });
    expect(found).toEqual({ top: 'library-song-1', list: [] });
  });

  it('lists an owned song the catalog found through a typo', () => {
    const found = search('one dnace', {
      songs: [song(1, 'One Dance', 'Drake')],
      catalog: { tracks: [track('9', 'One Dance', 'Drake')] }
    });
    expect(found.top).toBe('library-song-1');
    expect(found.list).toEqual([]);
  });

  it('keeps the library’s best match on top when the catalog has nothing exact', () => {
    const library = { songs: [song(1, 'Happy Together', 'The Turtles')] };
    expect(search('happy', library).top).toBe('library-song-1');
    expect(
      search('happy', { ...library, catalog: { tracks: [track('9', 'Happy Xmas', 'Lennon')] } }).top
    ).toBe('library-song-1');
    expect(
      search('happy', { ...library, catalog: { tracks: [track('9', 'Happy', 'Pharrell')] } })
    ).toEqual({ top: 'catalog-song-9', list: ['library-song-1'] });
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

  it('lists catalog artists after the songs unless the best song is theirs', () => {
    const found = search('dance', {
      catalog: {
        artists: [catalogArtist('5', 'Editbyjuck'), catalogArtist('6', 'Dance Crew')],
        tracks: [track('9', 'Dance', 'A'), track('8', 'Dance Again', 'B')]
      }
    });
    expect(found.top).toBe('catalog-song-9');
    expect(found.list).toEqual(['catalog-song-8', 'catalog-artist-6', 'catalog-artist-5']);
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
      list: ['catalog-song-9']
    });
    expect(search('drake', library).top).toBe('library-artist-Drake');
  });

  const albumHit = (deezerId: string, title: string, artist: string, trackCount = 12) =>
    ({ deezerId, title, artist, trackCount }) as unknown as CatalogSearchResult['albums'][number];

  it('puts the song before the records that imitate it', () => {
    const catalog = {
      albums: [albumHit('1', 'HUMBLE. (Karaoke Version)', 'Kendrick Lamar Tribute')],
      tracks: [
        track('2', 'Humble (Made Famous by Kendrick Lamar)', 'The Hits'),
        track('3', 'HUMBLE.', 'Kendrick Lamar')
      ]
    };
    expect(search('kendrick lamar humble', { catalog })).toEqual({
      top: 'catalog-song-3',
      list: ['catalog-song-2', 'catalog-album-1']
    });
    // Unless they are what was asked for.
    expect(search('humble karaoke', { catalog }).top).toBe('catalog-album-1');
  });

  it('lists a catalog song of that name before a library song that only mentions it', () => {
    const found = search('happy', {
      songs: [song(1, 'Happy', 'Mine'), song(2, 'Unhappy', 'Mine'), song(3, 'So Happy', 'Mine')],
      catalog: { tracks: [track('9', 'Happy', 'Pharrell'), track('8', 'Happy Xmas', 'Lennon')] }
    });
    expect(found).toEqual({
      top: 'library-song-1',
      list: ['catalog-song-9', 'library-song-3', 'catalog-song-8', 'library-song-2']
    });
  });

  it('lets a few songs of one name go first, not all of them', () => {
    const same = ['1', '2', '3', '4', '5'].map((id) => track(id, 'Happy', `Singer ${id}`));
    const found = search('happy', {
      songs: [song(1, 'So Happy', 'Mine')],
      catalog: { tracks: same }
    });
    expect(found.list).toEqual([
      'catalog-song-2',
      'catalog-song-3',
      'library-song-1',
      'catalog-song-4',
      'catalog-song-5'
    ]);
  });

  it('keeps an artist’s known songs first when the query is their name', () => {
    const found = search('drake', {
      catalog: {
        artists: [catalogArtist('5', 'Drake')],
        tracks: [track('9', 'One Dance', 'Drake'), track('8', 'Drake', 'Someone')]
      }
    });
    expect(found).toEqual({
      top: 'catalog-artist-5',
      list: ['catalog-song-9', 'catalog-song-8']
    });
  });

  it('lists a recording once, however many releases it is on', () => {
    const clean = track('1', 'HUMBLE.', 'Kendrick Lamar');
    const found = search('humble', {
      catalog: {
        tracks: [
          { ...clean, explicit: true },
          clean,
          { ...clean, deezerId: '2', explicit: true }
        ].map((t, i) => ({ ...t, deezerId: String(i) }))
      }
    });
    expect(found).toEqual({ top: 'catalog-song-0', list: ['catalog-song-1'] });
  });

  it('finds owned songs by their album before strangers’ songs of that name run on', () => {
    const own = { ...song(1, 'The Sea', 'Morcheeba'), album: 'Big Calm' } as ApiSong;
    const same = ['1', '2', '3', '4'].map((id) => track(id, 'Big Calm', `Singer ${id}`));
    expect(search('big calm', { songs: [own], catalog: { tracks: same } }).list).toEqual([
      'catalog-song-2',
      'catalog-song-3',
      'library-song-1',
      'catalog-song-4'
    ]);
  });

  it('lists an album once: the library’s when whole, the catalog’s when in part', () => {
    const inLibrary = (trackCount: number) => ({
      albums: [{ key: 'a', title: 'Moon Safari', artist: 'Air', trackCount }],
      catalog: { albums: [albumHit('7', 'Moon Safari', 'Air', 10)] }
    });
    expect(search('moon safari', inLibrary(10))).toEqual({ top: 'library-album-a', list: [] });
    expect(search('moon safari', inLibrary(3))).toEqual({ top: 'catalog-album-7', list: [] });
  });

  it('lists an artist once when their library page shows the catalog too', () => {
    const both = {
      artists: [{ key: 'Air', label: 'Air', trackCount: 2 }],
      catalog: { artists: [catalogArtist('5', 'Air')] }
    };
    expect(search('air', { ...both, artistPageHasCatalog: true }).list).toEqual([]);
    expect(search('air', both).list).toEqual(['catalog-artist-5']);
  });

  it('reads an unknown view as All', () => {
    expect(parseSearchView('albums')).toBe('albums');
    expect(parseSearchView('nonsense')).toBe('all');
    expect(parseSearchView(null)).toBe('all');
  });
});
