import { flushSync } from 'svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { AlbumSummaryDto, ApiSong } from '#lib/api-client.ts';
import type { SessionUser } from '#lib/auth/session-types.ts';

const apiMocks = vi.hoisted(() => ({
  songs: [] as ApiSong[],
  albums: [] as AlbumSummaryDto[],
  detailAlbums: [] as AlbumSummaryDto[],
  fetchAlbumsIfChanged: vi.fn(),
  fetchSongsIfChanged: vi.fn(),
  likeSong: vi.fn(),
  unlikeSong: vi.fn()
}));

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));

vi.mock('#lib/api/songs.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/api/songs.ts')>()),
  currentGrantors: () => [],
  fetchAlbums: vi.fn(async () => apiMocks.albums),
  fetchAlbumsIfChanged: (...args: unknown[]) => apiMocks.fetchAlbumsIfChanged(...args),
  fetchSongsIfChanged: (...args: unknown[]) => apiMocks.fetchSongsIfChanged(...args),
  likeSong: (...args: unknown[]) => apiMocks.likeSong(...args),
  unlikeSong: (...args: unknown[]) => apiMocks.unlikeSong(...args)
}));
vi.mock('#lib/api/playlists.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/api/playlists.ts')>()),
  fetchPlaylists: vi.fn(async () => [])
}));
vi.mock('#lib/api/overview.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/api/overview.ts')>()),
  openProgressStream: () => () => {}
}));

import { downloadsStore } from './downloads.svelte.ts';
import { offlineStore } from './offline.svelte.ts';
import { offlineSync, watchOfflineLibrary } from './offline-sync.svelte.ts';
import { playlistsStore } from './playlists.svelte.ts';
import { songsStore } from './songs.svelte.ts';

const TEST_USER: SessionUser = {
  id: 'user-1',
  email: 'tester@example.com',
  displayName: 'Tester',
  role: 'Member'
};

// downloadsStore registers its native 'changed' listener once per module lifetime.
let registeredChangedHandler: (data: unknown) => void = () => {};

function makeSong(id: number, overrides: Partial<ApiSong> = {}): ApiSong {
  return {
    id,
    fileName: `${id}.flac`,
    sourcePath: `/src/${id}.flac`,
    destinationPath: `/music/Artist/Album/${id}.flac`,
    fileSizeBytes: 10_000_000,
    durationSeconds: 200,
    title: `Track ${id}`,
    artist: 'Artist',
    albumArtist: 'Artist',
    artists: 'Artist',
    album: 'Album',
    year: 2024,
    isBuilt: true,
    originKind: 'Scanned',
    enrichmentStatus: 'Matched',
    likedAtUtc: null,
    ...overrides
  } as ApiSong;
}

interface HarnessDeviceSong {
  id: number;
  state: 'waiting' | 'ready' | 'failed';
  failure: string | null;
  bytes: number;
  title: string;
  artist: string;
  album: string;
  cover?: string;
}

function setupHarness(initialPreferences?: { lyrics?: boolean; videos?: boolean }) {
  const storage = new Map<string, string>();
  if (initialPreferences?.lyrics) storage.set(`mh:offline:${TEST_USER.id}:lyrics`, '1');
  if (initialPreferences?.videos) storage.set(`mh:offline:${TEST_USER.id}:videos`, '1');

  const windowListeners = new Map<string, Set<() => void>>();
  const documentListeners = new Map<string, Set<() => void>>();
  const docState = {
    hidden: false,
    visibilityState: 'visible' as 'visible' | 'hidden',
    addEventListener: (type: string, fn: () => void) => {
      let set = documentListeners.get(type);
      if (!set) {
        set = new Set();
        documentListeners.set(type, set);
      }
      set.add(fn);
    },
    removeEventListener: (type: string, fn: () => void) => {
      documentListeners.get(type)?.delete(fn);
    }
  };

  const songsById = new Map<number, HarnessDeviceSong>([
    [
      1,
      { id: 1, state: 'waiting', failure: null, bytes: 0, title: 'S1', artist: 'A', album: 'Al' }
    ],
    [2, { id: 2, state: 'waiting', failure: null, bytes: 0, title: 'S2', artist: 'A', album: 'Al' }]
  ]);
  let version = 1;

  const saveCalls: { owner: string; json: string }[] = [];
  const syncMediaCalls: { owner: string; lyrics: boolean; videos: boolean }[] = [];
  const callOrder: string[] = [];

  vi.stubGlobal('location', new URL('https://music.example.com/overview'));
  vi.stubGlobal('navigator', { onLine: true });
  vi.stubGlobal('history', { state: null, replaceState: vi.fn() });
  vi.stubGlobal('localStorage', {
    getItem: (k: string) => storage.get(k) ?? null,
    setItem: (k: string, v: string) => storage.set(k, v),
    removeItem: (k: string) => storage.delete(k)
  });
  vi.stubGlobal('sessionStorage', {
    getItem: () => null,
    setItem: () => {},
    removeItem: () => {}
  });
  vi.stubGlobal('document', docState);
  vi.stubGlobal('window', {
    addEventListener: (type: string, fn: () => void) => {
      let set = windowListeners.get(type);
      if (!set) {
        set = new Set();
        windowListeners.set(type, set);
      }
      set.add(fn);
    },
    removeEventListener: (type: string, fn: () => void) => {
      windowListeners.get(type)?.delete(fn);
    },
    Capacitor: {
      isNativePlatform: () => true,
      getPlatform: () => 'ios',
      PluginHeaders: [
        {
          name: 'Downloads',
          methods: [
            { name: 'offlineLibrary' },
            { name: 'saveOfflineLibrary' },
            { name: 'syncOfflineMedia' },
            { name: 'openOffline' },
            { name: 'clearOfflineLibrary' }
          ]
        },
        { name: 'NativeAudio', methods: [] },
        { name: 'ShellServer', methods: [{ name: 'checkServer' }] }
      ],
      addListener: (plugin: string, _: string, handler: (data: unknown) => void) => {
        if (plugin === 'Downloads') registeredChangedHandler = handler;
      },
      nativePromise: (plugin: string, method: string, options: Record<string, unknown>) => {
        if (plugin !== 'Downloads') return Promise.resolve(null);
        if (method === 'storage') return Promise.resolve({ compressed: true, freeBytes: 10_000 });
        if (method === 'saveOfflineLibrary') {
          callOrder.push('saveOfflineLibrary');
          saveCalls.push(options as { owner: string; json: string });
          return Promise.resolve({});
        }
        if (method === 'syncOfflineMedia') {
          callOrder.push('syncOfflineMedia');
          syncMediaCalls.push(options as { owner: string; lyrics: boolean; videos: boolean });
          return Promise.resolve({});
        }
        if (method === 'openOffline') {
          callOrder.push('openOffline');
          return Promise.resolve({});
        }
        if (method === 'removeAll') {
          songsById.clear();
          version += 1;
        }
        return Promise.resolve({
          songs: [...songsById.values()].map((s) => ({ ...s })),
          collections: [{ id: 'album:1', title: 'Al', subtitle: 'A', songIds: [1, 2] }],
          bytes: 0,
          waitsForWifi: false,
          version
        });
      }
    }
  });

  const emitDelta = (updated: HarnessDeviceSong[], removedSongIds: number[] = []) => {
    const baseVersion = version;
    version += 1;
    for (const id of removedSongIds) songsById.delete(id);
    for (const song of updated) songsById.set(song.id, { ...song });
    registeredChangedHandler({
      version,
      baseVersion,
      fullSync: false,
      bytes: [...songsById.values()].reduce(
        (sum, s) => sum + (s.state === 'ready' ? s.bytes : 0),
        0
      ),
      waitsForWifi: false,
      songs: updated.map((s) => ({ ...s })),
      removedSongIds
    });
  };

  return {
    saveCalls,
    syncMediaCalls,
    callOrder,
    songsById,
    emitDelta,
    dispatchVisibilityChange(hidden: boolean) {
      docState.hidden = hidden;
      docState.visibilityState = hidden ? 'hidden' : 'visible';
      for (const fn of documentListeners.get('visibilitychange') ?? []) fn();
    },
    dispatchPageHide() {
      for (const fn of windowListeners.get('pagehide') ?? []) fn();
    }
  };
}

async function flushMicrotasks(ticks = 6) {
  for (let i = 0; i < ticks; i++) {
    await Promise.resolve();
  }
}

beforeEach(() => {
  vi.useFakeTimers();
  songsStore.reset();
  playlistsStore.reset([]);
  offlineStore.setPreferences({ lyrics: false, videos: false });
  apiMocks.songs = [makeSong(1), makeSong(2)];
  apiMocks.albums = [];
  apiMocks.detailAlbums = [];
  apiMocks.fetchSongsIfChanged.mockImplementation(async () => ({
    notModified: false as const,
    data: apiMocks.songs,
    etag: '"s1"'
  }));
  apiMocks.fetchAlbumsIfChanged.mockImplementation(async (query?: { builtOnly?: boolean }) => ({
    notModified: false as const,
    data: query?.builtOnly === false ? apiMocks.detailAlbums : apiMocks.albums,
    etag: query?.builtOnly === false ? '"d1"' : '"a1"'
  }));
  apiMocks.likeSong.mockImplementation(async (id: number) => ({
    id,
    likedAtUtc: '2026-10-01T12:00:00Z'
  }));
  apiMocks.unlikeSong.mockImplementation(async (id: number) => ({
    id,
    likedAtUtc: null
  }));
});

afterEach(async () => {
  await downloadsStore.forget();
  songsStore.reset();
  playlistsStore.reset([]);
  offlineStore.setPreferences({ lyrics: false, videos: false });
  vi.useRealTimers();
  vi.unstubAllGlobals();
  vi.clearAllMocks();
});

describe('watchOfflineLibrary', () => {
  it('gates syncOfflineMedia on preferences and ready-set changes', async () => {
    const harness = setupHarness({ lyrics: false, videos: false });

    let stopWatch: (() => void) | undefined;
    const stopRoot = $effect.root(() => {
      stopWatch = watchOfflineLibrary(TEST_USER);
    });

    try {
      await flushMicrotasks();
      flushSync();
      await vi.advanceTimersByTimeAsync(1_000);

      // Both lyrics and videos disabled: startup and download deltas never invoke syncOfflineMedia.
      expect(harness.syncMediaCalls).toHaveLength(0);

      harness.emitDelta([{ ...harness.songsById.get(1)!, state: 'ready', bytes: 1_000_000 }]);
      flushSync();
      await vi.advanceTimersByTimeAsync(1_000);
      expect(harness.syncMediaCalls).toHaveLength(0);

      // Enable lyrics -> syncOfflineMedia fires once after 500ms.
      offlineSync.setPreference('lyrics', true);
      flushSync();
      await vi.advanceTimersByTimeAsync(500);
      expect(harness.syncMediaCalls).toHaveLength(1);
      expect(harness.syncMediaCalls[0]).toMatchObject({ lyrics: true, videos: false });

      // Non-ready delta (cover arrival + byte update on already-ready song, or waiting -> failed)
      // does NOT invoke syncOfflineMedia.
      harness.emitDelta([
        {
          ...harness.songsById.get(1)!,
          state: 'ready',
          bytes: 1_050_000,
          cover: 'capacitor://localhost/_capacitor_file_/cover-1.jpg'
        },
        { ...harness.songsById.get(2)!, state: 'failed', failure: 'network' }
      ]);
      flushSync();
      await vi.advanceTimersByTimeAsync(1_000);
      expect(harness.syncMediaCalls).toHaveLength(1);

      // Ready-set change while enabled DOES invoke syncOfflineMedia.
      harness.emitDelta([
        { ...harness.songsById.get(2)!, state: 'ready', failure: null, bytes: 2_000_000 }
      ]);
      flushSync();
      await vi.advanceTimersByTimeAsync(500);
      expect(harness.syncMediaCalls).toHaveLength(2);

      // Disabling the previously enabled flag sends ONE final cleanup call.
      offlineSync.setPreference('lyrics', false);
      flushSync();
      await vi.advanceTimersByTimeAsync(500);
      expect(harness.syncMediaCalls).toHaveLength(3);
      expect(harness.syncMediaCalls[2]).toMatchObject({ lyrics: false, videos: false });

      // Subsequent ready-set changes while both flags are false trigger ZERO syncOfflineMedia calls.
      harness.emitDelta([], [2]);
      flushSync();
      await vi.advanceTimersByTimeAsync(1_000);
      expect(harness.syncMediaCalls).toHaveLength(3);
    } finally {
      stopWatch?.();
      stopRoot();
    }
  });

  it('ignores optimistic and reverted likes, coalesces confirmed likes, and flushes on switchMode(true) and visibilitychange/pagehide', async () => {
    const harness = setupHarness();

    let stopWatch: (() => void) | undefined;
    const stopRoot = $effect.root(() => {
      stopWatch = watchOfflineLibrary(TEST_USER);
    });

    try {
      await flushMicrotasks();
      flushSync();
      // Initial structural library save after 350 ms.
      await vi.advanceTimersByTimeAsync(350);
      expect(harness.saveCalls).toHaveLength(1);
      harness.saveCalls.length = 0;

      // 1. Optimistic tap (in-flight) does NOT trigger saveOfflineLibrary within 350ms or 5s.
      let resolveLike!: (val: { id: number; likedAtUtc: string | null }) => void;
      apiMocks.likeSong.mockImplementationOnce(
        () =>
          new Promise<{ id: number; likedAtUtc: string | null }>((resolve) => {
            resolveLike = resolve;
          })
      );
      const pendingToggle = songsStore.toggleLike(1);
      flushSync();
      expect(songsStore.likedAtOf(songsStore.songs[0])).not.toBeNull();
      await vi.advanceTimersByTimeAsync(6_000);
      expect(harness.saveCalls).toHaveLength(0);

      // Server confirms -> still 0 saves within 350 ms.
      resolveLike({ id: 1, likedAtUtc: '2026-10-01T12:00:00Z' });
      await pendingToggle;
      flushSync();
      await vi.advanceTimersByTimeAsync(350);
      expect(harness.saveCalls).toHaveLength(0);

      // Second confirmed toggle resets the idle window -> coalesced into ONE save after 5s.
      await songsStore.toggleLike(2);
      flushSync();
      await vi.advanceTimersByTimeAsync(4_900);
      expect(harness.saveCalls).toHaveLength(0);

      await vi.advanceTimersByTimeAsync(100);
      expect(harness.saveCalls).toHaveLength(1);
      const saved = JSON.parse(harness.saveCalls[0].json) as { songs: ApiSong[] };
      expect(saved.songs.find((s) => s.id === 1)?.likedAtUtc).toBe('2026-10-01T12:00:00Z');
      expect(saved.songs.find((s) => s.id === 2)?.likedAtUtc).toBe('2026-10-01T12:00:00Z');

      // 2. Failed/reverted like triggers ZERO saves.
      harness.saveCalls.length = 0;
      apiMocks.unlikeSong.mockRejectedValueOnce(new Error('read-only'));
      await expect(songsStore.toggleLike(1)).rejects.toThrow('read-only');
      flushSync();
      await vi.advanceTimersByTimeAsync(6_000);
      expect(harness.saveCalls).toHaveLength(0);

      // 3. Flush immediately on visibilitychange (hidden); pagehide afterwards does not duplicate.
      await songsStore.toggleLike(1);
      flushSync();
      expect(harness.saveCalls).toHaveLength(0);
      harness.dispatchVisibilityChange(false);
      expect(harness.saveCalls).toHaveLength(0);
      harness.dispatchVisibilityChange(true);
      await flushMicrotasks();
      expect(harness.saveCalls).toHaveLength(1);
      harness.dispatchPageHide();
      await flushMicrotasks();
      expect(harness.saveCalls).toHaveLength(1);
      await vi.advanceTimersByTimeAsync(6_000);
      expect(harness.saveCalls).toHaveLength(1);

      // 4. Flush immediately on switchMode(true) before openOffline() with no duplicate later.
      harness.saveCalls.length = 0;
      harness.callOrder.length = 0;
      await songsStore.toggleLike(2);
      flushSync();
      expect(harness.saveCalls).toHaveLength(0);
      await offlineSync.switchMode(true);
      expect(harness.saveCalls).toHaveLength(1);
      expect(harness.callOrder).toEqual(['saveOfflineLibrary', 'openOffline']);
      await vi.advanceTimersByTimeAsync(6_000);
      expect(harness.saveCalls).toHaveLength(1);
    } finally {
      stopWatch?.();
      stopRoot();
    }
  });

  it('defers songsStore.ensureDetailAlbums() off startup and invokes it before offline handoff save', async () => {
    const harness = setupHarness();
    const ensureDetailSpy = vi.spyOn(songsStore, 'ensureDetailAlbums').mockImplementation(() => {
      harness.callOrder.push('ensureDetailAlbums');
      return Promise.resolve();
    });

    let stopWatch: (() => void) | undefined;
    const stopRoot = $effect.root(() => {
      stopWatch = watchOfflineLibrary(TEST_USER);
    });

    try {
      await flushMicrotasks();
      flushSync();
      await vi.advanceTimersByTimeAsync(1_000);

      // Startup must NOT call ensureDetailAlbums().
      expect(ensureDetailSpy).not.toHaveBeenCalled();

      // Entering offline mode invokes ensureDetailAlbums() BEFORE the handoff saveOfflineLibrary().
      harness.callOrder.length = 0;
      await offlineSync.switchMode(true);
      expect(ensureDetailSpy).toHaveBeenCalledOnce();
      expect(harness.callOrder).toEqual([
        'ensureDetailAlbums',
        'saveOfflineLibrary',
        'openOffline'
      ]);
    } finally {
      ensureDetailSpy.mockRestore();
      stopWatch?.();
      stopRoot();
    }
  });
});
