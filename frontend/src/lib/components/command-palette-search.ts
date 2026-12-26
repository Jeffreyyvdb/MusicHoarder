import {
  accumulatePaletteArtistSummaries,
  finalizePaletteArtistSummaries,
  type AlbumSummary,
  type ApiSong,
  type LibraryPlaylist,
  type PaletteArtistSummary
} from '#lib/api-client.ts';
import { sourceLabel } from '#lib/playlists.ts';
import {
  normalizeFields,
  scheduleIdle,
  searchEntryFor,
  WARM_SLICE,
  type SearchEntry
} from '#lib/search/match.ts';

export type FoldedArtistLabel = {
  fields: string[];
  haystack: string;
};

/** String-keyed cache of folded artist labels so unchanged names survive `builtSongs` refreshes. */
export type ArtistSearchCache = Map<string, FoldedArtistLabel>;

type PartialArtistBuild = {
  map: Map<string, PaletteArtistSummary>;
  nextIndex: number;
};

export interface PaletteSearchCaches {
  tracks: WeakMap<ApiSong, SearchEntry<ApiSong>>;
  albums: WeakMap<AlbumSummary, SearchEntry<AlbumSummary>>;
  artists: ArtistSearchCache;
  playlists: WeakMap<LibraryPlaylist, SearchEntry<LibraryPlaylist>>;
  artistSummaries: WeakMap<readonly ApiSong[], PaletteArtistSummary[]>;
  partialArtistBuilds: WeakMap<readonly ApiSong[], PartialArtistBuild>;
}

/**
 * The one set of caches, shared by the palette and the Search page: per-row entries for playlists,
 * tracks and albums (object-identity WeakMaps), plus string-keyed labels for artists, so unchanged
 * names survive `builtSongs` refreshes without repeating Unicode normalization.
 */
export const paletteSearchCaches: PaletteSearchCaches = createPaletteSearchCaches();

export type IdleScheduler = (fn: () => void) => () => void;

export const trackSearchFields = (s: ApiSong) => [
  s.title ?? s.fileName,
  s.artist ?? s.albumArtist ?? '',
  s.album ?? ''
];
export const albumSearchFields = (a: AlbumSummary) => [a.title, a.artist];
export const playlistSearchFields = (p: LibraryPlaylist) => [
  p.name,
  p.source ? sourceLabel(p.source.type) : ''
];

export function createPaletteSearchCaches(): PaletteSearchCaches {
  return {
    tracks: new WeakMap<ApiSong, SearchEntry<ApiSong>>(),
    albums: new WeakMap<AlbumSummary, SearchEntry<AlbumSummary>>(),
    artists: new Map<string, FoldedArtistLabel>(),
    playlists: new WeakMap<LibraryPlaylist, SearchEntry<LibraryPlaylist>>(),
    artistSummaries: new WeakMap<readonly ApiSong[], PaletteArtistSummary[]>(),
    partialArtistBuilds: new WeakMap<readonly ApiSong[], PartialArtistBuild>()
  };
}

/**
 * Return cached lightweight artist summaries for `songs`, finishing any in-progress idle build or
 * building from scratch without album-set overhead if the user types before idle warming completes.
 */
export function getPaletteArtistSummaries(
  songs: readonly ApiSong[],
  caches: Pick<PaletteSearchCaches, 'artistSummaries' | 'partialArtistBuilds'>
): PaletteArtistSummary[] {
  const cached = caches.artistSummaries.get(songs);
  if (cached) return cached;

  const partial = caches.partialArtistBuilds.get(songs);
  const map = partial ? partial.map : new Map<string, PaletteArtistSummary>();
  const start = partial ? partial.nextIndex : 0;
  accumulatePaletteArtistSummaries(songs, map, start, songs.length);
  const summaries = finalizePaletteArtistSummaries(map);
  caches.artistSummaries.set(songs, summaries);
  if (partial) caches.partialArtistBuilds.delete(songs);
  return summaries;
}

/** Build or reuse the folded search fields for a single artist label. */
export function warmArtistSearchEntry(
  artist: PaletteArtistSummary,
  cache: ArtistSearchCache
): FoldedArtistLabel {
  const hit = cache.get(artist.label);
  if (hit !== undefined) return hit;
  const fields = normalizeFields(artist.label);
  const folded: FoldedArtistLabel = { fields, haystack: fields.join(' ') };
  cache.set(artist.label, folded);
  return folded;
}

/** Drop labels that are no longer present in `artists` so removed artists do not leak memory. */
export function pruneArtistSearchCache(
  cache: ArtistSearchCache,
  artists: readonly PaletteArtistSummary[]
): void {
  if (cache.size <= artists.length) return;
  const activeLabels = new Set<string>();
  for (const artist of artists) {
    activeLabels.add(artist.label);
  }
  for (const label of cache.keys()) {
    if (!activeLabels.has(label)) {
      cache.delete(label);
    }
  }
}

/**
 * Index lightweight artist summaries using the string-keyed normalized-label cache so unchanged
 * artist names skip Unicode normalization across `builtSongs` refreshes.
 */
export function indexPaletteArtists(
  artists: readonly PaletteArtistSummary[],
  cache: ArtistSearchCache
): SearchEntry<PaletteArtistSummary>[] {
  const index = artists.map((artist) => {
    const folded = warmArtistSearchEntry(artist, cache);
    return { value: artist, fields: folded.fields, haystack: folded.haystack };
  });
  pruneArtistSearchCache(cache, artists);
  return index;
}

/**
 * Pre-warm playlist, track, album, and artist search entries (plus lightweight artist summaries)
 * in 300-row idle slices while the palette is open so the first keystroke hits warm caches without
 * blocking dialog open.
 */
export function warmPaletteSearchCache(
  songs: readonly ApiSong[],
  albumList: readonly AlbumSummary[],
  playlistList: readonly LibraryPlaylist[],
  caches: PaletteSearchCaches,
  schedule: IdleScheduler = scheduleIdle
): () => void {
  let cancelled = false;
  let cancelPending: (() => void) | null = null;
  let playlistIdx = 0;
  let songIdx = 0;
  let albumIdx = 0;
  let artistIdx = 0;
  let artistList: PaletteArtistSummary[] | null =
    songs.length === 0 ? [] : (caches.artistSummaries.get(songs) ?? null);
  let prunedArtists = false;

  const step = () => {
    cancelPending = null;
    if (cancelled) return;
    let remaining = WARM_SLICE;

    while (remaining > 0 && playlistIdx < playlistList.length) {
      searchEntryFor(playlistList[playlistIdx++], playlistSearchFields, caches.playlists);
      remaining--;
    }

    const songBatchStart = songIdx;
    while (remaining > 0 && songIdx < songs.length) {
      searchEntryFor(songs[songIdx++], trackSearchFields, caches.tracks);
      remaining--;
    }

    const processedSongs = songIdx - songBatchStart;
    if (artistList === null && processedSongs > 0) {
      const cached = caches.artistSummaries.get(songs);
      if (cached) {
        artistList = cached;
      } else {
        let partial = caches.partialArtistBuilds.get(songs);
        if (!partial) {
          partial = { map: new Map(), nextIndex: 0 };
          caches.partialArtistBuilds.set(songs, partial);
        }
        const nextEnd = Math.min(partial.nextIndex + processedSongs, songs.length);
        if (nextEnd > partial.nextIndex) {
          accumulatePaletteArtistSummaries(songs, partial.map, partial.nextIndex, nextEnd);
          partial.nextIndex = nextEnd;
        }
        if (partial.nextIndex >= songs.length) {
          artistList = finalizePaletteArtistSummaries(partial.map);
          caches.artistSummaries.set(songs, artistList);
          caches.partialArtistBuilds.delete(songs);
        }
      }
    }

    while (remaining > 0 && albumIdx < albumList.length) {
      searchEntryFor(albumList[albumIdx++], albumSearchFields, caches.albums);
      remaining--;
    }

    if (artistList !== null) {
      while (remaining > 0 && artistIdx < artistList.length) {
        warmArtistSearchEntry(artistList[artistIdx++], caches.artists);
        remaining--;
      }
      if (artistIdx >= artistList.length && !prunedArtists) {
        pruneArtistSearchCache(caches.artists, artistList);
        prunedArtists = true;
      }
    }

    if (
      playlistIdx < playlistList.length ||
      songIdx < songs.length ||
      artistList === null ||
      albumIdx < albumList.length ||
      artistIdx < artistList.length
    ) {
      cancelPending = schedule(step);
    }
  };

  cancelPending = schedule(step);
  return () => {
    cancelled = true;
    cancelPending?.();
  };
}
