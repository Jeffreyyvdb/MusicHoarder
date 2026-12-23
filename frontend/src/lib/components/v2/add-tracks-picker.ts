import type { ApiSong, PlaylistSongsResult } from '#lib/api-client.ts';
import { trackCountLabel } from '#lib/playlists.ts';
import { rankRowsBySearchWithCount, searchTerms, type SearchEntry } from '#lib/search/match.ts';
import { artistOf, titleOf } from '#lib/track-list-view.svelte.ts';

/** Matches `PlaylistsEndpoints.MaxSongsPerRequest` in `MusicHoarder.Api/Endpoints/PlaylistsEndpoints.cs`. */
export const MAX_PLAYLIST_ADD_SONGS = 1000;

/** Maximum rows rendered per page inside the picker sheet to keep large libraries responsive. */
export const ADD_TRACKS_PAGE_SIZE = 50;

export type LibrarySongSearchResult = {
  visible: ApiSong[];
  totalMatches: number;
  hasQuery: boolean;
};

export type LibrarySongMatchResult = {
  matches: readonly ApiSong[];
  totalMatches: number;
  hasQuery: boolean;
};

export type AddTracksToast = {
  kind: 'info' | 'success';
  title: string;
  description?: string;
};

/**
 * Module-scoped cache of folded search entries keyed by `ApiSong` identity so repeated sheet opens
 * and route remounts reuse normalized fields until `songsStore` replaces the row objects.
 */
const songSearchCache = new WeakMap<ApiSong, SearchEntry<ApiSong>>();

/**
 * Searchable fields for a library track, most significant field first so ranking prefers title
 * matches over artist and album.
 */
function songSearchFields(song: ApiSong): (string | null | undefined)[] {
  return [titleOf(song), artistOf(song), song.artist, song.album];
}

/**
 * Filter and rank library tracks for a search query without copying or normalizing when the query
 * has no searchable terms.
 *
 * When `query` has no terms, `matches` is `songs` itself so callers can paginate via `.slice()`
 * without allocating a full-library copy.
 */
export function matchLibrarySongs(
  songs: readonly ApiSong[],
  query: string,
  cache: WeakMap<ApiSong, SearchEntry<ApiSong>> = songSearchCache
): LibrarySongMatchResult {
  const terms = searchTerms(query);
  if (terms.length === 0) {
    return {
      matches: songs,
      totalMatches: songs.length,
      hasQuery: false
    };
  }

  const { items, totalMatches } = rankRowsBySearchWithCount(
    songs,
    terms,
    songSearchFields,
    Infinity,
    cache
  );
  return {
    matches: items,
    totalMatches,
    hasQuery: true
  };
}

/**
 * Filter, rank, and paginate library tracks for the picker sheet in a single pass.
 * When `query` has no searchable terms, slices `songs` directly without normalizing any rows.
 */
export function queryLibrarySongs(
  songs: readonly ApiSong[],
  query: string,
  limit: number,
  cache: WeakMap<ApiSong, SearchEntry<ApiSong>> = songSearchCache
): LibrarySongSearchResult {
  const cap = limit > 0 ? (Number.isFinite(limit) ? Math.floor(limit) : songs.length) : 0;
  const terms = searchTerms(query);
  if (terms.length === 0) {
    return {
      visible: cap === 0 ? [] : songs.slice(0, cap),
      totalMatches: songs.length,
      hasQuery: false
    };
  }

  const { items, totalMatches } = rankRowsBySearchWithCount(
    songs,
    terms,
    songSearchFields,
    cap,
    cache
  );
  return {
    visible: items,
    totalMatches,
    hasQuery: true
  };
}

/**
 * Toggle a song's selection state while keeping songs already in the playlist non-selectable and
 * enforcing `maxSelection` (deselecting is always allowed even at the cap).
 */
export function toggleTrackSelection(
  selected: ReadonlySet<number>,
  songId: number,
  existingIds: ReadonlySet<number>,
  maxSelection = MAX_PLAYLIST_ADD_SONGS
): Set<number> {
  if (existingIds.has(songId)) {
    return new Set(selected);
  }
  const next = new Set(selected);
  if (next.has(songId)) {
    next.delete(songId);
    return next;
  }
  if (next.size >= maxSelection) {
    return next;
  }
  next.add(songId);
  return next;
}

/** Format toast copy for a batch add response, matching `AddToPlaylistSheet.svelte`. */
export function formatAddTracksToast(result: PlaylistSongsResult): AddTracksToast {
  const target = result.playlist.name;
  if (result.added === 0) {
    return { kind: 'info', title: `Already in ${target}` };
  }
  if (result.alreadyPresent > 0) {
    return {
      kind: 'success',
      title: `Added ${result.added} to ${target}`,
      description: `${result.alreadyPresent} ${result.alreadyPresent === 1 ? 'was' : 'were'} already on it.`
    };
  }
  return {
    kind: 'success',
    title: `Added ${trackCountLabel(result.added)} to ${target}`
  };
}
