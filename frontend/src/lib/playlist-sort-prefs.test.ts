import { describe, expect, it } from 'vitest';
import {
  DEFAULT_PLAYLIST_SORT,
  defaultPlaylistSortDir,
  formatPlaylistSortAriaLabel,
  getPlaylistSort,
  isPlaylistSortDir,
  isPlaylistSortKey,
  MAX_REMEMBERED_PLAYLIST_SORTS,
  parsePlaylistSortPrefs,
  PLAYLIST_SORT_KEYS,
  PLAYLIST_SORT_LABELS,
  playlistSortPrefsKey,
  withPlaylistSort,
  type PlaylistSortPrefs
} from '#lib/playlist-sort-prefs.ts';

describe('playlist-sort-prefs', () => {
  it('exposes the six supported sort keys and sensible default directions', () => {
    expect(PLAYLIST_SORT_KEYS).toEqual(['custom', 'title', 'artist', 'album', 'added', 'dur']);
    expect(defaultPlaylistSortDir('custom')).toBe('asc');
    expect(defaultPlaylistSortDir('title')).toBe('asc');
    expect(defaultPlaylistSortDir('artist')).toBe('asc');
    expect(defaultPlaylistSortDir('album')).toBe('asc');
    expect(defaultPlaylistSortDir('added')).toBe('desc');
    expect(defaultPlaylistSortDir('dur')).toBe('desc');

    expect(isPlaylistSortKey('custom')).toBe(true);
    expect(isPlaylistSortKey('dur')).toBe(true);
    expect(isPlaylistSortKey('spotify')).toBe(false);
    expect(isPlaylistSortDir('asc')).toBe(true);
    expect(isPlaylistSortDir('desc')).toBe(true);
    expect(isPlaylistSortDir('up')).toBe(false);
  });

  it('formats accessible sort trigger labels starting with the visible sort label', () => {
    expect(formatPlaylistSortAriaLabel('custom', 'asc')).toBe('Custom order, Sort tracks');
    expect(formatPlaylistSortAriaLabel('custom', 'desc')).toBe('Custom order, Sort tracks');
    expect(formatPlaylistSortAriaLabel('title', 'asc')).toBe('Title, ascending, Sort tracks');
    expect(formatPlaylistSortAriaLabel('title', 'desc')).toBe('Title, descending, Sort tracks');
    expect(formatPlaylistSortAriaLabel('added', 'desc')).toBe(
      'Date added, descending, Sort tracks'
    );

    for (const key of PLAYLIST_SORT_KEYS) {
      expect(formatPlaylistSortAriaLabel(key, 'asc').startsWith(PLAYLIST_SORT_LABELS[key])).toBe(
        true
      );
      expect(formatPlaylistSortAriaLabel(key, 'desc').startsWith(PLAYLIST_SORT_LABELS[key])).toBe(
        true
      );
    }
  });

  it('scopes storage keys by user id', () => {
    expect(playlistSortPrefsKey('user-1')).toBe('mh:playlist-sort:user-1');
    expect(playlistSortPrefsKey('user-2')).toBe('mh:playlist-sort:user-2');
  });

  it('parses valid entries, drops malformed ones, and deduplicates keeping the latest', () => {
    expect(parsePlaylistSortPrefs(null)).toEqual([]);
    expect(parsePlaylistSortPrefs('')).toEqual([]);
    expect(parsePlaylistSortPrefs('not json')).toEqual([]);
    expect(parsePlaylistSortPrefs('{"id":1}')).toEqual([]);

    const raw = JSON.stringify([
      { id: 1, key: 'title', dir: 'asc' },
      { id: 2, key: 'custom', dir: 'asc' },
      { id: -3, key: 'artist', dir: 'desc' },
      { id: 4.5, key: 'artist', dir: 'asc' },
      { id: 5, key: 'unknown', dir: 'asc' },
      { id: 6, key: 'dur', dir: 'sideways' },
      { id: 1, key: 'dur', dir: 'desc' },
      { id: 7, key: 'added', dir: 'desc' }
    ]);

    expect(parsePlaylistSortPrefs(raw)).toEqual([
      { id: 1, key: 'dur', dir: 'desc' },
      { id: 7, key: 'added', dir: 'desc' }
    ]);
  });

  it('updates preferences immutably, removes entries on custom, and keeps reference on no-op', () => {
    let prefs: PlaylistSortPrefs = [];
    expect(getPlaylistSort(prefs, 10)).toEqual(DEFAULT_PLAYLIST_SORT);

    // Setting default custom on empty list is a no-op.
    expect(withPlaylistSort(prefs, 10, DEFAULT_PLAYLIST_SORT)).toBe(prefs);

    prefs = withPlaylistSort(prefs, 10, { key: 'artist', dir: 'asc' });
    expect(getPlaylistSort(prefs, 10)).toEqual({ key: 'artist', dir: 'asc' });

    // Identical write at the tail is a no-op.
    expect(withPlaylistSort(prefs, 10, { key: 'artist', dir: 'asc' })).toBe(prefs);

    prefs = withPlaylistSort(prefs, 20, { key: 'dur', dir: 'desc' });
    expect(prefs).toEqual([
      { id: 10, key: 'artist', dir: 'asc' },
      { id: 20, key: 'dur', dir: 'desc' }
    ]);

    // Updating an earlier playlist moves it to the most-recent tail.
    prefs = withPlaylistSort(prefs, 10, { key: 'title', dir: 'desc' });
    expect(prefs).toEqual([
      { id: 20, key: 'dur', dir: 'desc' },
      { id: 10, key: 'title', dir: 'desc' }
    ]);

    // Returning to custom deletes the stored entry.
    prefs = withPlaylistSort(prefs, 20, DEFAULT_PLAYLIST_SORT);
    expect(prefs).toEqual([{ id: 10, key: 'title', dir: 'desc' }]);
    expect(getPlaylistSort(prefs, 20)).toEqual(DEFAULT_PLAYLIST_SORT);
  });

  it('bounds remembered playlists to MAX_REMEMBERED_PLAYLIST_SORTS keeping most recent', () => {
    let prefs: PlaylistSortPrefs = [];
    for (let id = 1; id <= MAX_REMEMBERED_PLAYLIST_SORTS + 25; id++) {
      prefs = withPlaylistSort(prefs, id, { key: 'title', dir: 'asc' });
    }
    expect(prefs).toHaveLength(MAX_REMEMBERED_PLAYLIST_SORTS);
    expect(prefs[0]?.id).toBe(26);
    expect(prefs.at(-1)?.id).toBe(MAX_REMEMBERED_PLAYLIST_SORTS + 25);

    const parsed = parsePlaylistSortPrefs(JSON.stringify(prefs));
    expect(parsed).toEqual(prefs);
  });
});
