import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';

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
  songs: { id: number; url: string; extension: string }[];
  append?: boolean;
}

/** The phone: keeps what it is asked to, and answers with what it has. */
function phone(plugins = ['Downloads', 'NativeAudio']) {
  const device = {
    songs: [] as {
      id: number;
      url: string;
      extension: string;
      state: string;
      failure?: string | null;
    }[],
    collections: [] as { id: string; title: string; songIds: number[] }[],
    owner: null as string | null,
    changed: () => {}
  };
  const answer = () => ({ ...structuredClone({ ...device, changed: null }), bytes: 0 });
  vi.stubGlobal('location', new URL('https://music.example.com/overview'));
  vi.stubGlobal('document', { hidden: false, addEventListener: () => {} });
  vi.stubGlobal('window', {
    addEventListener: () => {},
    Capacitor: {
      isNativePlatform: () => true,
      getPlatform: () => 'ios',
      PluginHeaders: plugins.map((name) => ({ name })),
      addListener: (plugin: string, _: string, handler: () => void) => {
        if (plugin === 'Downloads') device.changed = handler;
      },
      nativePromise: (plugin: string, method: string, options: Keep & { owner: string }) => {
        if (plugin !== 'Downloads') return Promise.resolve(null);
        if (method === 'open') device.owner = options.owner;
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
        if (method === 'removeAll') Object.assign(device, { songs: [], collections: [] });
        if (method === 'retryFailed') {
          for (const each of device.songs) {
            if (each.state === 'failed') {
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

  it('parses auth failures and retries failed downloads via retryFailed', async () => {
    const { finish } = phone();
    const store = await load();
    await store.open('me');
    const songs = [song(1), song(2)];
    await store.keep(album, songs);
    await finish(1, 'ready');
    await finish(2, 'failed', 'auth');

    expect(store.library.songs.get(2)).toEqual({ state: 'failed', failure: 'auth' });
    expect(store.statusOf(album.id, songs)).toEqual({ kind: 'partial', ready: 1, total: 2 });

    await store.retryFailed();
    expect(store.library.songs.get(2)).toEqual({ state: 'waiting', failure: null });
    expect(store.statusOf(album.id, songs)).toEqual({ kind: 'working', ready: 1, total: 2 });
  });
});
