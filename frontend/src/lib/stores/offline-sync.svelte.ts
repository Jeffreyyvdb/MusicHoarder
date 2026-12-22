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

let account = $state.raw<SessionUser | null>(null);
let switching = $state(false);
let syncError = $state(false);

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
    playerStore.saveForHandoff();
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
  const goOffline = () => void switchMode(true, false);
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
    songsStore.ensureDetailAlbums();
    playlistsStore.revalidate();
    window.addEventListener('offline', goOffline);
    if (!navigator.onLine || preference(user, 'forced')) goOffline();
  });

  $effect(() => {
    if (account !== user || !songsStore.loaded || !playlistsStore.hasLoaded || switching) return;
    // Subscribe to list replacements, confirmed likes and playlist edits. Do the heavy serialization
    // once after a burst. Position ticks and download progress never rewrite the catalog.
    void songsStore.snapshot;
    void offlineStore.preferences;
    for (const list of playlistsStore.playlists) void list.songIds;
    const timer = setTimeout(() => {
      void save(user).catch(() => {
        syncError = true;
      });
    }, 350);
    return () => clearTimeout(timer);
  });
  $effect(() => {
    if (account !== user || !hasMethod('Downloads', 'syncOfflineMedia')) return;
    const prefs = offlineStore.preferences;
    void downloadsStore.library;
    const timer = setTimeout(() => {
      void downloadsPlugin()
        ?.call('syncOfflineMedia', { owner: location.origin + '|' + user.id, ...prefs })
        .catch(() => toast.error('Couldn’t sync offline media'));
    }, 500);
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
    window.removeEventListener('offline', goOffline);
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
