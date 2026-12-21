import { flushSync } from 'svelte';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';
import {
  buildDownloadedSongsItem,
  queryLibraryItems,
  type LibraryCollectionItem,
  type LibraryFilter
} from '#lib/library-feed.ts';
import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
import { CHIP_KEYS, CHIP_PREDICATES, createTrackListView } from '#lib/track-list-view.svelte.ts';

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));

const TICKS = 50;
const COLLECTION_COUNT = 500;
const TRACK_COUNT = 5000;

function makeSongs(count: number): ApiSong[] {
  return Array.from({ length: count }, (_, idx) => {
    const id = idx + 1;
    return {
      id,
      fileName: `${id}.flac`,
      sourcePath: `/src/${id}.flac`,
      extension: '.flac',
      fileSizeBytes: 10_000_000,
      durationSeconds: 200,
      title: `Track ${id}`,
      artist: `Artist ${id % 100}`,
      albumArtist: `Artist ${id % 100}`,
      album: `Album ${id % COLLECTION_COUNT}`,
      originKind: id % 3 === 0 ? 'Scanned' : 'Downloaded',
      originSource: id % 5 === 0 ? 'DirectUrl' : 'Wishlist',
      isBuilt: true,
      hasSyncedLyrics: id % 4 === 0,
      hasMusicVideo: id % 7 === 0,
      likedAtUtc: id % 6 === 0 ? '2026-01-01T00:00:00Z' : null,
      spotifyLikedAtUtc: id % 8 === 0 ? '2026-01-02T00:00:00Z' : null,
      addedAtUtc: '2026-01-01T00:00:00Z',
      lastPlayedAtUtc: null,
      playCount: 0
    } as ApiSong;
  });
}

function makeCollections(count: number): LibraryCollectionItem[] {
  return Array.from({ length: count }, (_, idx) => ({
    kind: 'album',
    id: `album:${idx + 1}`,
    title: `Album ${String(count - idx).padStart(4, '0')}`,
    subtitle: `Album · Artist ${idx % 100}`,
    href: `/library?album=${idx + 1}`,
    isSynced: false,
    hasLocal: idx % 2 === 0,
    lastPlayedAtMs: 0,
    addedAtMs: 1_700_000_000_000 - idx * 1000,
    searchTerms: [`album ${idx + 1}`, `artist ${idx % 100}`],
    album: {} as Extract<LibraryCollectionItem, { kind: 'album' }>['album']
  }));
}

function setupPhone() {
  const device = {
    songs: [] as { id: number; state: string; failure: null; bytes: number }[],
    collections: [] as { id: string; title: string; subtitle: string; songIds: number[] }[],
    changed: () => {}
  };
  vi.stubGlobal('location', new URL('https://music.example.com/library'));
  vi.stubGlobal('document', { hidden: false, addEventListener: () => {} });
  vi.stubGlobal('window', {
    addEventListener: () => {},
    Capacitor: {
      isNativePlatform: () => true,
      getPlatform: () => 'ios',
      PluginHeaders: [{ name: 'Downloads' }, { name: 'NativeAudio' }],
      addListener: (plugin: string, _: string, handler: () => void) => {
        if (plugin === 'Downloads') device.changed = handler;
      },
      nativePromise: (plugin: string, method: string, options: Record<string, unknown>) => {
        if (plugin !== 'Downloads') return Promise.resolve(null);
        if (method === 'keep') {
          const collection = options.collection as { id: string; title: string; subtitle: string };
          const songs = options.songs as { id: number }[];
          for (const s of songs) {
            if (!device.songs.some((d) => d.id === s.id)) {
              device.songs.push({ id: s.id, state: 'waiting', failure: null, bytes: 0 });
            }
          }
          device.collections = [
            ...device.collections.filter((c) => c.id !== collection.id),
            {
              id: collection.id,
              title: collection.title,
              subtitle: collection.subtitle ?? '',
              songIds: songs.map((s) => s.id)
            }
          ];
        }
        if (method === 'removeAll') {
          device.songs = [];
          device.collections = [];
        }
        return Promise.resolve({
          songs: device.songs.map((s) => ({ ...s })),
          collections: device.collections.map((c) => ({ ...c, songIds: [...c.songIds] })),
          bytes: device.songs.reduce((sum, s) => sum + (s.state === 'ready' ? s.bytes : 0), 0),
          waitsForWifi: false
        });
      }
    }
  });
  return {
    tickReady: async (id: number) => {
      const target = device.songs.find((s) => s.id === id);
      if (target) {
        target.state = 'ready';
        target.bytes = 10_000_000;
      }
      device.changed();
      await new Promise<void>((resolve) => setTimeout(resolve, 0));
    }
  };
}

afterEach(async () => {
  await downloadsStore.forget();
  vi.unstubAllGlobals();
});

describe('downloads reactivity benchmark (K=50, M=500, N=5000)', () => {
  it('runs zero library sorts and zero non-download chip predicate re-evaluations across 50 download ticks', async () => {
    const { tickReady } = setupPhone();
    await downloadsStore.open('bench-user');

    const songs = makeSongs(TRACK_COUNT);
    const songsById = new Map(songs.map((s) => [s.id, s]));
    const collections = makeCollections(COLLECTION_COUNT);
    const queuedSongs = songs.slice(0, TICKS);

    await downloadsStore.keep(
      { id: 'album:1', title: 'Album 1', subtitle: 'Artist 1', artwork: null },
      queuedSongs
    );

    const origPredicates = { ...CHIP_PREDICATES };
    const counter = { nonDownloadPredicateCalls: 0 };
    const wrapPredicate =
      (orig: (s: ApiSong) => boolean) =>
      (s: ApiSong): boolean => {
        counter.nonDownloadPredicateCalls += 1;
        return orig(s);
      };
    for (const key of CHIP_KEYS) {
      if (key === 'downloaded') continue;
      CHIP_PREDICATES[key] = wrapPredicate(origPredicates[key]);
    }

    const listView = createTrackListView({
      songs: () => songs,
      searchQuery: () => '',
      chips: () => [],
      isDownloaded: (s) => downloadsStore.downloadedSongIds.has(s.id)
    });

    const effectiveFilter: LibraryFilter | null = null;
    let queriedRuns = 0;
    let downloadedSongsRebuilds = 0;
    const cleanup = $effect.root(() => {
      const hasDownloaded = $derived(
        downloadsStore.available &&
          (downloadsStore.downloadedCollectionIds.size > 0 ||
            downloadsStore.downloadedSongIds.size > 0)
      );
      const downloadedCollectionIds = $derived(
        hasDownloaded && effectiveFilter === 'downloaded'
          ? downloadsStore.downloadedCollectionIds
          : undefined
      );
      const downloadedSongsItem = $derived.by(() => {
        if (!hasDownloaded || (effectiveFilter !== 'downloaded' && effectiveFilter !== 'local')) {
          return null;
        }
        const ready = downloadsStore.readyPickedSongIds;
        if (ready.length === 0) return null;
        return buildDownloadedSongsItem(ready, songsById);
      });
      const queriedItems = $derived(
        queryLibraryItems(
          downloadedSongsItem ? [...collections, downloadedSongsItem] : collections,
          {
            filter: effectiveFilter,
            sort: 'alphabetical',
            query: '',
            downloadedCollectionIds
          }
        )
      );
      const downloadedSongs = $derived.by(() => {
        downloadedSongsRebuilds += 1;
        const ids = downloadsStore.downloadedSongIds;
        const list: ApiSong[] = [];
        for (const id of ids) {
          const s = songsById.get(id);
          if (s) list.push(s);
        }
        return list;
      });
      $effect(() => {
        void queriedItems.length;
        queriedRuns += 1;
      });
      $effect(() => {
        void downloadedSongs.length;
        for (const key of CHIP_KEYS) void listView.countFor(key);
      });
    });

    try {
      flushSync();
      queriedRuns = 0;
      downloadedSongsRebuilds = 0;
      counter.nonDownloadPredicateCalls = 0;

      const start = performance.now();
      for (let i = 1; i <= TICKS; i++) {
        await tickReady(i);
        flushSync();
      }
      const elapsedMs = performance.now() - start;

      console.log(
        `[BENCH POST-FIX] elapsed=${elapsedMs.toFixed(2)}ms queriedRuns=${queriedRuns} downloadedSongsRebuilds=${downloadedSongsRebuilds} nonDownloadPredicateCalls=${counter.nonDownloadPredicateCalls}`
      );

      expect(queriedRuns).toBe(0);
      expect(downloadedSongsRebuilds).toBe(0);
      expect(counter.nonDownloadPredicateCalls).toBe(0);
    } finally {
      cleanup();
      Object.assign(CHIP_PREDICATES, origPredicates);
    }
  });

  it('applies 50 coalesced delta ticks on 5,000 downloaded tracks and 500 collections with zero library() calls', async () => {
    let version = 1;
    let libraryCalls = 0;
    let changed: (data: unknown) => void = () => {};

    const deviceSongs = Array.from({ length: TRACK_COUNT }, (_, idx) => ({
      id: idx + 1,
      state: 'waiting' as 'waiting' | 'ready' | 'failed',
      failure: null as null,
      bytes: 0,
      title: `Track ${idx + 1}`,
      artist: `Artist ${(idx + 1) % 100}`,
      album: `Album ${(idx + 1) % COLLECTION_COUNT}`
    }));
    const deviceCollections = Array.from({ length: COLLECTION_COUNT }, (_, idx) => ({
      id: `album:${idx + 1}`,
      title: `Album ${idx + 1}`,
      subtitle: `Artist ${idx % 100}`,
      songIds: Array.from({ length: 10 }, (_, j) => idx * 10 + j + 1)
    }));

    vi.stubGlobal('location', new URL('https://music.example.com/library'));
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
        nativePromise: (plugin: string, method: string) => {
          if (plugin !== 'Downloads') return Promise.resolve(null);
          if (method === 'library') libraryCalls += 1;
          if (method === 'removeAll') {
            return Promise.resolve({
              songs: [],
              collections: [],
              bytes: 0,
              waitsForWifi: false,
              version: ++version
            });
          }
          return Promise.resolve({
            songs: deviceSongs,
            collections: deviceCollections,
            bytes: 0,
            waitsForWifi: false,
            version
          });
        }
      }
    });

    vi.resetModules();
    const { downloadsStore: deltaStore } = await import('#lib/stores/downloads.svelte.ts');
    await deltaStore.open('delta-bench-user', { force: true });
    expect(libraryCalls).toBe(0);

    let readyBytes = 0;
    const deltaStart = performance.now();
    for (let i = 0; i < TICKS; i++) {
      const target = deviceSongs[i];
      target.state = 'ready';
      target.bytes = 10_000_000;
      readyBytes += target.bytes;
      const baseVersion = version;
      version += 1;
      changed({
        version,
        baseVersion,
        fullSync: false,
        bytes: readyBytes,
        waitsForWifi: false,
        songs: [{ ...target }],
        removedSongIds: []
      });
      flushSync();
    }
    const deltaElapsedMs = performance.now() - deltaStart;

    console.log(
      `[BENCH DELTA-PUSH N=${TRACK_COUNT} M=${COLLECTION_COUNT} K=${TICKS}] elapsed=${deltaElapsedMs.toFixed(2)}ms libraryCalls=${libraryCalls}`
    );

    expect(libraryCalls).toBe(0);
    expect(deltaStore.library.bytes).toBe(TICKS * 10_000_000);
    expect(deltaStore.stateOf(1)).toBe('ready');
    expect(deltaStore.stateOf(TICKS)).toBe('ready');
    expect(deltaStore.stateOf(TICKS + 1)).toBe('waiting');
  });
});
