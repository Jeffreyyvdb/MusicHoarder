import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';
import { summarizeLibraryFailures } from '#lib/download-status.ts';
import type { DownloadFailure, DownloadLibrary, DownloadState } from '#lib/native/downloads.ts';

let mockLibrary: DownloadLibrary = {
  songs: new Map(),
  collections: [],
  bytes: 0,
  waitsForWifi: false
};

let canRetryFailed = true;

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('#lib/components/v2/PageToolbarV2.svelte', () => ({ default: () => {} }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { albums: [], songsById: new Map(), ensureLoaded: vi.fn() }
}));
vi.mock('#lib/stores/playlists.svelte.ts', () => ({
  playlistsStore: { playlists: [], revalidate: vi.fn() }
}));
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
    get canRetryFailed() {
      return canRetryFailed;
    },
    retryFailed: vi.fn(),
    removeAll: vi.fn(),
    remove: vi.fn(),
    removeSong: vi.fn(),
    freeBytes: vi.fn(async () => null),
    sizeOf: () => 0
  }
}));

import {
  clearUnavailableSongs,
  executeLibraryRetry,
  retryLibraryFailures
} from '#lib/components/v2/download-recovery.ts';
import DownloadsV2 from '#lib/components/v2/DownloadsV2.svelte';

const entry = (state: DownloadState, failure: DownloadFailure | null) => ({
  state,
  failure,
  bytes: null,
  title: '',
  artist: '',
  album: ''
});

beforeEach(() => {
  canRetryFailed = true;
  mockLibrary = { songs: new Map(), collections: [], bytes: 0, waitsForWifi: false };
});

describe('DownloadsV2', () => {
  const withSongs = (...songs: ReturnType<typeof entry>[]) => {
    mockLibrary = {
      songs: new Map(songs.map((song, i) => [i + 1, song])),
      collections: [
        { id: 'album:1', title: 'In Rainbows', subtitle: '', songIds: songs.map((_, i) => i + 1) }
      ],
      bytes: 42_000_000,
      waitsForWifi: false
    };
    return () => render(DownloadsV2).body;
  };

  it('lists what is here, with no status when everything arrived', () => {
    const body = withSongs(entry('ready', null))();
    expect(body).toContain('In Rainbows');
    expect(body).toContain('Remove In Rainbows from downloads');
    expect(body).not.toContain('<progress');
    expect(body).not.toContain('Try again');
    expect(body).not.toContain('Sign in again');
  });

  it('shows progress while downloading, and the wait for Wi-Fi in its place', () => {
    const page = withSongs(entry('ready', null), entry('waiting', null), entry('waiting', null));
    expect(page()).toContain('Downloading 2 songs');
    expect(page()).toMatch(/<progress[^>]*value="1"[^>]*max="3"/);
    mockLibrary = { ...mockLibrary, waitsForWifi: true };
    expect(page()).toContain('Waiting for Wi-Fi');
    expect(page()).not.toContain('Downloading 2 songs');
  });

  it('explains a failure once and offers to try again', () => {
    const body = withSongs(entry('failed', 'network'), entry('failed', 'network'))();
    expect(body.match(/Connection interrupted/g)).toHaveLength(1);
    expect(body).toContain('Try again');
    expect(body).not.toContain('Sign in again');
  });

  it('asks for the sign-in before anything else can be retried', () => {
    const body = withSongs(entry('failed', 'auth'), entry('failed', 'network'))();
    expect(body).toMatch(/<button[^>]*>[^<]*(<!--[^>]*-->)*\s*Sign in again/);
    expect(body).not.toContain('Try again');
  });

  it('offers no retry on an app build that cannot', () => {
    canRetryFailed = false;
    const body = withSongs(entry('failed', 'space'))();
    expect(body).toContain('Not enough space');
    expect(body).not.toContain('Try again');
    expect(body).not.toContain('Check space');
  });

  it('offers Clear unavailable songs instead of Try again when all failures are gone', () => {
    const body = withSongs(
      entry('ready', null),
      entry('failed', 'gone'),
      entry('failed', 'gone')
    )();
    expect(body).toContain('No longer available');
    expect(body).toContain('Clear unavailable songs');
    expect(body).not.toContain('Try again');
    expect(body).not.toContain('Retry');
  });

  it('shows space-checked retry and secondary Clear unavailable for mixed space and gone failures', () => {
    const body = withSongs(
      entry('failed', 'space'),
      entry('failed', 'space'),
      entry('failed', 'space'),
      entry('failed', 'gone'),
      entry('failed', 'gone')
    )();
    expect(body).toContain('Check space &amp; retry 3 songs');
    expect(body).toContain('Clear 2 unavailable songs');
  });

  it('opens DownloadSizeSheet when space failure is present or retry plan exceeds free space', async () => {
    const songsById = new Map<number, ApiSong>([
      [1, { id: 1, title: 'Song 1', fileSizeBytes: 50_000_000 } as ApiSong],
      [2, { id: 2, title: 'Song 2', fileSizeBytes: 50_000_000 } as ApiSong]
    ]);
    const spaceLibrary: DownloadLibrary = {
      songs: new Map([
        [1, entry('failed', 'space')],
        [2, entry('failed', 'gone')]
      ]),
      collections: [{ id: 'album:1', title: 'In Rainbows', subtitle: '', songIds: [1, 2] }],
      bytes: 0,
      waitsForWifi: false
    };

    const openSizeSheet = vi.fn();
    const removeSong = vi.fn(async () => {});
    const retryFailed = vi.fn(async () => {});

    await retryLibraryFailures({
      failureSummary: summarizeLibraryFailures(spaceLibrary),
      library: spaceLibrary,
      songsById,
      freeBytes: async () => 500_000_000,
      sizeOf: (songs) => songs.length * 50_000_000,
      removeSong,
      retryFailed,
      openSizeSheet
    });

    expect(openSizeSheet).toHaveBeenCalledTimes(1);
    expect(openSizeSheet).toHaveBeenCalledWith({
      plan: { songs: [songsById.get(1)], bytes: 50_000_000 },
      freeBytes: 500_000_000,
      goneSongIds: [2]
    });
    expect(retryFailed).not.toHaveBeenCalled();

    // Also opens DownloadSizeSheet on network failure when freeBytes is insufficient.
    const lowSpaceLibrary: DownloadLibrary = {
      songs: new Map([[1, entry('failed', 'network')]]),
      collections: [{ id: 'album:1', title: 'In Rainbows', subtitle: '', songIds: [1] }],
      bytes: 0,
      waitsForWifi: false
    };
    const openLowSpaceSheet = vi.fn();
    await retryLibraryFailures({
      failureSummary: summarizeLibraryFailures(lowSpaceLibrary),
      library: lowSpaceLibrary,
      songsById,
      freeBytes: async () => 10_000_000,
      sizeOf: (songs) => songs.length * 50_000_000,
      removeSong,
      retryFailed,
      openSizeSheet: openLowSpaceSheet
    });
    expect(openLowSpaceSheet).toHaveBeenCalledTimes(1);
    expect(retryFailed).not.toHaveBeenCalled();
  });

  it('removes gone songs before calling retryFailed when space is sufficient', async () => {
    const songsById = new Map<number, ApiSong>([
      [1, { id: 1, title: 'Song 1', fileSizeBytes: 10_000_000 } as ApiSong],
      [2, { id: 2, title: 'Song 2', fileSizeBytes: 10_000_000 } as ApiSong],
      [3, { id: 3, title: 'Song 3', fileSizeBytes: 10_000_000 } as ApiSong]
    ]);
    const mixedLibrary: DownloadLibrary = {
      songs: new Map([
        [1, entry('ready', null)],
        [2, entry('failed', 'network')],
        [3, entry('failed', 'gone')]
      ]),
      collections: [{ id: 'album:1', title: 'In Rainbows', subtitle: '', songIds: [1, 2, 3] }],
      bytes: 10_000_000,
      waitsForWifi: false
    };

    const callOrder: string[] = [];
    const openSizeSheet = vi.fn();
    await retryLibraryFailures({
      failureSummary: summarizeLibraryFailures(mixedLibrary),
      library: mixedLibrary,
      songsById,
      freeBytes: async () => 500_000_000,
      sizeOf: (songs) => songs.length * 10_000_000,
      removeSong: async (id) => {
        callOrder.push(`removeSong:${id}`);
      },
      retryFailed: async () => {
        callOrder.push('retryFailed');
      },
      openSizeSheet
    });

    expect(openSizeSheet).not.toHaveBeenCalled();
    expect(callOrder).toEqual(['removeSong:3', 'retryFailed']);

    // Confirming from DownloadSizeSheet also removes gone songs before calling retryFailed.
    const sheetOrder: string[] = [];
    await executeLibraryRetry({
      goneSongIds: [3],
      songsById,
      removeSong: async (id) => {
        sheetOrder.push(`removeSong:${id}`);
      },
      retryFailed: async () => {
        sheetOrder.push('retryFailed');
      }
    });
    expect(sheetOrder).toEqual(['removeSong:3', 'retryFailed']);

    // Clear unavailable songs leaves ready songs untouched.
    const cleared: number[] = [];
    await clearUnavailableSongs([3], async (id) => {
      cleared.push(id);
    });
    expect(cleared).toEqual([3]);
  });

  it('announces the download status on each collection row icon', () => {
    const statusIconTag = (html: string) => {
      const rowMatch = html.match(/<li[^>]*data-mh-download-row="album:1"[^>]*>([\s\S]*?)<\/li>/);
      expect(rowMatch).not.toBeNull();
      const linkMatch = rowMatch![1].match(/<a\b[^>]*>([\s\S]*?)<\/a>/);
      expect(linkMatch).not.toBeNull();
      const svgMatch = linkMatch![1].match(/<svg\b[^>]*role="img"[^>]*>/);
      expect(svgMatch).not.toBeNull();
      return svgMatch![0];
    };

    const readyIcon = statusIconTag(withSongs(entry('ready', null))());
    expect(readyIcon).toContain('aria-label="Downloaded"');
    expect(readyIcon).not.toContain('aria-hidden="true"');

    const waitingPage = withSongs(entry('ready', null), entry('waiting', null));
    const waitingIcon = statusIconTag(waitingPage());
    expect(waitingIcon).toContain('aria-label="Downloading"');
    expect(waitingIcon).not.toContain('aria-hidden="true"');

    mockLibrary = { ...mockLibrary, waitsForWifi: true };
    const wifiIcon = statusIconTag(waitingPage());
    expect(wifiIcon).toContain('aria-label="Waiting for Wi-Fi to download"');
    expect(wifiIcon).not.toContain('aria-hidden="true"');

    const failedIcon = statusIconTag(withSongs(entry('ready', null), entry('failed', 'network'))());
    expect(failedIcon).toContain('aria-label="Not fully downloaded"');
    expect(failedIcon).not.toContain('aria-hidden="true"');
  });
});
