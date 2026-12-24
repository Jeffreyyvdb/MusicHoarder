import { untrack } from 'svelte';
import { toast } from 'svelte-sonner';
import type { SessionUser } from '#lib/auth/session-types.ts';
import { downloadsPlugin, openOfflineDownloads } from '#lib/native/downloads.ts';
import { hasMethod, nativePlugin } from '#lib/native/shell.ts';
import { libraryJson } from '#lib/offline-library.ts';
import { downloadsStore } from './downloads.svelte.ts';
import { offlineStore, type OfflinePreferences } from './offline.svelte.ts';
import { playerStore } from './player.svelte.ts';
import { playlistsStore } from './playlists.svelte.ts';
import { songsStore } from './songs.svelte.ts';

const STRUCTURAL_SAVE_DELAY_MS = 350;
const LIKE_SAVE_IDLE_MS = 5_000;
const MEDIA_SYNC_DELAY_MS = 500;

let account = $state.raw<SessionUser | null>(null);
let switching = $state(false);
let syncError = $state(false);
let pendingStructuralTimer: ReturnType<typeof setTimeout> | null = null;
let pendingLikeSave: { user: SessionUser; timer: ReturnType<typeof setTimeout> } | null = null;

function clearPendingStructuralSave() {
  if (!pendingStructuralTimer) return;
  clearTimeout(pendingStructuralTimer);
  pendingStructuralTimer = null;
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
    account = user;
    songsStore.ensureLoaded();
    playlistsStore.revalidate();
    window.addEventListener('offline', goOffline);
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
    window.removeEventListener('offline', goOffline);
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
  switchMode,
  setPreference(name: keyof OfflinePreferences, value: boolean) {
    if (!account) return;
    remember(account, name, value);
    offlineStore.setPreferences({ ...offlineStore.preferences, [name]: value });
  }
};
