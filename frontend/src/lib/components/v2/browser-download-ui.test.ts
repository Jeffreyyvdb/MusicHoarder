import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';
import type { BrowserDownloadOptions, BrowserDownloadResult } from '#lib/browser-download.ts';
import type { RowAction } from '#lib/components/ui/row-action-menu/index.ts';

let mockNativeAvailable = false;
let mockOnline = true;
let mockDownloadsEnabled: boolean | undefined = true;
let capturedGroups: RowAction[][] = [];

const { downloadWithPreflightMock } = vi.hoisted(() => ({
  downloadWithPreflightMock: vi.fn<
    (url: string, options?: BrowserDownloadOptions) => Promise<BrowserDownloadResult>
  >(async () => ({
    ok: true,
    metadata: {
      fileName: '04 - Radiohead - Weird Fishes.flac',
      trackCount: 1,
      byteSize: 12_000_000
    }
  }))
}));

vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('$app/state', () => ({
  page: {
    get data() {
      return {
        user: {
          email: 'user@example.com',
          isAdmin: false,
          capabilities: [],
          downloadsEnabled: mockDownloadsEnabled
        }
      };
    }
  }
}));
vi.mock('@lucide/svelte', () => {
  const Icon = () => {};
  return {
    ArrowDownToLine: Icon,
    Disc3: Icon,
    Flag: Icon,
    Heart: Icon,
    HeartOff: Icon,
    Info: Icon,
    ListEnd: Icon,
    ListMinus: Icon,
    ListPlus: Icon,
    ListStart: Icon,
    Loader2: Icon,
    Mic2: Icon,
    Play: Icon,
    Share: Icon,
    Trash2: Icon
  };
});
vi.mock('#lib/browser-download.ts', async (importOriginal) => {
  const actual = await importOriginal<typeof import('#lib/browser-download.ts')>();
  return {
    ...actual,
    downloadWithPreflight: downloadWithPreflightMock
  };
});
vi.mock('#lib/components/LazyOverlay.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/ui/row-action-menu/index.ts', () => ({
  RowActionMenuShell: (_renderer: unknown, props: { groups: RowAction[][] }) => {
    capturedGroups = props.groups;
  }
}));
vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    get available() {
      return mockNativeAvailable;
    },
    stateOf: () => null,
    keepSong: vi.fn(),
    removeSong: vi.fn(),
    sizeOf: () => 0,
    library: { songs: new Map(), collections: [], bytes: 0, waitsForWifi: false }
  }
}));
vi.mock('#lib/stores/offline.svelte.ts', () => ({
  offlineStore: {
    get canMutate() {
      return mockOnline;
    },
    canPlay: () => true
  }
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: {
    likedAtOf: () => null,
    toggleLike: vi.fn()
  }
}));
vi.mock('#lib/stores/share-sheet.svelte.ts', () => ({
  shareSheet: { show: vi.fn() },
  shareSongTarget: vi.fn()
}));
vi.mock('#lib/stores/song-detail.svelte.ts', () => ({
  songDetail: { open: vi.fn() }
}));
vi.mock('#lib/queue/queue-actions.ts', () => ({ queueSong: vi.fn() }));

import TrackRowMenu from '#lib/components/v2/TrackRowMenu.svelte';

const song = {
  id: 42,
  fileName: '04 Weird Fishes.flac',
  title: 'Weird Fishes/Arpeggi',
  artist: 'Radiohead',
  albumArtist: 'Radiohead',
  album: 'In Rainbows',
  fileSizeBytes: 12_000_000,
  originKind: null
} as ApiSong;

beforeEach(() => {
  mockNativeAvailable = false;
  mockOnline = true;
  mockDownloadsEnabled = true;
  capturedGroups = [];
  downloadWithPreflightMock.mockClear();
});

describe('TrackRowMenu browser file download action', () => {
  it('shows Download file when online in a browser with downloadsEnabled and runs pre-flight download', () => {
    void render(TrackRowMenu, { props: { song, onplay: vi.fn() } }).body;

    const action = capturedGroups.flat().find((item) => item.label === 'Download file');
    expect(action).toBeDefined();

    action?.run();
    expect(downloadWithPreflightMock).toHaveBeenCalledExactlyOnceWith(
      '/api/mh/songs/42/download',
      expect.objectContaining({
        kind: 'song',
        label: 'Weird Fishes/Arpeggi'
      })
    );
  });

  it('hides Download file when server disables downloads', () => {
    mockDownloadsEnabled = false;
    void render(TrackRowMenu, { props: { song, onplay: vi.fn() } }).body;

    expect(capturedGroups.flat().some((item) => item.label === 'Download file')).toBe(false);
  });

  it('hides Download file when offline', () => {
    mockOnline = false;
    void render(TrackRowMenu, { props: { song, onplay: vi.fn() } }).body;

    expect(capturedGroups.flat().some((item) => item.label === 'Download file')).toBe(false);
  });

  it('keeps native offline Download separate when downloadsStore.available is true', () => {
    mockNativeAvailable = true;
    void render(TrackRowMenu, { props: { song, onplay: vi.fn() } }).body;

    const labels = capturedGroups.flat().map((item) => item.label);
    expect(labels).toContain('Download');
    expect(labels).not.toContain('Download file');
  });
});
