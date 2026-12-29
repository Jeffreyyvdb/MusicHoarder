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
  | {
      from: 'catalog';
      kind: 'album';
      key: string;
      album: CatalogAlbumHit;
      /** How many of its songs the library has, when it has the album in part. */
      have?: number;
    }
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

/** The catalog's results: an artist goes before the songs only when the best song is theirs. */
function catalogHits(result: CatalogSearchResult): CatalogHit[] {
  const singer = normalizeForSearch(result.tracks.at(0)?.artist ?? '');
  const artists = result.artists.map((artist): CatalogHit => ({
    from: 'catalog',
    kind: 'artist',
    key: `catalog-artist-${artist.deezerId}`,
    artist
  }));
  const sings = (hit: CatalogHit) => normalizeForSearch(hitName(hit).name) === singer;
  return [
    ...artists.filter(sings),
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
    })),
    ...artists.filter((hit) => !sings(hit))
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

/** Records that sell a well-known song's name under somebody else's: not what a search is after. */
const IMITATION =
  /\b(karaoke|tribute|made famous by|made popular by|originally performed|in the style of)\b/;

function isImitation(hit: SearchHit, terms: readonly string[]): boolean {
  const { name, by } = hitName(hit);
  const found = IMITATION.exec(normalizeForSearch(`${name} ${by}`));
  return found !== null && !found[1].split(' ').some((word) => terms.includes(word));
}

/**
 * How well a result answers the query. Three steps only: within one the library goes first and the
 * catalog keeps its own order, which knows how popular a song is.
 */
function relevance(hit: SearchHit, terms: readonly string[]): number {
  if (isImitation(hit, terms)) return 0;
  // Every common word is also the name of an artist nobody was looking for.
  if (hit.kind !== 'artist' && isExact(hit, terms)) return 3;
  const { name, by } = hitName(hit);
  const album = hit.kind !== 'song' ? '' : (hit.from === 'library' ? hit.song : hit.track).album;
  const words = normalizeForSearch(`${name} ${by} ${album ?? ''}`).split(' ');
  if (terms.every((term) => words.some((word) => word.startsWith(term)))) return 2;
  // The catalog always offers some artists and albums, however far from the query; a song it offers
  // is one it saw through a typo.
  return hit.kind === 'song' || hit.from === 'library' ? 1 : 0;
}

/** Many songs share a short name. Past the best known few they give way to the other matches. */
const MAX_SAME_NAME = 3;

/** Best first. With `namesArtist` the query is an artist's name, so a song called that is no better. */
function rank(
  hits: readonly SearchHit[],
  terms: readonly string[],
  namesArtist: boolean
): SearchHit[] {
  let sameName = 0;
  return hits
    .map((hit) => {
      const score = relevance(hit, terms);
      const crowded = score === 3 && hit.from === 'catalog' && ++sameName > MAX_SAME_NAME;
      return { hit, score: crowded || namesArtist ? Math.min(score, 2) : score };
    })
    .sort((a, b) => b.score - a.score)
    .map(({ hit }) => hit);
}

/** The first song of a ranked list, unless the query fits something else better. */
function bestOf(ranked: readonly SearchHit[], terms: readonly string[]): SearchHit | null {
  const song = ranked.find((hit) => hit.kind === 'song');
  const first = ranked.at(0) ?? null;
  return song && first && relevance(song, terms) >= Math.min(relevance(first, terms), 2)
    ? song
    : first;
}

const nameKey = (title: string, artist: string) =>
  `${normalizeForSearch(title)}\u0000${normalizeForSearch(artist)}`;

export type SearchResults = {
  top: SearchHit | null;
  /** Everything else, best first, whichever source it is from. */
  list: SearchHit[];
};

/**
 * Both sources as one list, best first, with the top result apart. `catalog` is null until it
 * answers; the library's best match is the top result straight away and gives way only to a catalog
 * result the query names exactly, so the page does not reshuffle under a finger when the catalog
 * arrives.
 *
 * What is there twice is listed once. A song is the library's, also when the library search missed it (a
 * typo the catalog saw through). An album the library has in part is the catalog's, whose page plays
 * the whole of it. An artist is the library's when `artistPageHasCatalog`: that page then shows
 * their other releases too.
 */
export function mergeSearchResults({
  library,
  catalog,
  owned,
  terms,
  view,
  artistPageHasCatalog = false,
  catalogSongs = MIXED_CATALOG_SONGS
}: {
  library: readonly LibraryHit[];
  catalog: CatalogSearchResult | null;
  owned: ReadonlyMap<string, ApiSong>;
  terms: readonly string[];
  view: SearchView;
  artistPageHasCatalog?: boolean;
  /** The most catalog songs the mixed view lists. */
  catalogSongs?: number;
}): SearchResults {
  const fromLibrary: SearchHit[] = [...library];
  const found: CatalogHit[] = [];
  const listed = new Set(library.map((hit) => hit.key));
  const albumAt = new Map<string, number>();
  const artists = new Set<string>();
  library.forEach((hit, index) => {
    if (hit.kind === 'album') albumAt.set(nameKey(hit.album.title, hit.album.artist), index);
    if (hit.kind === 'artist') artists.add(normalizeForSearch(hit.artist.label));
  });

  for (const hit of catalog ? catalogHits(catalog) : []) {
    if (view !== 'all' && VIEW_KIND[view] !== hit.kind) continue;
    if (hit.kind === 'song') {
      const song = ownedSong(owned, hit.track);
      if (!song) {
        // One recording is on many releases. The clean and the explicit version are two.
        const recording = `${nameKey(hit.track.title, hit.track.artist)}\u0000${hit.track.explicit}`;
        if (!listed.has(recording)) found.push(hit);
        listed.add(recording);
        continue;
      }
      const own = songHit(song);
      if (listed.has(own.key) || matchesTerms(normalizeFields(...trackSearchFields(song)), terms))
        continue;
      listed.add(own.key);
      fromLibrary.push(own);
    } else if (hit.kind === 'album') {
      const at = albumAt.get(nameKey(hit.album.title, hit.album.artist));
      const own = at === undefined ? undefined : fromLibrary[at];
      if (at === undefined || own?.kind !== 'album') found.push(hit);
      // A second edition of the same name finds the first in its place, and is left out.
      else if (own.from === 'library' && own.album.trackCount < hit.album.trackCount)
        fromLibrary[at] = { ...hit, have: own.album.trackCount };
    } else if (!artistPageHasCatalog || !artists.has(normalizeForSearch(hit.artist.name))) {
      found.push(hit);
    }
  }

  const genuine = found.filter((hit) => !isImitation(hit, terms));
  const best = fromLibrary.at(0);
  const top =
    best && isExact(best, terms)
      ? best
      : (exactCatalogHit(genuine, terms) ?? best ?? bestOf(rank(found, terms, false), terms));

  let songs = 0;
  const list = rank([...fromLibrary, ...found], terms, top?.kind === 'artist').filter(
    (hit) =>
      hit.key !== top?.key &&
      (view !== 'all' || hit.from === 'library' || hit.kind !== 'song' || ++songs <= catalogSongs)
  );
  return { top, list };
}
