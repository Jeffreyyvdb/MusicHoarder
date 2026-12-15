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

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));

const song = (id: number, over: Partial<ApiSong> = {}) =>
  ({
    id,
    fileName: `${id}.flac`,
    extension: '.flac',
    fileSizeBytes: 1000,
    title: `Song ${id}`,
    artist: 'Artist',
    album: 'Album',
    durationSeconds: 200,
    ...over
  }) as ApiSong;

function makeAlbumItem(id: string, title: string): LibraryCollectionItem {
  return {
    kind: 'album',
    id,
    title,
    subtitle: 'Album · Artist',
    href: `/library?album=${id}`,
    isSynced: false,
    hasLocal: false,
    lastPlayedAtMs: 0,
    addedAtMs: 1_700_000_000_000,
    searchTerms: [title.toLowerCase(), 'artist'],
    album: {} as Extract<LibraryCollectionItem, { kind: 'album' }>['album']
  };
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
          const append = options.append === true;
          for (const s of songs) {
            if (!device.songs.some((d) => d.id === s.id)) {
              device.songs.push({ id: s.id, state: 'waiting', failure: null, bytes: 0 });
            }
          }
          const prev = append
            ? (device.collections.find((c) => c.id === collection.id)?.songIds ?? [])
            : [];
          device.collections = [
            ...device.collections.filter((c) => c.id !== collection.id),
            {
              id: collection.id,
              title: collection.title,
              subtitle: collection.subtitle ?? '',
              songIds: [...prev, ...songs.map((s) => s.id)]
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

describe('YourLibraryV2 download slice reactivity', () => {
  it('does not change downloadedCollectionIds/downloadedSongsItem or re-run queryLibraryItems on album progress ticks', async () => {
    const { tickReady } = setupPhone();
    await downloadsStore.open('library-user');

    const albumSongs = [song(1), song(2), song(3), song(4), song(5)];
    const localPickedSong = song(99, { originKind: 'Scanned' });
    const songsById = new Map<number, ApiSong>(
      [...albumSongs, localPickedSong].map((s) => [s.id, s])
    );
    const feedItems = [makeAlbumItem('album:1', 'In Rainbows'), makeAlbumItem('album:2', 'Kid A')];

    await downloadsStore.keep(
      { id: 'album:1', title: 'In Rainbows', subtitle: 'Radiohead', artwork: null },
      albumSongs
    );

    let effectiveFilter = $state<LibraryFilter | null>(null);
    let queryCalls = 0;
    const observed: {
      collectionIds: ReadonlySet<string> | undefined;
      downloadedSongsItem: ReturnType<typeof buildDownloadedSongsItem> | null;
      queriedItems: LibraryCollectionItem[];
    } = {
      collectionIds: undefined,
      downloadedSongsItem: null,
      queriedItems: []
    };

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
      const queriedItems = $derived.by(() => {
        queryCalls += 1;
        return queryLibraryItems(
          downloadedSongsItem ? [...feedItems, downloadedSongsItem] : feedItems,
          {
            filter: effectiveFilter,
            sort: 'alphabetical',
            query: '',
            downloadedCollectionIds
          }
        );
      });

      $effect(() => {
        observed.collectionIds = downloadedCollectionIds;
        observed.downloadedSongsItem = downloadedSongsItem;
        observed.queriedItems = queriedItems;
      });
    });

    try {
      // 1. With effectiveFilter === null: album progress ticks trigger 0 queryLibraryItems re-runs.
      flushSync();
      expect(queryCalls).toBe(1);
      expect(observed.collectionIds).toBeUndefined();
      expect(observed.downloadedSongsItem).toBeNull();
      const initialNullItems = observed.queriedItems;

      await tickReady(1);
      await tickReady(2);
      flushSync();
      expect(queryCalls).toBe(1);
      expect(observed.collectionIds).toBeUndefined();
      expect(observed.downloadedSongsItem).toBeNull();
      expect(observed.queriedItems).toBe(initialNullItems);

      // 2. With effectiveFilter === 'downloaded': album progress ticks keep references & 0 re-runs.
      effectiveFilter = 'downloaded';
      flushSync();
      expect(queryCalls).toBe(2);
      const downloadedSetRef = observed.collectionIds;
      const downloadedItemRef = observed.downloadedSongsItem;
      expect(downloadedSetRef?.has('album:1')).toBe(true);
      expect(observed.queriedItems.map((item) => item.id)).toEqual(['album:1']);

      await tickReady(3);
      await tickReady(4);
      await tickReady(5);
      flushSync();
      expect(queryCalls).toBe(2);
      expect(observed.collectionIds).toBe(downloadedSetRef);
      expect(observed.downloadedSongsItem).toBe(downloadedItemRef);

      // 3. With effectiveFilter === 'local': ready picked local song builds downloadedSongsItem.
      effectiveFilter = 'local';
      flushSync();
      expect(observed.downloadedSongsItem).toBeNull();

      await downloadsStore.keepSong(localPickedSong);
      flushSync();
      expect(observed.downloadedSongsItem).toBeNull();

      await tickReady(localPickedSong.id);
      flushSync();
      expect(observed.downloadedSongsItem).not.toBeNull();
      expect(observed.downloadedSongsItem?.hasLocal).toBe(true);
      expect(observed.queriedItems.map((item) => item.id)).toEqual(['virtual:downloaded-songs']);
    } finally {
      cleanup();
    }
  });
});
