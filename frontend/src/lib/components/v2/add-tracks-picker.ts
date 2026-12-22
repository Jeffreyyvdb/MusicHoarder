import type { ApiSong, PlaylistSongsResult } from '#lib/api-client.ts';
import { trackCountLabel } from '#lib/playlists.ts';
import {
  filterBySearch,
  indexForSearch,
  rankBySearch,
  searchTerms,
  type SearchEntry
} from '#lib/search/match.ts';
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

export type AddTracksToast = {
  kind: 'info' | 'success';
  title: string;
  description?: string;
};

/**
 * Index playable library tracks for multi-term search across title, artist, and album.
 * Most significant field comes first so `rankBySearch` prefers title matches over artist/album.
 */
export function indexLibrarySongs(
  songs: readonly ApiSong[],
  cache?: WeakMap<ApiSong, SearchEntry<ApiSong>>
): SearchEntry<ApiSong>[] {
  return indexForSearch(
    songs,
    (song) => [titleOf(song), artistOf(song), song.artist, song.album],
    cache
  );
}

/**
 * Filter and paginate library tracks for the picker sheet.
 * When a query is active, ranks the top `limit` matches via `rankBySearch` while reporting the
 * full match count from `filterBySearch`.
 */
export function queryLibrarySongs(
  index: readonly SearchEntry<ApiSong>[],
  query: string,
  limit: number
): LibrarySongSearchResult {
  const cap = Math.max(0, Math.floor(limit));
  const terms = searchTerms(query);
  if (terms.length === 0) {
    const all = filterBySearch(index, terms);
    return {
      visible: all.slice(0, cap),
      totalMatches: all.length,
      hasQuery: false
    };
  }

  const matched = filterBySearch(index, terms);
  if (matched.length === 0) {
    return { visible: [], totalMatches: 0, hasQuery: true };
  }

  return {
    visible: rankBySearch(index, terms, Math.min(cap, matched.length)),
    totalMatches: matched.length,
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
