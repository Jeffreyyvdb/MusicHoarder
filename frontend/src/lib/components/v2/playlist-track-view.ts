import type { ApiSong } from '#lib/api-client.ts';
import type { PlaylistSortDir, PlaylistSortKey } from '#lib/playlist-sort-prefs.ts';
import { filterBySearch, searchTerms, type SearchEntry } from '#lib/search/match.ts';
import {
  artistOf,
  cachedAddedTime,
  cachedSearchFields,
  titleOf
} from '#lib/track-list-view.svelte.ts';

const textCollator = new Intl.Collator();

export type PlaylistTrackViewOptions = {
  query: string;
  sortKey: PlaylistSortKey;
  sortDir: PlaylistSortDir;
};

export type PlaylistTrackViewResult = {
  songs: ApiSong[];
  /** True when the user has typed any non-whitespace search query. */
  isFiltered: boolean;
  /** True when Custom order is active. */
  isCustomOrder: boolean;
  /** Reordering (drag, keyboard, Added here divider) is only valid in unfiltered Custom order. */
  canReorder: boolean;
};

/**
 * Filters `songs` across title, artist, and album using the shared multi-term, diacritic-insensitive
 * matcher and the shared `WeakMap` folded-field cache warmed by `warmSearchCache`.
 */
export function filterPlaylistSongs(songs: readonly ApiSong[], query: string): ApiSong[] {
  const terms = searchTerms(query);
  if (terms.length === 0) return [...songs];
  const index: SearchEntry<ApiSong>[] = songs.map((song) => {
    const fields = cachedSearchFields(song);
    return { value: song, fields, haystack: fields.join(' ') };
  });
  return filterBySearch(index, terms);
}

/**
 * Sorts `songs` by `sortKey` and `sortDir`. `'custom'` preserves the input order unchanged.
 * Uses a Schwartzian transform and a hoisted `Intl.Collator` so sorting thousands of rows stays
 * fast and stable on ties.
 */
export function sortPlaylistSongs(
  songs: readonly ApiSong[],
  sortKey: PlaylistSortKey,
  sortDir: PlaylistSortDir
): ApiSong[] {
  if (sortKey === 'custom' || songs.length <= 1) return [...songs];
  const asc = sortDir === 'asc';
  const pick = (s: ApiSong): string | number => {
    switch (sortKey) {
      case 'title':
        return titleOf(s).toLowerCase();
      case 'artist':
        return artistOf(s).toLowerCase();
      case 'album':
        return (s.album ?? '').toLowerCase();
      case 'added':
        return cachedAddedTime(s);
      case 'dur':
        return s.durationSeconds ?? 0;
    }
  };
  const keyed = songs.map((song) => ({ song, key: pick(song) }));
  keyed.sort(({ key: av }, { key: bv }) => {
    if (typeof av === 'string' && typeof bv === 'string') {
      const cmp = textCollator.compare(av, bv);
      return asc ? cmp : -cmp;
    }
    return asc ? (av as number) - (bv as number) : (bv as number) - (av as number);
  });
  return keyed.map((entry) => entry.song);
}

/** Filters and sorts a resolved playlist track list before 150-row pagination slicing. */
export function applyPlaylistTrackView(
  songs: readonly ApiSong[],
  options: PlaylistTrackViewOptions
): PlaylistTrackViewResult {
  const isFiltered = options.query.trim().length > 0;
  const isCustomOrder = options.sortKey === 'custom';
  const filtered = filterPlaylistSongs(songs, options.query);
  const sorted = sortPlaylistSongs(filtered, options.sortKey, options.sortDir);
  return {
    songs: sorted,
    isFiltered,
    isCustomOrder,
    canReorder: !isFiltered && isCustomOrder
  };
}
