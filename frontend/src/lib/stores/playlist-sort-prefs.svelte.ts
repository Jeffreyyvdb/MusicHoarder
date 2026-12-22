/**
 * Account-scoped remembered playlist sort settings (see `#lib/playlist-sort-prefs.ts`), persisted
 * in `localStorage` per user so they survive page reloads and never leak across accounts.
 */
import {
  getPlaylistSort,
  parsePlaylistSortPrefs,
  playlistSortPrefsKey,
  withPlaylistSort,
  type PlaylistSortPref,
  type PlaylistSortPrefs
} from '#lib/playlist-sort-prefs.ts';

let prefs = $state.raw<PlaylistSortPrefs>([]);
let storageKey: string | null = null;
let listening = false;

function storage(): Storage | null {
  try {
    return typeof window === 'undefined' ? null : window.localStorage;
  } catch {
    return null;
  }
}

function read(key: string): PlaylistSortPrefs {
  try {
    const store = storage();
    return store ? parsePlaylistSortPrefs(store.getItem(key)) : [];
  } catch {
    return [];
  }
}

export const playlistSortPrefs = {
  /** Load the account's playlist sort settings. A no-op when already loaded for `userId`. */
  init(userId: string) {
    const key = playlistSortPrefsKey(userId);
    if (storageKey === key) return;
    storageKey = key;
    prefs = read(key);
    if (
      !listening &&
      typeof window !== 'undefined' &&
      typeof window.addEventListener === 'function'
    ) {
      listening = true;
      window.addEventListener('storage', (e) => {
        if (e.key === storageKey) prefs = parsePlaylistSortPrefs(e.newValue);
      });
    }
  },
  get(playlistId: number): PlaylistSortPref {
    return getPlaylistSort(prefs, playlistId);
  },
  set(playlistId: number, pref: PlaylistSortPref) {
    // Re-read before writing so another tab's changes to a different playlist aren't clobbered.
    if (storageKey) {
      const store = storage();
      if (store) {
        try {
          prefs = parsePlaylistSortPrefs(store.getItem(storageKey));
        } catch {
          /* keep in-memory state when storage read fails */
        }
      }
    }
    const next = withPlaylistSort(prefs, playlistId, pref);
    if (next === prefs) return;
    prefs = next;
    if (!storageKey) return;
    try {
      storage()?.setItem(storageKey, JSON.stringify(next));
    } catch {
      /* quota or private mode: the setting still holds in memory until reload */
    }
  }
};
