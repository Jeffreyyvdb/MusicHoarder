/**
 * Per-playlist sort preference, stored per account in `localStorage` so each playlist remembers its
 * chosen sort on this device without affecting other accounts or changing the default Custom order.
 *
 * Pure (storage is passed in / parsed here), mirroring `#lib/shuffle-prefs.ts`.
 */

export type PlaylistSortKey = 'custom' | 'title' | 'artist' | 'album' | 'added' | 'dur';
export type NonCustomPlaylistSortKey = Exclude<PlaylistSortKey, 'custom'>;
export type PlaylistSortDir = 'asc' | 'desc';

export type PlaylistSortPref = {
  key: PlaylistSortKey;
  dir: PlaylistSortDir;
};

export type StoredPlaylistSortEntry = {
  id: number;
  key: NonCustomPlaylistSortKey;
  dir: PlaylistSortDir;
};

/** Ordered oldest-to-newest so the most recently updated playlists survive truncation. */
export type PlaylistSortPrefs = readonly StoredPlaylistSortEntry[];

export const PLAYLIST_SORT_KEYS: readonly PlaylistSortKey[] = [
  'custom',
  'title',
  'artist',
  'album',
  'added',
  'dur'
];

export const PLAYLIST_SORT_LABELS: Record<PlaylistSortKey, string> = {
  custom: 'Custom order',
  title: 'Title',
  artist: 'Artist',
  album: 'Album',
  added: 'Date added',
  dur: 'Duration'
};

/**
 * Accessible name for the playlist sort trigger button. Places the visible sort label at the start
 * per WCAG 2.2 SC 2.5.3 (Technique G208) and spells out direction for non-custom sorts so the
 * decorative arrow glyph can stay `aria-hidden="true"`.
 */
export function formatPlaylistSortAriaLabel(key: PlaylistSortKey, dir: PlaylistSortDir): string {
  const label = PLAYLIST_SORT_LABELS[key];
  if (key === 'custom') return `${label}, Sort tracks`;
  return `${label}, ${dir === 'asc' ? 'ascending' : 'descending'}, Sort tracks`;
}

const NON_CUSTOM_SORT_KEY_SET = new Set<string>(['title', 'artist', 'album', 'added', 'dur']);
const STRING_SORT_KEYS = new Set<PlaylistSortKey>(['title', 'artist', 'album']);

export const DEFAULT_PLAYLIST_SORT: PlaylistSortPref = { key: 'custom', dir: 'asc' };

export const MAX_REMEMBERED_PLAYLIST_SORTS = 500;
export const PLAYLIST_SORT_PREFS_KEY_PREFIX = 'mh:playlist-sort:';

export function playlistSortPrefsKey(userId: string): string {
  return PLAYLIST_SORT_PREFS_KEY_PREFIX + userId;
}

export function isPlaylistSortKey(value: unknown): value is PlaylistSortKey {
  return value === 'custom' || (typeof value === 'string' && NON_CUSTOM_SORT_KEY_SET.has(value));
}

export function isNonCustomPlaylistSortKey(value: unknown): value is NonCustomPlaylistSortKey {
  return typeof value === 'string' && NON_CUSTOM_SORT_KEY_SET.has(value);
}

export function isPlaylistSortDir(value: unknown): value is PlaylistSortDir {
  return value === 'asc' || value === 'desc';
}

/** Natural starting direction: A–Z for text keys, newest/longest first for date and duration. */
export function defaultPlaylistSortDir(key: PlaylistSortKey): PlaylistSortDir {
  if (key === 'custom') return 'asc';
  return STRING_SORT_KEYS.has(key) ? 'asc' : 'desc';
}

function isValidEntry(value: unknown): value is StoredPlaylistSortEntry {
  if (typeof value !== 'object' || value === null) return false;
  const candidate = value as Record<string, unknown>;
  return (
    typeof candidate.id === 'number' &&
    Number.isInteger(candidate.id) &&
    candidate.id >= 0 &&
    isNonCustomPlaylistSortKey(candidate.key) &&
    isPlaylistSortDir(candidate.dir)
  );
}

export function parsePlaylistSortPrefs(raw: string | null): PlaylistSortPrefs {
  if (!raw) return [];
  try {
    const parsed: unknown = JSON.parse(raw);
    if (!Array.isArray(parsed)) return [];
    // Deduplicate by playlist id, keeping the latest occurrence so recency order is preserved.
    const byId = new Map<number, StoredPlaylistSortEntry>();
    for (const item of parsed) {
      if (!isValidEntry(item)) continue;
      byId.delete(item.id);
      byId.set(item.id, { id: item.id, key: item.key, dir: item.dir });
    }
    return [...byId.values()].slice(-MAX_REMEMBERED_PLAYLIST_SORTS);
  } catch {
    return [];
  }
}

export function getPlaylistSort(prefs: PlaylistSortPrefs, playlistId: number): PlaylistSortPref {
  const entry = prefs.find((item) => item.id === playlistId);
  if (!entry) return DEFAULT_PLAYLIST_SORT;
  return { key: entry.key, dir: entry.dir };
}

/**
 * Returns `prefs` updated with `pref` for `playlistId`, or the same array reference when nothing
 * changes. Returning to `'custom'` removes the stored entry so defaults take zero space.
 */
export function withPlaylistSort(
  prefs: PlaylistSortPrefs,
  playlistId: number,
  pref: PlaylistSortPref
): PlaylistSortPrefs {
  if (!Number.isInteger(playlistId) || playlistId < 0) return prefs;
  if (pref.key === 'custom') {
    const hasEntry = prefs.some((item) => item.id === playlistId);
    return hasEntry ? prefs.filter((item) => item.id !== playlistId) : prefs;
  }
  const last = prefs.at(-1);
  if (last && last.id === playlistId && last.key === pref.key && last.dir === pref.dir) {
    return prefs;
  }
  const rest = prefs.filter((item) => item.id !== playlistId);
  const next: StoredPlaylistSortEntry = { id: playlistId, key: pref.key, dir: pref.dir };
  return [...rest, next].slice(-MAX_REMEMBERED_PLAYLIST_SORTS);
}
