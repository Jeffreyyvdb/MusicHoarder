import type {
  AlbumSummary,
  ApiSong,
  CatalogAlbumHit,
  CatalogArtistHit,
  CatalogSearchResult,
  CatalogTrack,
  LibraryPlaylist,
  PaletteArtistSummary
} from '#lib/api-client.ts';
import { ownedSong } from '#lib/catalog-match.ts';
import {
  albumSearchFields,
  playlistSearchFields,
  trackSearchFields
} from '#lib/components/command-palette-search.ts';
import {
  matchesTerms,
  normalizeFields,
  normalizeForSearch,
  rankBySearch,
  scoreFields,
  searchTerms,
  type SearchEntry
} from '#lib/search/match.ts';

// The Search page's one list of results over two sources: the library, matched here, and the
// catalog, matched by the server. Pure, so what wins the top card is testable.

export const SEARCH_VIEWS = ['all', 'songs', 'albums', 'artists', 'playlists'] as const;
export type SearchView = (typeof SEARCH_VIEWS)[number];

export function parseSearchView(value: string | null): SearchView {
  return SEARCH_VIEWS.find((view) => view === value) ?? 'all';
}

export type LibraryHit =
  | { from: 'library'; kind: 'song'; key: string; song: ApiSong }
  | { from: 'library'; kind: 'album'; key: string; album: AlbumSummary }
  | { from: 'library'; kind: 'artist'; key: string; artist: PaletteArtistSummary }
  | { from: 'library'; kind: 'playlist'; key: string; playlist: LibraryPlaylist };

export type CatalogHit =
  | { from: 'catalog'; kind: 'song'; key: string; track: CatalogTrack }
  | { from: 'catalog'; kind: 'album'; key: string; album: CatalogAlbumHit }
  | { from: 'catalog'; kind: 'artist'; key: string; artist: CatalogArtistHit };

export type SearchHit = LibraryHit | CatalogHit;
type HitKind = SearchHit['kind'];

export type LibraryIndexes = {
  songs: readonly SearchEntry<ApiSong>[];
  albums: readonly SearchEntry<AlbumSummary>[];
  artists: readonly SearchEntry<PaletteArtistSummary>[];
  playlists: readonly SearchEntry<LibraryPlaylist>[];
};

/** How many of a kind the mixed view shows, so one kind cannot crowd out the others. */
const MIXED_LIMIT: Record<HitKind, number> = { song: 6, album: 3, artist: 2, playlist: 2 };
/** The catalog answers with up to 25 songs, which would push its albums out of sight. */
const MIXED_CATALOG_SONGS = 10;
/** How many a view of a single kind shows. */
export const VIEW_LIMIT = 50;

const VIEW_KIND: Record<Exclude<SearchView, 'all'>, HitKind> = {
  songs: 'song',
  albums: 'album',
  artists: 'artist',
  playlists: 'playlist'
};

/** Between equally good matches: "drake" means the artist before a song of that name. */
const KIND_ORDER: Record<HitKind, number> = { artist: 0, song: 1, album: 2, playlist: 3 };

function limitFor(kind: HitKind, view: SearchView): number {
  if (view === 'all') return MIXED_LIMIT[kind];
  return VIEW_KIND[view] === kind ? VIEW_LIMIT : 0;
}

export const hitKeys = {
  song: (song: Pick<ApiSong, 'id'>) => `library-song-${song.id}`,
  track: (track: Pick<CatalogTrack, 'deezerId'>) => `catalog-song-${track.deezerId}`
};

function songHit(song: ApiSong): LibraryHit {
  return { from: 'library', kind: 'song', key: hitKeys.song(song), song };
}

/** The library's best matches, best first across kinds. */
export function searchLibrary(
  indexes: LibraryIndexes,
  terms: readonly string[],
  view: SearchView
): LibraryHit[] {
  if (terms.length === 0) return [];
  const hits: { hit: LibraryHit; score: number }[] = [];
  const collect = <T>(
    kind: HitKind,
    index: readonly SearchEntry<T>[],
    fieldsOf: (value: T) => string[],
    toHit: (value: T) => LibraryHit
  ) => {
    for (const value of rankBySearch(index, terms, limitFor(kind, view))) {
      hits.push({
        hit: toHit(value),
        score: scoreFields(normalizeFields(...fieldsOf(value)), terms)
      });
    }
  };
  collect('song', indexes.songs, trackSearchFields, songHit);
  collect('album', indexes.albums, albumSearchFields, (album) => ({
    from: 'library',
    kind: 'album',
    key: `library-album-${album.key}`,
    album
  }));
  collect(
    'artist',
    indexes.artists,
    (artist) => [artist.label],
    (artist) => ({ from: 'library', kind: 'artist', key: `library-artist-${artist.key}`, artist })
  );
  collect('playlist', indexes.playlists, playlistSearchFields, (playlist) => ({
    from: 'library',
    kind: 'playlist',
    key: `library-playlist-${playlist.id}`,
    playlist
  }));
  return hits
    .sort((a, b) => b.score - a.score || KIND_ORDER[a.hit.kind] - KIND_ORDER[b.hit.kind])
    .map(({ hit }) => hit);
}

/** What a hit is called, and by whom. */
export function hitName(hit: SearchHit): { name: string; by: string } {
  switch (hit.kind) {
    case 'song':
      return hit.from === 'library'
        ? {
            name: hit.song.title ?? hit.song.fileName,
            by: hit.song.artist ?? hit.song.albumArtist ?? ''
          }
        : { name: hit.track.title, by: hit.track.artist };
    case 'album':
      return { name: hit.album.title, by: hit.album.artist };
    case 'artist':
      return { name: hit.from === 'library' ? hit.artist.label : hit.artist.name, by: '' };
    case 'playlist':
      return { name: hit.playlist.name, by: '' };
  }
}

/** The query is this result's whole name, or its name and artist in any order. */
function isExact(hit: SearchHit, terms: readonly string[]): boolean {
  const { name, by } = hitName(hit);
  const wanted = terms.toSorted().join(' ');
  return (
    normalizeForSearch(name) === terms.join(' ') ||
    searchTerms(`${name} ${by}`).toSorted().join(' ') === wanted
  );
}

function catalogHits(result: CatalogSearchResult): CatalogHit[] {
  return [
    ...result.artists.map((artist): CatalogHit => ({
      from: 'catalog',
      kind: 'artist',
      key: `catalog-artist-${artist.deezerId}`,
      artist
    })),
    ...result.tracks.map((track): CatalogHit => ({
      from: 'catalog',
      kind: 'song',
      key: hitKeys.track(track),
      track
    })),
    ...result.albums.map((album): CatalogHit => ({
      from: 'catalog',
      kind: 'album',
      key: `catalog-album-${album.deezerId}`,
      album
    }))
  ];
}

/**
 * The catalog result the query names. An artist of that name only counts first when the best song is
 * theirs too: every common word is also the name of some artist nobody was looking for.
 */
function exactCatalogHit(hits: readonly CatalogHit[], terms: readonly string[]): CatalogHit | null {
  const exact = hits.filter((hit) => isExact(hit, terms));
  const firstSong = hits.find((hit) => hit.kind === 'song');
  const artist = exact.find((hit) => hit.kind === 'artist');
  if (
    artist &&
    firstSong &&
    normalizeForSearch(hitName(firstSong).by) === normalizeForSearch(hitName(artist).name)
  )
    return artist;
  return exact.find((hit) => hit.kind !== 'artist') ?? artist ?? null;
}

/**
 * The catalog's results in the order the mixed view lists them. The catalog always offers some
 * artists and albums, however far from the query, so those that do not carry its words go last.
 */
function mixedCatalogOrder(hits: readonly CatalogHit[], terms: readonly string[]): CatalogHit[] {
  const songs = hits.filter((hit) => hit.kind === 'song').slice(0, MIXED_CATALOG_SONGS);
  const others = hits.filter((hit) => hit.kind !== 'song');
  const named = others.filter((hit) => {
    const { name, by } = hitName(hit);
    return matchesTerms(normalizeFields(name, by), terms);
  });
  return [
    ...named.filter((hit) => hit.kind === 'artist'),
    ...songs,
    ...named.filter((hit) => hit.kind === 'album'),
    ...others.filter((hit) => !named.includes(hit))
  ];
}

export type SearchResults = {
  top: SearchHit | null;
  library: LibraryHit[];
  catalog: CatalogHit[];
};

/**
 * Both sources as the page shows them: a top result, then what the library has, then what only the
 * catalog has. `catalog` is null until it answers; the library's best match is the top result
 * straight away and gives way only to a catalog result the query names exactly, so the page does not
 * reshuffle under a finger when the catalog arrives.
 *
 * A catalog song the library already holds is left out. When the library search missed it (a typo the
 * catalog saw through), the library's own copy is listed instead.
 */
export function mergeSearchResults({
  library,
  catalog,
  owned,
  terms,
  view
}: {
  library: readonly LibraryHit[];
  catalog: CatalogSearchResult | null;
  owned: ReadonlyMap<string, ApiSong>;
  terms: readonly string[];
  view: SearchView;
}): SearchResults {
  const libraryList = [...library];
  const catalogList: CatalogHit[] = [];
  const listed = new Set(library.map((hit) => hit.key));

  for (const hit of catalog ? catalogHits(catalog) : []) {
    if (view !== 'all' && VIEW_KIND[view] !== hit.kind) continue;
    const song = hit.kind === 'song' ? ownedSong(owned, hit.track) : undefined;
    if (!song) {
      catalogList.push(hit);
      continue;
    }
    const own = songHit(song);
    if (listed.has(own.key) || matchesTerms(normalizeFields(...trackSearchFields(song)), terms))
      continue;
    listed.add(own.key);
    libraryList.push(own);
  }

  const best = libraryList.at(0);
  const top =
    best && isExact(best, terms)
      ? best
      : (exactCatalogHit(catalogList, terms) ??
        best ??
        catalogList.find((hit) => hit.kind === 'song') ??
        catalogList.at(0) ??
        null);
  return {
    top,
    library: libraryList.filter((hit) => hit.key !== top?.key),
    catalog: (view === 'all' ? mixedCatalogOrder(catalogList, terms) : catalogList).filter(
      (hit) => hit.key !== top?.key
    )
  };
}
