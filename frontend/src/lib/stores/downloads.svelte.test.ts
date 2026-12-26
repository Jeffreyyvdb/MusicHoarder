import { flushSync } from 'svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';
import { DOWNLOAD_QUALITY_STORAGE_KEY } from '#lib/download-quality.ts';
import type { DownloadState } from '#lib/native/downloads.ts';
import { downloadsStore as staticDownloadsStore } from './downloads.svelte.ts';

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));

const song = (id: number, extension = '.flac') =>
  ({
    id,
    fileName: `${id}${extension}`,
    extension,
    fileSizeBytes: 1000,
    title: `Song ${id}`,
    artist: 'Artist',
    album: 'Album',
    durationSeconds: 200
  }) as ApiSong;

const album = { id: 'album:a', title: 'A', subtitle: 'Artist', artwork: null };

interface Keep {
  collection: { id: string; title: string };
  songs: { id: number; url: string; extension: string; source?: string }[];
  append?: boolean;
}

/** The phone: keeps what it is asked to, and answers with what it has. */
function phone(plugins = ['Downloads', 'NativeAudio'], methods: string[] = []) {
  const device = {
    songs: [] as {
      id: number;
      url: string;
      extension: string;
      source?: string;
      state: string;
      failure?: string | null;
    }[],
    collections: [] as { id: string; title: string; songIds: number[] }[],
    owner: null as string | null,
    waitsForWifi: false,
    changed: () => {}
  };
  const answer = () => structuredClone({ ...device, changed: null });
  vi.stubGlobal('location', new URL('https://music.example.com/overview'));
  vi.stubGlobal('document', { hidden: false, addEventListener: () => {} });
  vi.stubGlobal('window', {
    addEventListener: () => {},
    Capacitor: {
      isNativePlatform: () => true,
      getPlatform: () => 'ios',
      PluginHeaders: plugins.map((name) => ({
        name,
        methods: methods.map((each) => ({ name: each }))
      })),
      addListener: (plugin: string, _: string, handler: () => void) => {
        if (plugin === 'Downloads') device.changed = handler;
      },
      nativePromise: (plugin: string, method: string, options: Keep & { owner: string }) => {
        if (plugin !== 'Downloads') return Promise.resolve(null);
        if (method === 'open') device.owner = options.owner;
        if (method === 'storage') return Promise.resolve({ compressed: true, freeBytes: 5000 });
        if (method === 'keep') {
          const fresh = options.songs.filter(
            (each) => !device.songs.some((held) => held.id === each.id)
          );
          device.songs.push(...fresh.map((each) => ({ ...each, state: 'waiting' })));
          const before = options.append
            ? (device.collections.find((each) => each.id === options.collection.id)?.songIds ?? [])
            : [];
          device.collections = [
            ...device.collections.filter((each) => each.id !== options.collection.id),
            {
              ...options.collection,
              songIds: [...before, ...options.songs.map((each) => each.id)]
            }
          ];
        }
        if (method === 'removeCollection') {
          const targetId = (options as unknown as { id: string }).id;
          device.collections = device.collections.filter((each) => each.id !== targetId);
          const named = new Set(device.collections.flatMap((each) => each.songIds));
          device.songs = device.songs.filter((each) => named.has(each.id));
        }
        if (method === 'removeSong') {
          const targetId = (options as unknown as { id: number }).id;
          device.songs = device.songs.filter((each) => each.id !== targetId);
          device.collections = device.collections
            .map((each) => ({ ...each, songIds: each.songIds.filter((id) => id !== targetId) }))
            .filter((each) => each.songIds.length > 0);
        }
        if (method === 'removeAll') Object.assign(device, { songs: [], collections: [] });
        if (method === 'retryFailed') {
          for (const each of device.songs) {
            if (each.state === 'failed') {
              Object.assign(
                each,
                options.songs?.find((song) => song.id === each.id)
              );
              each.state = 'waiting';
              each.failure = null;
            }
          }
        }
        return Promise.resolve(answer());
      }
    }
  });
  return {
    device,
    finish: async (id: number, state = 'ready', failure: string | null = null) => {
      for (const each of device.songs) {
        if (each.id === id) {
          each.state = state;
          each.failure = failure;
        }
      }
      device.changed();
      await vi.waitFor(() => Promise.resolve());
    }
  };
}

async function load() {
  return (await import('./downloads.svelte.ts')).downloadsStore;
}

beforeEach(() => vi.resetModules());
afterEach(() => vi.unstubAllGlobals());

describe('downloadsStore', () => {
  it('offers nothing in a browser or an app without the plugin', async () => {
    phone(['NativeAudio']);
    const store = await load();
    expect(store.available).toBe(false);
    await store.open('me');
    await expect(store.keep(album, [song(1)])).resolves.toBeUndefined();
    expect(store.statusOf(album.id, [song(1)])).toEqual({ kind: 'none' });
  });

  it('follows a download from asked for to here', async () => {
    const { device, finish } = phone();
    const store = await load();
    await store.open('me');
    expect(device.owner).toBe('https://music.example.com|me');

    const songs = [song(1), song(2)];
    await store.keep(album, songs);
    expect(store.statusOf(album.id, songs)).toEqual({ kind: 'working', ready: 0, total: 2 });
    await finish(1);
    expect(store.statusOf(album.id, songs)).toEqual({ kind: 'working', ready: 1, total: 2 });
    await finish(2, 'failed');
    expect(store.statusOf(album.id, songs)).toEqual({ kind: 'partial', ready: 1, total: 2 });
    await finish(2);
    expect(store.statusOf(album.id, songs)).toEqual({ kind: 'ready' });
    // A song added to the list since is one to fetch.
    expect(store.statusOf(album.id, [...songs, song(3)])).toEqual({
      kind: 'partial',
      ready: 2,
      total: 3
    });
  });

  it('asks for the very address the player will stream, so the player finds the file', async () => {
    const { device } = phone();
    const store = await load();
    await store.open('me');
    // iOS plays FLAC as it is, and has no Ogg: that one is kept the way it will be played.
    await store.keep(album, [song(1), song(2, '.opus')]);
    expect(device.songs.map(({ url, extension }) => [url, extension])).toEqual([
      ['https://music.example.com/api/mh/songs/1/stream', 'flac'],
      ['https://music.example.com/api/mh/songs/2/stream?format=wav', 'wav']
    ]);
  });

  it('counts a song that is converted at the size it is stored in', async () => {
    phone();
    const store = await load();
    const opus = { ...song(2, '.opus'), durationSeconds: 100, fileSizeBytes: 1_600_000 };
    expect(store.sizeOf([{ ...song(1), fileSizeBytes: 30_000_000 }, opus])).toBe(49_200_000);
  });

  it('leaves nothing of an account that signs out', async () => {
    const { device } = phone();
    const store = await load();
    await store.open('me');
    await store.keepSong(song(1));
    await store.keepSong(song(2));
    expect(device.collections.map((each) => each.songIds)).toEqual([[1, 2]]);
    await store.forget();
    expect(device.songs).toEqual([]);
    expect(store.stateOf(1)).toBeNull();
  });

  it('knows the picked quality counts once the room was asked for, even before it opened', async () => {
    phone(undefined, ['storage']);
    const store = await load();
    store.setQuality(320);
    expect(store.quality).toBe('original');
    expect(await store.freeBytes()).toBe(5000);
    expect(store.quality).toBe(320);
  });

  it('fetches a compressed version, and keeps one that is already small as it is', async () => {
    const { device } = phone(undefined, ['storage']);
    const store = await load();
    await store.open('me');
    expect(store.picksQuality).toBe(true);
    store.setQuality(320);
    // 200 seconds: 8 MB at 320 kbps.
    const lossless = { ...song(1), fileSizeBytes: 30_000_000 };
    const small = { ...song(2, '.mp3'), fileSizeBytes: 5_000_000 };

    expect(store.sizeOf([lossless, small])).toBe(13_000_000);
    expect(store.sizeOf([lossless, small], 'original')).toBe(35_000_000);
    await store.keep(album, [lossless, small]);
    expect(device.songs[0]).toMatchObject({
      url: expect.stringMatching(/\/songs\/1\/stream$/),
      source: expect.stringMatching(
        /^https:.*\/songs\/1\/stream\?format=aac&bitrate=320&skipSmaller=false$/
      ),
      extension: 'm4a'
    });
    expect(device.songs[1]).toMatchObject({ extension: 'mp3' });
    expect(device.songs[1]?.source).toBeUndefined();
    store.setQuality('original');
  });

  it('uses an explicit quality override in keep without changing the global default', async () => {
    const { device } = phone(undefined, ['storage']);
    const storage = new Map<string, string>();
    vi.stubGlobal('localStorage', {
      getItem: (key: string) => storage.get(key) ?? null,
      setItem: (key: string, value: string) => {
        storage.set(key, value);
      },
      removeItem: (key: string) => {
        storage.delete(key);
      }
    });
    const store = await load();
    await store.open('me');
    store.setQuality('original');
    expect(storage.get(DOWNLOAD_QUALITY_STORAGE_KEY)).toBe('original');

    const lossless = { ...song(1), fileSizeBytes: 30_000_000 };
    await store.keep(album, [lossless], 192);
    expect(device.songs[0]).toMatchObject({
      extension: 'm4a',
      source: expect.stringMatching(
        /^https:.*\/songs\/1\/stream\?format=aac&bitrate=192&skipSmaller=false$/
      )
    });
    expect(store.quality).toBe('original');
    expect(storage.get(DOWNLOAD_QUALITY_STORAGE_KEY)).toBe('original');

    // Omitting the override still falls back to the saved global quality.
    const second = { ...song(2), fileSizeBytes: 30_000_000 };
    await store.keep({ ...album, id: 'album:b', title: 'B' }, [second]);
    expect(device.songs[1]).toMatchObject({ extension: 'flac' });
    expect(device.songs[1]?.source).toBeUndefined();
  });

  it('retries failed songs in the quality picked since', async () => {
    const { device, finish } = phone(undefined, ['storage']);
    const store = await load();
    await store.open('me');
    const lossless = { ...song(1), fileSizeBytes: 30_000_000 };
    await store.keep(album, [lossless]);
    await finish(1, 'failed', 'network');
    expect(device.songs[0]?.source).toBeUndefined();

    store.setQuality(128);
    await vi.waitFor(() => expect(store.stateOf(1)).toBe('failed'));
    await store.retryFailed(new Map([[1, lossless]]));
    expect(device.songs[0]).toMatchObject({ state: 'waiting', extension: 'm4a' });
    expect(device.songs[0]?.source).toContain('bitrate=128');
    store.setQuality('original');
  });

  it('retries failed songs in a quality picked for that retry only', async () => {
    const { device, finish } = phone(undefined, ['storage']);
    const store = await load();
    await store.open('me');
    const lossless = { ...song(1), fileSizeBytes: 30_000_000 };
    await store.keep(album, [lossless]);
    await finish(1, 'failed', 'storage');

    await store.retryFailed(new Map([[1, lossless]]), 128);
    expect(device.songs[0]?.source).toContain('bitrate=128');
    expect(store.quality).toBe('original');
  });

  it('downloads originals on an app build that cannot keep anything else', async () => {
    const { device } = phone();
    const store = await load();
    await store.open('me');
    store.setQuality(128);
    expect(store.quality).toBe('original');
    await store.keep(album, [{ ...song(1), fileSizeBytes: 30_000_000 }]);
    expect(device.songs[0]).toMatchObject({ extension: 'flac' });
    expect(device.songs[0]?.source).toBeUndefined();
    store.setQuality('original');
  });

  it('parses auth failures and retries failed downloads via retryFailed', async () => {
    const { finish } = phone();
    const store = await load();
    await store.open('me');
    const songs = [song(1), song(2)];
    await store.keep(album, songs);
    await finish(1, 'ready');
    await finish(2, 'failed', 'auth');

    expect(store.library.songs.get(2)).toMatchObject({ state: 'failed', failure: 'auth' });
    expect(store.statusOf(album.id, songs)).toEqual({ kind: 'partial', ready: 1, total: 2 });

    await store.retryFailed();
    expect(store.library.songs.get(2)).toMatchObject({ state: 'waiting', failure: null });
    expect(store.statusOf(album.id, songs)).toEqual({ kind: 'working', ready: 1, total: 2 });
  });

  it('bypasses the same-account guard when open is called with force: true', async () => {
    const { device, finish } = phone();
    let openCalls = 0;
    const cap = (
      window as unknown as {
        Capacitor: {
          nativePromise: (plugin: string, method: string, options: unknown) => unknown;
        };
      }
    ).Capacitor;
    const original = cap.nativePromise;
    cap.nativePromise = (plugin: string, method: string, options: unknown) => {
      if (plugin === 'Downloads' && method === 'open') {
        openCalls += 1;
        for (const each of device.songs) {
          if (each.state === 'failed' && each.failure === 'auth') {
            each.state = 'waiting';
            each.failure = null;
          }
        }
      }
      return original(plugin, method, options);
    };

    const store = await load();
    await store.open('me');
    await store.open('me');
    expect(openCalls).toBe(1);

    await store.keep(album, [song(1), song(2)]);
    await finish(1, 'failed', 'auth');
    await finish(2, 'failed', 'space');

    await store.open('me', { force: true });
    expect(openCalls).toBe(2);
    expect(store.library.songs.get(1)).toMatchObject({ state: 'waiting', failure: null });
    expect(store.library.songs.get(2)).toMatchObject({ state: 'failed', failure: 'space' });
  });

  it('rejects on forced open failure while keeping normal open non-throwing', async () => {
    phone();
    const cap = (
      window as unknown as { Capacitor: { nativePromise: (...a: unknown[]) => unknown } }
    ).Capacitor;
    cap.nativePromise = () => Promise.reject(new Error('bridge error'));

    const store = await load();
    await expect(store.open('me')).resolves.toBeUndefined();
    await expect(store.open('me', { force: true })).rejects.toThrow('bridge error');
  });
});

describe('downloadsStore fine-grained reactive slices', () => {
  it('isolates 50 song transitions without invalidating collection/song ID sets or unrelated song slots', async () => {
    const { device, finish } = phone();
    const store = staticDownloadsStore;
    await store.open('reactive-user');

    const queuedSongs = Array.from({ length: 50 }, (_, idx) => song(idx + 1));
    await store.keep(album, queuedSongs);

    let collectionIdsRuns = 0;
    let songIdsRuns = 0;
    let readyPickedRuns = 0;
    let hasReadyRuns = 0;
    let waitsForWifiRuns = 0;
    const perSongRuns = Array.from({ length: 50 }, () => 0);
    const observedStates: (DownloadState | null)[] = Array.from({ length: 50 }, () => null);

    const cleanup = $effect.root(() => {
      $effect(() => {
        void store.downloadedCollectionIds;
        collectionIdsRuns += 1;
      });
      $effect(() => {
        void store.downloadedSongIds;
        songIdsRuns += 1;
      });
      $effect(() => {
        void store.readyPickedSongIds;
        readyPickedRuns += 1;
      });
      $effect(() => {
        void store.hasReady;
        hasReadyRuns += 1;
      });
      $effect(() => {
        void store.waitsForWifi;
        waitsForWifiRuns += 1;
      });
      for (let i = 0; i < 50; i++) {
        const id = i + 1;
        $effect(() => {
          observedStates[i] = store.stateOf(id);
          perSongRuns[i] += 1;
        });
      }
    });

    try {
      flushSync();
      expect(collectionIdsRuns).toBe(1);
      expect(songIdsRuns).toBe(1);
      expect(readyPickedRuns).toBe(1);
      expect(hasReadyRuns).toBe(1);
      expect(waitsForWifiRuns).toBe(1);
      expect(perSongRuns.every((count) => count === 1)).toBe(true);
      expect(observedStates.every((state) => state === 'waiting')).toBe(true);

      const initialCollectionIds = store.downloadedCollectionIds;
      const initialSongIds = store.downloadedSongIds;
      const initialReadyPicked = store.readyPickedSongIds;

      // Transition all 50 queued album songs from waiting -> ready one by one.
      for (let id = 1; id <= 50; id++) {
        await finish(id, 'ready');
        flushSync();
        expect(perSongRuns[id - 1]).toBe(2);
        expect(observedStates[id - 1]).toBe('ready');
      }

      // Collection and song ID sets never changed reference or triggered subscribers.
      expect(collectionIdsRuns).toBe(1);
      expect(songIdsRuns).toBe(1);
      expect(store.downloadedCollectionIds).toBe(initialCollectionIds);
      expect(store.downloadedSongIds).toBe(initialSongIds);

      // No PICKED_COLLECTION_ID song was ready, so readyPickedSongIds never updated.
      expect(readyPickedRuns).toBe(1);
      expect(store.readyPickedSongIds).toBe(initialReadyPicked);

      // hasReady flipped once (false -> true on song 1); waitsForWifi never flipped.
      expect(hasReadyRuns).toBe(2);
      expect(store.hasReady).toBe(true);
      expect(waitsForWifiRuns).toBe(1);

      // Every song's stateOf subscriber ran exactly twice (initial waiting + its own ready).
      expect(perSongRuns.every((count) => count === 2)).toBe(true);

      // Queueing a picked song in waiting does not update readyPickedSongIds until it becomes ready.
      await store.keepSong(song(101));
      flushSync();
      expect(collectionIdsRuns).toBe(2);
      expect(songIdsRuns).toBe(2);
      expect(readyPickedRuns).toBe(1);

      await finish(101, 'ready');
      flushSync();
      expect(readyPickedRuns).toBe(2);
      expect(store.readyPickedSongIds).toEqual([101]);

      // Toggling waitsForWifi updates only waitsForWifi.
      device.waitsForWifi = true;
      device.changed();
      await vi.waitFor(() => {
        if (!store.waitsForWifi) throw new Error('waiting');
      });
      flushSync();
      expect(waitsForWifiRuns).toBe(2);
      expect(collectionIdsRuns).toBe(2);
      expect(songIdsRuns).toBe(2);
      expect(readyPickedRuns).toBe(2);

      // Eviction on removeSong, remove, removeAll, and forget notifies subscribers and resets state.
      await store.removeSong(101);
      flushSync();
      expect(store.stateOf(101)).toBeNull();
      expect(store.readyPickedSongIds).toEqual([]);

      await store.remove(album.id);
      flushSync();
      expect(store.stateOf(1)).toBeNull();
      expect(observedStates[0]).toBeNull();
      expect(store.hasReady).toBe(false);
      expect(store.downloadedCollectionIds.size).toBe(0);
      expect(store.downloadedSongIds.size).toBe(0);

      await store.keepSong(song(202));
      await finish(202, 'ready');
      flushSync();
      expect(store.stateOf(202)).toBe('ready');

      await store.removeAll();
      flushSync();
      expect(store.stateOf(202)).toBeNull();
      expect(store.downloadedSongIds.size).toBe(0);

      await store.keepSong(song(303));
      await finish(303, 'ready');
      flushSync();
      expect(store.stateOf(303)).toBe('ready');

      await store.forget();
      flushSync();
      expect(store.stateOf(303)).toBeNull();
      expect(store.downloadedCollectionIds.size).toBe(0);
      expect(store.downloadedSongIds.size).toBe(0);
      expect(store.readyPickedSongIds).toEqual([]);
      expect(store.hasReady).toBe(false);
      expect(store.waitsForWifi).toBe(false);
    } finally {
      cleanup();
      await store.forget();
    }
  });
});

describe('downloadsStore coalesced delta updates', () => {
  interface DeltaDeviceSong {
    id: number;
    state: 'waiting' | 'ready' | 'failed';
    failure: string | null;
    bytes: number;
    title: string;
    artist: string;
    album: string;
  }

  function deltaPhone(
    initialSongs: DeltaDeviceSong[],
    collections: { id: string; title: string; subtitle: string; songIds: number[] }[]
  ) {
    const songsById = new Map(initialSongs.map((s) => [s.id, { ...s }]));
    let currentCollections = collections.map((c) => ({ ...c, songIds: [...c.songIds] }));
    let version = 1;
    let waitsForWifi = false;
    let changed: (data: unknown) => void = () => {};
    const libraryCalls: Record<string, unknown>[] = [];
    const openCalls: Record<string, unknown>[] = [];

    const readyBytes = () => {
      let total = 0;
      for (const s of songsById.values()) {
        if (s.state === 'ready') total += s.bytes;
      }
      return total;
    };

    const fullSnapshot = () => ({
      songs: [...songsById.values()].map((s) => ({ ...s })),
      collections: currentCollections.map((c) => ({ ...c, songIds: [...c.songIds] })),
      bytes: readyBytes(),
      waitsForWifi,
      version
    });

    vi.stubGlobal('location', new URL('https://music.example.com/overview'));
    vi.stubGlobal('document', { hidden: false, addEventListener: () => {} });
    vi.stubGlobal('window', {
      addEventListener: () => {},
      Capacitor: {
        isNativePlatform: () => true,
        getPlatform: () => 'ios',
        PluginHeaders: [{ name: 'Downloads' }, { name: 'NativeAudio' }],
        addListener: (plugin: string, _: string, handler: (data: unknown) => void) => {
          if (plugin === 'Downloads') changed = handler;
        },
        nativePromise: (plugin: string, method: string, options: Record<string, unknown>) => {
          if (plugin !== 'Downloads') return Promise.resolve(null);
          if (method === 'open') openCalls.push(options);
          if (method === 'library') libraryCalls.push(options);
          if (method === 'removeAll') {
            songsById.clear();
            currentCollections = [];
            version += 1;
          }
          return Promise.resolve(fullSnapshot());
        }
      }
    });

    return {
      songsById,
      libraryCalls,
      openCalls,
      emit: (payload: unknown) => changed(payload),
      completeSong: (id: number, bytes = 10_000_000) => {
        const target = songsById.get(id);
        if (!target) throw new Error(`Missing song ${id}`);
        const baseVersion = version;
        version += 1;
        target.state = 'ready';
        target.failure = null;
        target.bytes = bytes;
        changed({
          version,
          baseVersion,
          fullSync: false,
          bytes: readyBytes(),
          waitsForWifi,
          songs: [{ ...target }],
          removedSongIds: []
        });
      },
      failSong: (id: number, failure = 'network') => {
        const target = songsById.get(id);
        if (!target) throw new Error(`Missing song ${id}`);
        const baseVersion = version;
        version += 1;
        target.state = 'failed';
        target.failure = failure;
        changed({
          version,
          baseVersion,
          fullSync: false,
          bytes: readyBytes(),
          waitsForWifi,
          songs: [{ ...target }],
          removedSongIds: []
        });
      },
      removeSongWithDelta: (id: number) => {
        const baseVersion = version;
        version += 1;
        songsById.delete(id);
        currentCollections = currentCollections
          .map((c) => ({ ...c, songIds: c.songIds.filter((sid) => sid !== id) }))
          .filter((c) => c.songIds.length > 0);
        changed({
          version,
          baseVersion,
          fullSync: false,
          bytes: readyBytes(),
          waitsForWifi,
          songs: [],
          removedSongIds: [id],
          collections: currentCollections.map((c) => ({ ...c, songIds: [...c.songIds] }))
        });
      },
      setWaitsForWifi: (next: boolean) => {
        const baseVersion = version;
        version += 1;
        waitsForWifi = next;
        changed({
          version,
          baseVersion,
          fullSync: false,
          bytes: readyBytes(),
          waitsForWifi,
          songs: [],
          removedSongIds: []
        });
      },
      getVersion: () => version,
      bumpVersionOnly: () => {
        version += 1;
        return version;
      }
    };
  }

  it('applies 50 consecutive completions on a 5,000-track library with zero library() calls', async () => {
    const initialSongs: DeltaDeviceSong[] = Array.from({ length: 5000 }, (_, i) => ({
      id: i + 1,
      state: 'waiting',
      failure: null,
      bytes: 0,
      title: `Track ${i + 1}`,
      artist: 'Artist',
      album: 'Album'
    }));
    const collections = [
      {
        id: 'album:bulk',
        title: 'Bulk',
        subtitle: 'Artist',
        songIds: initialSongs.map((s) => s.id)
      },
      { id: 'songs', title: 'Songs', subtitle: '', songIds: [1, 2] }
    ];
    const device = deltaPhone(initialSongs, collections);
    const store = await load();
    await store.open('delta-user');

    expect(device.openCalls).toEqual([
      { owner: 'https://music.example.com|delta-user', compact: true }
    ]);
    expect(device.libraryCalls).toHaveLength(0);
    expect(store.hasReady).toBe(false);
    expect(store.readyPickedSongIds).toEqual([]);

    for (let id = 1; id <= 50; id++) {
      device.completeSong(id, 1_000_000);
    }

    expect(device.libraryCalls).toHaveLength(0);
    expect(store.hasReady).toBe(true);
    expect(store.library.bytes).toBe(50_000_000);
    expect(store.library.version).toBe(51);
    expect(store.stateOf(1)).toBe('ready');
    expect(store.stateOf(50)).toBe('ready');
    expect(store.stateOf(51)).toBe('waiting');
    expect(store.readyPickedSongIds).toEqual([1, 2]);

    // Delta removal and waitsForWifi toggle also require zero library() calls.
    device.removeSongWithDelta(1);
    expect(device.libraryCalls).toHaveLength(0);
    expect(store.stateOf(1)).toBeNull();
    expect(store.readyPickedSongIds).toEqual([2]);

    device.setWaitsForWifi(true);
    expect(device.libraryCalls).toHaveLength(0);
    expect(store.waitsForWifi).toBe(true);
  });

  it('falls back to compact library() on legacy empty changed payloads', async () => {
    const device = deltaPhone(
      [{ id: 1, state: 'waiting', failure: null, bytes: 0, title: 'S1', artist: 'A', album: 'Al' }],
      [{ id: 'album:1', title: 'Al', subtitle: 'A', songIds: [1] }]
    );
    const store = await load();
    await store.open('legacy-user');

    const song1 = device.songsById.get(1)!;
    song1.state = 'ready';
    song1.bytes = 4_000_000;
    device.bumpVersionOnly();

    // Legacy iOS emits empty {} payload on "changed".
    device.emit({});
    await vi.waitFor(() => {
      expect(store.stateOf(1)).toBe('ready');
    });

    expect(device.libraryCalls).toEqual([{ compact: true }]);
    expect(store.library.bytes).toBe(4_000_000);
  });

  it('triggers one compact library() resync on missed or out-of-order baseVersion and restores parity', async () => {
    const device = deltaPhone(
      [
        { id: 1, state: 'waiting', failure: null, bytes: 0, title: 'S1', artist: 'A', album: 'Al' },
        { id: 2, state: 'waiting', failure: null, bytes: 0, title: 'S2', artist: 'A', album: 'Al' }
      ],
      [{ id: 'album:1', title: 'Al', subtitle: 'A', songIds: [1, 2] }]
    );
    const store = await load();
    await store.open('resync-user');

    // Apply v1 -> v2 normally.
    device.completeSong(1, 3_000_000);
    expect(device.libraryCalls).toHaveLength(0);
    expect(store.library.version).toBe(2);

    // Simulate a missed delta: store is at v2, device advances to v4 and emits baseVersion=3.
    const song2 = device.songsById.get(2)!;
    song2.state = 'ready';
    song2.bytes = 5_000_000;
    device.bumpVersionOnly(); // v3 (missed)
    const v4 = device.bumpVersionOnly(); // v4
    device.emit({
      version: v4,
      baseVersion: 3,
      fullSync: false,
      bytes: 8_000_000,
      waitsForWifi: false,
      songs: [{ ...song2 }],
      removedSongIds: []
    });

    await vi.waitFor(() => {
      expect(store.stateOf(2)).toBe('ready');
    });
    expect(device.libraryCalls).toEqual([{ compact: true }]);
    expect(store.library.bytes).toBe(8_000_000);
    expect(store.library.version).toBe(v4);

    // Subsequent in-order delta after resync works without another library() call.
    device.setWaitsForWifi(true);
    expect(device.libraryCalls).toHaveLength(1);
    expect(store.waitsForWifi).toBe(true);

    // fullSync: true also triggers a compact library() resync.
    device.emit({
      version: device.getVersion() + 1,
      baseVersion: device.getVersion(),
      fullSync: true,
      bytes: 8_000_000,
      waitsForWifi: true,
      songs: [],
      removedSongIds: []
    });
    await vi.waitFor(() => {
      expect(device.libraryCalls).toHaveLength(2);
    });
  });

  it('increments readyRevision only when songs enter or leave ready state', async () => {
    const device = deltaPhone(
      [
        { id: 1, state: 'waiting', failure: null, bytes: 0, title: 'S1', artist: 'A', album: 'Al' },
        { id: 2, state: 'waiting', failure: null, bytes: 0, title: 'S2', artist: 'A', album: 'Al' }
      ],
      [{ id: 'album:1', title: 'Al', subtitle: 'A', songIds: [1, 2] }]
    );
    const store = await load();
    await store.open('ready-rev-user');

    const baseRev = store.readyRevision;

    // waiting -> failed does not change ready set.
    device.failSong(2, 'network');
    expect(store.readyRevision).toBe(baseRev);

    // waitsForWifi toggle does not change ready set.
    device.setWaitsForWifi(true);
    expect(store.readyRevision).toBe(baseRev);

    // Byte-count update on a waiting song does not change ready set.
    const baseV1 = device.getVersion();
    const nextV1 = device.bumpVersionOnly();
    const song1 = device.songsById.get(1)!;
    song1.bytes = 512_000;
    device.emit({
      version: nextV1,
      baseVersion: baseV1,
      fullSync: false,
      bytes: 0,
      waitsForWifi: true,
      songs: [{ ...song1 }],
      removedSongIds: []
    });
    expect(store.readyRevision).toBe(baseRev);

    // waiting -> ready increments readyRevision.
    device.completeSong(1, 2_000_000);
    expect(store.readyRevision).toBe(baseRev + 1);

    // Cover arrival and byte-count update on an already-ready song do not increment readyRevision.
    const baseV2 = device.getVersion();
    const nextV2 = device.bumpVersionOnly();
    song1.bytes = 2_050_000;
    device.emit({
      version: nextV2,
      baseVersion: baseV2,
      fullSync: false,
      bytes: 2_050_000,
      waitsForWifi: true,
      songs: [{ ...song1, cover: 'capacitor://localhost/_capacitor_file_/cover-1.jpg' }],
      removedSongIds: []
    });
    expect(store.readyRevision).toBe(baseRev + 1);

    // Removing a non-ready (failed) song does not increment readyRevision.
    device.removeSongWithDelta(2);
    expect(store.readyRevision).toBe(baseRev + 1);

    // Removing a ready song increments readyRevision.
    device.removeSongWithDelta(1);
    expect(store.readyRevision).toBe(baseRev + 2);

    // Full applyLibrary sync with no ready-set change does not increment readyRevision.
    device.emit({
      version: device.getVersion() + 1,
      baseVersion: device.getVersion(),
      fullSync: true,
      bytes: 0,
      waitsForWifi: true,
      songs: [],
      removedSongIds: []
    });
    await vi.waitFor(() => {
      expect(device.libraryCalls).toHaveLength(1);
    });
    expect(store.readyRevision).toBe(baseRev + 2);
  });
});

describe('downloadsStore download policy and metered state', () => {
  it('defaults policy and skips native calls when older builds lack policy methods', async () => {
    const calls: string[] = [];
    phone(['Downloads', 'NativeAudio'], ['storage']);
    const cap = (
      window as unknown as {
        Capacitor: {
          nativePromise: (plugin: string, method: string, options: unknown) => Promise<unknown>;
        };
      }
    ).Capacitor;
    const orig = cap.nativePromise;
    cap.nativePromise = (plugin, method, options) => {
      calls.push(method);
      return orig(plugin, method, options);
    };

    const store = await load();
    expect(store.canSetPolicy).toBe(false);
    await store.open('legacy-policy-user');
    expect(store.policy).toEqual({ allowCellular: false, storageCapBytes: null });
    expect(calls).not.toContain('policy');

    await store.setPolicy({ allowCellular: true, storageCapBytes: 5 * 1024 ** 3 });
    expect(calls).not.toContain('setPolicy');
    expect(store.policy).toEqual({ allowCellular: false, storageCapBytes: null });
  });

  it('loads and updates download policy when supported and parses metered state', async () => {
    let storedPolicy: { allowCellular: boolean; storageCapBytes: number | null } = {
      allowCellular: true,
      storageCapBytes: 5 * 1024 ** 3
    };
    let metered = true;
    let waitsForWifi = false;
    let version = 1;
    let changed: (data: unknown) => void = () => {};
    const setPolicyCalls: unknown[] = [];

    vi.stubGlobal('location', new URL('https://music.example.com/overview'));
    vi.stubGlobal('document', { hidden: false, addEventListener: () => {} });
    vi.stubGlobal('window', {
      addEventListener: () => {},
      Capacitor: {
        isNativePlatform: () => true,
        getPlatform: () => 'ios',
        PluginHeaders: [
          {
            name: 'Downloads',
            methods: [{ name: 'storage' }, { name: 'policy' }, { name: 'setPolicy' }]
          },
          { name: 'NativeAudio', methods: [] }
        ],
        addListener: (plugin: string, _: string, handler: (data: unknown) => void) => {
          if (plugin === 'Downloads') changed = handler;
        },
        nativePromise: (plugin: string, method: string, options: Record<string, unknown>) => {
          if (plugin !== 'Downloads') return Promise.resolve(null);
          if (method === 'storage') return Promise.resolve({ compressed: true, freeBytes: 5000 });
          if (method === 'policy') return Promise.resolve({ ...storedPolicy });
          if (method === 'setPolicy') {
            setPolicyCalls.push(options);
            storedPolicy = {
              allowCellular:
                'allowCellular' in options
                  ? Boolean(options.allowCellular)
                  : storedPolicy.allowCellular,
              storageCapBytes:
                'storageCapBytes' in options
                  ? typeof options.storageCapBytes === 'number' && options.storageCapBytes > 0
                    ? options.storageCapBytes
                    : null
                  : storedPolicy.storageCapBytes
            };
            waitsForWifi = !storedPolicy.allowCellular && metered;
            return Promise.resolve({ ...storedPolicy });
          }
          return Promise.resolve({
            songs: [],
            collections: [],
            bytes: 0,
            waitsForWifi,
            metered,
            version
          });
        }
      }
    });

    const store = await load();
    expect(store.canSetPolicy).toBe(true);
    await store.open('policy-user');

    expect(store.policy).toEqual({ allowCellular: true, storageCapBytes: 5 * 1024 ** 3 });
    expect(store.metered).toBe(true);
    expect(store.waitsForWifi).toBe(false);

    // Updating allowCellular to false sends the partial patch to native.
    await store.setPolicy({ allowCellular: false });
    expect(setPolicyCalls).toEqual([{ allowCellular: false }]);
    expect(store.policy).toEqual({ allowCellular: false, storageCapBytes: 5 * 1024 ** 3 });

    // Delta event updates metered and waitsForWifi reactively.
    metered = true;
    waitsForWifi = true;
    version += 1;
    changed({
      version,
      baseVersion: version - 1,
      fullSync: false,
      bytes: 0,
      waitsForWifi: true,
      metered: true,
      songs: [],
      removedSongIds: []
    });
    expect(store.metered).toBe(true);
    expect(store.waitsForWifi).toBe(true);

    // Clearing storage cap sends 0 (unlimited) on the wire.
    await store.setPolicy({ storageCapBytes: null });
    expect(setPolicyCalls[1]).toEqual({ storageCapBytes: 0 });
    expect(store.policy.storageCapBytes).toBeNull();
  });
});
