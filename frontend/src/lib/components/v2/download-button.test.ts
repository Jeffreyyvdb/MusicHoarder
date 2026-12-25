import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';
import { DOWNLOAD_RING_CIRCUMFERENCE } from '#lib/download-status.ts';
import type { DownloadFailure, DownloadLibrary } from '#lib/native/downloads.ts';

let mockLibrary: DownloadLibrary = {
  songs: new Map(),
  collections: [],
  bytes: 0,
  waitsForWifi: false
};

vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/components/ui/bottom-sheet/index.ts', () => {
  const PassThrough = (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  };
  return { Root: PassThrough, Action: PassThrough };
});
vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    get available() {
      return true;
    },
    get library() {
      return mockLibrary;
    },
    get downloadedCollectionIds(): ReadonlySet<string> {
      return new Set(mockLibrary.collections.map((c) => c.id));
    },
    get downloadedSongIds(): ReadonlySet<number> {
      return new Set(mockLibrary.songs.keys());
    },
    get readyPickedSongIds(): readonly number[] {
      return [];
    },
    get hasReady(): boolean {
      for (const song of mockLibrary.songs.values()) {
        if (song.state === 'ready') return true;
      }
      return false;
    },
    get waitsForWifi(): boolean {
      return mockLibrary.waitsForWifi;
    },
    sizeOf: () => 184_000_000,
    statusOf: (collectionId: string, songs: readonly ApiSong[]) => {
      const kept = mockLibrary.collections.find((c) => c.id === collectionId);
      if (!kept) return { kind: 'none' as const };
      const named = new Set(kept.songIds);
      let ready = 0;
      let waiting = 0;
      for (const { id } of songs) {
        const state = named.has(id) ? mockLibrary.songs.get(id)?.state : undefined;
        if (state === 'ready') ready += 1;
        else if (state === 'waiting') waiting += 1;
      }
      const total = songs.length;
      if (waiting > 0) return { kind: 'working' as const, ready, total };
      return ready === total
        ? { kind: 'ready' as const }
        : { kind: 'partial' as const, ready, total };
    },
    keep: vi.fn(),
    remove: vi.fn(),
    removeSong: vi.fn(),
    freeBytes: vi.fn(async () => null)
  }
}));

import {
  clearUnavailableSongs,
  collectionRemovalCopy,
  filterRetryableSongs,
  shouldConfirmCollectionRemoval
} from '#lib/components/v2/download-recovery.ts';
import DownloadButton from '#lib/components/v2/DownloadButton.svelte';

const collection = { id: 'album:1', title: 'In Rainbows', subtitle: 'Radiohead', artwork: null };
const songs = [1, 2, 3, 4].map(
  (id) => ({ id, title: `Song ${id}`, fileSizeBytes: 1000 }) as ApiSong
);

function setLibrary(
  entries: {
    id: number;
    state: 'waiting' | 'ready' | 'failed';
    failure?: DownloadFailure | null;
  }[],
  waitsForWifi = false,
  songIds = entries.map((e) => e.id)
) {
  mockLibrary = {
    songs: new Map(
      entries.map((e) => [
        e.id,
        {
          state: e.state,
          failure: e.failure ?? null,
          bytes: null,
          title: '',
          artist: '',
          album: ''
        }
      ])
    ),
    collections:
      songIds.length > 0
        ? [{ id: collection.id, title: collection.title, subtitle: '', songIds }]
        : [],
    bytes: 0,
    waitsForWifi
  };
}

beforeEach(() => {
  mockLibrary = { songs: new Map(), collections: [], bytes: 0, waitsForWifi: false };
});

describe('DownloadButton', () => {
  it('renders distinct Wi-Fi-waiting state when working with waitsForWifi', () => {
    setLibrary(
      [
        { id: 1, state: 'ready' },
        { id: 2, state: 'waiting' },
        { id: 3, state: 'waiting' },
        { id: 4, state: 'waiting' }
      ],
      true
    );
    const { body } = render(DownloadButton, { props: { collection, songs } });
    expect(body).toContain('data-download-state="waiting-wifi"');
    expect(body).toContain('Waiting for Wi-Fi, 1 of 4 songs');
    expect(body).toContain('Your phone is on cellular data.');
  });

  it('renders a determinate circular progress ring reflecting ready / total during active download', () => {
    setLibrary(
      [
        { id: 1, state: 'ready' },
        { id: 2, state: 'ready' },
        { id: 3, state: 'waiting' },
        { id: 4, state: 'waiting' }
      ],
      false
    );
    const { body } = render(DownloadButton, { props: { collection, songs } });
    expect(body).toContain('data-download-state="downloading"');
    expect(body).toContain('Downloading, 2 of 4 songs');
    expect(body).toContain(`stroke-dashoffset="${DOWNLOAD_RING_CIRCUMFERENCE * 0.5}"`);
  });

  it('renders error-styled partial state with plain-language failure label', () => {
    setLibrary([
      { id: 1, state: 'ready' },
      { id: 2, state: 'ready' },
      { id: 3, state: 'failed', failure: 'space' },
      { id: 4, state: 'failed', failure: 'auth' }
    ]);
    const { body } = render(DownloadButton, { props: { collection, songs } });
    expect(body).toContain('data-download-state="partial-error"');
    expect(body).toContain('Not enough space on this phone, 2 of 4 songs downloaded');
    expect(body).toContain('bg-warning');
    expect(body).toContain('text-black');
    expect(body).not.toContain('text-white');
  });

  it('renders update state when partial has newly added unfetched songs and no failures', () => {
    setLibrary(
      [
        { id: 1, state: 'ready' },
        { id: 2, state: 'ready' }
      ],
      false,
      [1, 2]
    );
    const { body } = render(DownloadButton, { props: { collection, songs } });
    expect(body).toContain('data-download-state="partial-update"');
    expect(body).toContain('Download the missing 2 songs');
  });

  it('renders ready state when all songs are downloaded', () => {
    setLibrary([
      { id: 1, state: 'ready' },
      { id: 2, state: 'ready' },
      { id: 3, state: 'ready' },
      { id: 4, state: 'ready' }
    ]);
    const { body } = render(DownloadButton, { props: { collection, songs } });
    expect(body).toContain('data-download-state="ready"');
    expect(body).toContain('In Rainbows is downloaded');
  });

  it('renders Clear unavailable songs and hides Retry when all failures are gone', () => {
    setLibrary([
      { id: 1, state: 'ready' },
      { id: 2, state: 'ready' },
      { id: 3, state: 'failed', failure: 'gone' },
      { id: 4, state: 'failed', failure: 'gone' }
    ]);
    const { body } = render(DownloadButton, { props: { collection, songs } });
    expect(body).toContain('Clear unavailable songs');
    expect(body).not.toContain('Retry ');
  });

  it('counts only retryable songs in Retry button and offers Clear unavailable for mixed failures', () => {
    setLibrary([
      { id: 1, state: 'ready' },
      { id: 2, state: 'failed', failure: 'network' },
      { id: 3, state: 'failed', failure: 'gone' },
      { id: 4, state: 'failed', failure: 'gone' }
    ]);
    const { body } = render(DownloadButton, { props: { collection, songs } });
    expect(body).toContain('Retry 1 failed song');
    expect(body).not.toContain('Retry 3 failed');
    expect(body).toContain('Clear 2 unavailable songs');
  });

  it('gates Stop/Remove download confirmation on status.ready > 0', () => {
    expect(shouldConfirmCollectionRemoval({ kind: 'none' })).toBe(false);
    expect(shouldConfirmCollectionRemoval({ kind: 'working', ready: 0, total: 4 })).toBe(false);
    expect(shouldConfirmCollectionRemoval({ kind: 'partial', ready: 0, total: 4 })).toBe(false);
    expect(shouldConfirmCollectionRemoval({ kind: 'working', ready: 2, total: 4 })).toBe(true);
    expect(shouldConfirmCollectionRemoval({ kind: 'partial', ready: 1, total: 4 })).toBe(true);
    expect(shouldConfirmCollectionRemoval({ kind: 'ready' })).toBe(true);
  });

  it('formats removal confirmation copy with downloaded song count and bytes', () => {
    const workingCopy = collectionRemovalCopy({
      title: 'In Rainbows',
      statusKind: 'working',
      readyCount: 2,
      readyBytes: 42 * 1024 ** 2
    });
    expect(workingCopy.title).toBe('Stop download and remove 2 songs?');
    expect(workingCopy.description).toContain('2 songs');
    expect(workingCopy.description).toContain('42 MB');
    expect(workingCopy.description).toContain('from this phone');
    expect(workingCopy.confirmLabel).toBe('Stop & remove');

    const partialCopy = collectionRemovalCopy({
      title: 'In Rainbows',
      statusKind: 'partial',
      readyCount: 1,
      readyBytes: 0
    });
    expect(partialCopy.title).toBe('Remove 1 song?');
    expect(partialCopy.description).toContain('1 song');
    expect(partialCopy.description).not.toContain('0 B');
    expect(partialCopy.confirmLabel).toBe('Remove');
  });

  it('filters gone songs out on retry and clears only gone songs via removeSong', async () => {
    expect(filterRetryableSongs(songs, [3, 4]).map((song) => song.id)).toEqual([1, 2]);

    const removed: number[] = [];
    await clearUnavailableSongs([3, 4], async (id) => {
      removed.push(id);
    });
    expect(removed).toEqual([3, 4]);
  });
});
