import { untrack } from 'svelte';
import { toast } from 'svelte-sonner';
import { resolvePlaylistCoverUrl } from '#lib/api/playlists.ts';
import { rowCoverUrlForSong, type ApiSong } from '#lib/api/songs.ts';
import type { SessionUser } from '#lib/auth/session-types.ts';
import {
  downloadsPlugin,
  FAVOURITES_COLLECTION_ID,
  openOfflineDownloads,
  type DownloadCollection
} from '#lib/native/downloads.ts';
import { hasMethod, nativePlugin } from '#lib/native/shell.ts';
import { libraryJson } from '#lib/offline-library.ts';
import { playlistKindLabel } from '#lib/playlists.ts';
import { downloadsStore } from './downloads.svelte.ts';
import { offlineStore, type OfflinePreferences } from './offline.svelte.ts';
import { playerStore } from './player.svelte.ts';
import { playlistSongs, playlistsStore } from './playlists.svelte.ts';
import { songsStore } from './songs.svelte.ts';

const STRUCTURAL_SAVE_DELAY_MS = 350;
const LIKE_SAVE_IDLE_MS = 5_000;
const MEDIA_SYNC_DELAY_MS = 500;
const AUTO_SYNC_DELAY_MS = 500;
const PLAYLIST_PREFIX = 'playlist:';

let account = $state.raw<SessionUser | null>(null);
let switching = $state(false);
let syncError = $state(false);
let autoSync = $state(true);
let onlineRevision = $state(0);
let pendingStructuralTimer: ReturnType<typeof setTimeout> | null = null;
let pendingLikeSave: { user: SessionUser; timer: ReturnType<typeof setTimeout> } | null = null;
let pendingAutoSyncTimer: ReturnType<typeof setTimeout> | null = null;
let autoSyncInFlight = false;
const lastSyncedCatalogByCollection = new Map<string, string>();

function clearPendingStructuralSave() {
  if (!pendingStructuralTimer) return;
  clearTimeout(pendingStructuralTimer);
  pendingStructuralTimer = null;
}

function clearPendingAutoSync() {
  if (!pendingAutoSyncTimer) return;
  clearTimeout(pendingAutoSyncTimer);
  pendingAutoSyncTimer = null;
}

function sameSongIds(a: readonly number[], b: readonly number[]): boolean {
  if (a.length !== b.length) return false;
  const setA = new Set(a);
  if (setA.size !== b.length) return false;
  for (const id of b) {
    if (!setA.has(id)) return false;
  }
  return true;
}

function canRunAutoSync(): boolean {
  if (!autoSync || offlineStore.active || switching) return false;
  if (typeof navigator !== 'undefined' && !navigator.onLine) return false;
  if (
    !downloadsStore.policy.allowCellular &&
    (downloadsStore.metered || downloadsStore.waitsForWifi)
  )
    return false;
  return true;
}

function favouriteSongs(): ApiSong[] {
  const likedAt = (song: ApiSong) => songsStore.likedAtOf(song) ?? '';
  return songsStore.trackListSongs
    .filter((song) => likedAt(song) !== '')
    .toSorted((a, b) => likedAt(b).localeCompare(likedAt(a)));
}

async function reconcileAutoSync(user: SessionUser) {
  if (autoSyncInFlight || account !== user || !canRunAutoSync()) return;
  if (!songsStore.loaded || !playlistsStore.hasLoaded) return;

  const updates: { collection: DownloadCollection; songs: ApiSong[]; catalogKey: string }[] = [];
  const activeCollectionIds = new Set<string>();

  for (const col of downloadsStore.library.collections) {
    if (col.id === FAVOURITES_COLLECTION_ID) {
      activeCollectionIds.add(col.id);
      const songs = favouriteSongs();
      const ids = songs.map((s) => s.id);
      const catalogKey = ids.join(',');
      if (lastSyncedCatalogByCollection.get(col.id) === catalogKey) continue;
      if (sameSongIds(ids, col.songIds)) {
        lastSyncedCatalogByCollection.set(col.id, catalogKey);
        continue;
      }
      updates.push({
        collection: {
          id: FAVOURITES_COLLECTION_ID,
          title: col.title || 'Favourites',
          subtitle: col.subtitle,
          artwork: songs[0] ? rowCoverUrlForSong(songs[0]) : null
        },
        songs,
        catalogKey
      });
    } else if (col.id.startsWith(PLAYLIST_PREFIX)) {
      activeCollectionIds.add(col.id);
      const playlistId = Number(col.id.slice(PLAYLIST_PREFIX.length));
      if (!Number.isInteger(playlistId)) continue;
      const playlist = playlistsStore.byId.get(playlistId);
      if (!playlist) continue;
      const songs = playlistSongs(playlist, songsStore.songsById);
      const ids = songs.map((s) => s.id);
      const catalogKey = ids.join(',');
      if (lastSyncedCatalogByCollection.get(col.id) === catalogKey) continue;
      if (sameSongIds(ids, col.songIds)) {
        lastSyncedCatalogByCollection.set(col.id, catalogKey);
        continue;
      }
      updates.push({
        collection: {
          id: col.id,
          title: playlist.name,
          subtitle: playlistKindLabel(playlist),
          artwork:
            resolvePlaylistCoverUrl(playlist.coverUrl) ??
            (songs[0] ? rowCoverUrlForSong(songs[0]) : null)
        },
        songs,
        catalogKey
      });
    }
  }

  for (const id of lastSyncedCatalogByCollection.keys()) {
    if (!activeCollectionIds.has(id)) lastSyncedCatalogByCollection.delete(id);
  }

  if (updates.length === 0) return;

  autoSyncInFlight = true;
  try {
    for (const update of updates) {
      if (account !== user || !canRunAutoSync()) break;
      await downloadsStore.keep(update.collection, update.songs);
      lastSyncedCatalogByCollection.set(update.collection.id, update.catalogKey);
    }
  } catch {
    // Best-effort background sync; manual download buttons remain available.
  } finally {
    autoSyncInFlight = false;
  }
}

function scheduleAutoSync(user: SessionUser) {
  clearPendingAutoSync();
  pendingAutoSyncTimer = setTimeout(() => {
    pendingAutoSyncTimer = null;
    void reconcileAutoSync(user);
  }, AUTO_SYNC_DELAY_MS);
}

function preferenceWithDefault(user: SessionUser, name: string, fallback: boolean): boolean {
  try {
    const raw = localStorage.getItem(key(user, name));
    if (raw === null) return fallback;
    return raw === '1';
  } catch {
    return fallback;
  }
}

function scheduleStructuralSave(user: SessionUser) {
  clearPendingStructuralSave();
  pendingStructuralTimer = setTimeout(() => {
    pendingStructuralTimer = null;
    if (account !== user || switching) return;
    clearPendingLikeSave();
    void save(user).catch(() => {
      syncError = true;
    });
  }, STRUCTURAL_SAVE_DELAY_MS);
}

function clearPendingLikeSave() {
  if (!pendingLikeSave) return;
  clearTimeout(pendingLikeSave.timer);
  pendingLikeSave = null;
}

function scheduleLikeSave(user: SessionUser) {
  clearPendingLikeSave();
  const timer = setTimeout(() => {
    pendingLikeSave = null;
    if (account !== user || switching) return;
    void save(user).catch(() => {
      syncError = true;
    });
  }, LIKE_SAVE_IDLE_MS);
  pendingLikeSave = { user, timer };
}

function flushPendingLikeSave() {
  if (!pendingLikeSave) return;
  const { user } = pendingLikeSave;
  clearPendingLikeSave();
  if (account !== user || switching) return;
  void save(user).catch(() => {
    syncError = true;
  });
}

function key(user: SessionUser, name: string) {
  return `mh:offline:${user.id}:${name}`;
}

function preference(user: SessionUser, name: string) {
  try {
    return localStorage.getItem(key(user, name)) === '1';
  } catch {
    return false;
  }
}

function remember(user: SessionUser, name: string, value: boolean) {
  try {
    localStorage.setItem(key(user, name), value ? '1' : '0');
  } catch {
    // The switches still work for this session.
  }
}

async function save(user: SessionUser, handoff = false) {
  if (!songsStore.loaded || !playlistsStore.hasLoaded) return false;
  const json = libraryJson(user, handoff);
  await downloadsPlugin()?.call('saveOfflineLibrary', {
    owner: location.origin + '|' + user.id,
    json
  });
  syncError = false;
  return true;
}

async function switchMode(enabled: boolean, manual = true) {
  if (switching) return;
  switching = true;
  try {
    if (!enabled) {
      if (!(await offlineStore.reconnect()))
        toast.error('Still offline. Check your connection and try again.');
      return;
    }
    const user = account;
    if (!user) return;
    clearPendingStructuralSave();
    clearPendingLikeSave();
    playerStore.saveForHandoff();
    if (manual && navigator.onLine) {
      await songsStore.ensureDetailAlbums();
    } else {
      void songsStore.ensureDetailAlbums();
    }
    if (account !== user) return;
    if (!(await save(user, true)) && manual) {
      toast.error('Wait for your library to finish syncing, then try again.');
      return;
    }
    if (account !== user) return;
    if (manual) remember(user, 'forced', true);
    if (!(await openOfflineDownloads())) throw new Error('Offline library unavailable');
  } catch {
    if (enabled && manual && account) remember(account, 'forced', false);
    toast.error(
      enabled ? 'Couldn’t open your offline library' : 'Couldn’t reconnect to the server'
    );
  } finally {
    switching = false;
  }
}

export function watchOfflineLibrary(user: SessionUser) {
  if (!offlineStore.supported || offlineStore.bundled) return;
  let disposed = false;
  let hadEnabledMedia = false;
  let lastSeenLikesRevision = untrack(() => songsStore.confirmedLikesRevision);
  const goOffline = () => void switchMode(true, false);
  const onOnline = () => {
    onlineRevision += 1;
  };
  const onVisibilityChange = () => {
    if (document.visibilityState === 'hidden' || document.hidden) flushPendingLikeSave();
  };
  void downloadsStore.open(user.id).then(() => {
    if (disposed) return;
    if (location.hash === '#mh-reconnected') {
      remember(user, 'forced', false);
      history.replaceState(history.state, '', location.pathname + location.search);
    }
    offlineStore.setPreferences({
      lyrics: preference(user, 'lyrics'),
      videos: preference(user, 'videos')
    });
    autoSync = preferenceWithDefault(user, 'autoSync', true);
    lastSyncedCatalogByCollection.clear();
    account = user;
    songsStore.ensureLoaded();
    playlistsStore.revalidate();
    window.addEventListener('offline', goOffline);
    window.addEventListener('online', onOnline);
    window.addEventListener('pagehide', flushPendingLikeSave);
    document.addEventListener('visibilitychange', onVisibilityChange);
    if (!navigator.onLine || preference(user, 'forced')) goOffline();
  });

  $effect(() => {
    if (account !== user || !songsStore.loaded || !playlistsStore.hasLoaded) return;
    // Subscribe to structural catalog replacements, preferences and playlist edits. Do the heavy
    // serialization once after a burst. Confirmed likes coalesce on a longer idle window below.
    void songsStore.catalogSnapshot;
    void offlineStore.preferences;
    for (const list of playlistsStore.playlists) void list.songIds;
    if (untrack(() => switching)) return;
    scheduleStructuralSave(user);
    return () => clearPendingStructuralSave();
  });
  $effect(() => {
    if (account !== user || !songsStore.loaded || !playlistsStore.hasLoaded) return;
    void onlineRevision;
    void songsStore.catalogSnapshot;
    void songsStore.confirmedLikesRevision;
    void downloadsStore.downloadedCollectionIds;
    void downloadsStore.policy.allowCellular;
    void downloadsStore.metered;
    void downloadsStore.waitsForWifi;
    for (const list of playlistsStore.playlists) void list.songIds;
    if (!autoSync || offlineStore.active || untrack(() => switching)) {
      clearPendingAutoSync();
      return;
    }
    if (!canRunAutoSync()) {
      clearPendingAutoSync();
      return;
    }
    scheduleAutoSync(user);
    return () => clearPendingAutoSync();
  });
  $effect(() => {
    const rev = songsStore.confirmedLikesRevision;
    if (account !== user || !songsStore.loaded || !playlistsStore.hasLoaded) {
      lastSeenLikesRevision = rev;
      return;
    }
    if (rev === lastSeenLikesRevision) return;
    lastSeenLikesRevision = rev;
    scheduleLikeSave(user);
  });
  $effect(() => {
    if (account !== user || !hasMethod('Downloads', 'syncOfflineMedia')) return;
    const prefs = offlineStore.preferences;
    void downloadsStore.readyRevision;
    const enabled = prefs.lyrics || prefs.videos;
    if (!enabled && !hadEnabledMedia) return;
    if (enabled) hadEnabledMedia = true;
    const timer = setTimeout(() => {
      if (!enabled) hadEnabledMedia = false;
      void downloadsPlugin()
        ?.call('syncOfflineMedia', { owner: location.origin + '|' + user.id, ...prefs })
        .catch(() => toast.error('Couldn’t sync offline media'));
    }, MEDIA_SYNC_DELAY_MS);
    return () => clearTimeout(timer);
  });
  $effect(() => {
    if (account !== user || !songsStore.error || !hasMethod('ShellServer', 'checkServer')) return;
    void nativePlugin('ShellServer')
      ?.call('checkServer')
      .then((answer) => {
        if (
          !disposed &&
          answer &&
          typeof answer === 'object' &&
          'status' in answer &&
          answer.status === 'unreachable'
        )
          goOffline();
      })
      .catch(() => {});
  });
  return () => {
    disposed = true;
    clearPendingStructuralSave();
    clearPendingLikeSave();
    clearPendingAutoSync();
    lastSyncedCatalogByCollection.clear();
    window.removeEventListener('offline', goOffline);
    window.removeEventListener('online', onOnline);
    window.removeEventListener('pagehide', flushPendingLikeSave);
    document.removeEventListener('visibilitychange', onVisibilityChange);
    untrack(() => {
      if (account === user) account = null;
    });
  };
}

export const offlineSync = {
  get switching() {
    return switching;
  },
  get syncError() {
    return syncError;
  },
  get autoSync() {
    return autoSync;
  },
  switchMode,
  setAutoSync(value: boolean) {
    autoSync = value;
    if (account) remember(account, 'autoSync', value);
    if (value) {
      lastSyncedCatalogByCollection.clear();
    } else {
      clearPendingAutoSync();
    }
  },
  setPreference(name: keyof OfflinePreferences, value: boolean) {
    if (!account) return;
    remember(account, name, value);
    offlineStore.setPreferences({ ...offlineStore.preferences, [name]: value });
  }
};
