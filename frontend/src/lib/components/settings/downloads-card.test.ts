import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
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
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { albums: [], songsById: new Map() }
}));
vi.mock('#lib/stores/playlists.svelte.ts', () => ({ playlistsStore: { playlists: [] } }));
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
    sizeOf: () => 0
  }
}));

import DownloadsCard from '#lib/components/settings/DownloadsCard.svelte';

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

describe('DownloadsCard', () => {
  it('shows failure summary and Sign in again row when only auth failures exist', () => {
    mockLibrary = {
      songs: new Map([
        [1, entry('ready', null)],
        [2, entry('failed', 'auth')],
        [3, entry('failed', 'auth')]
      ]),
      collections: [{ id: 'album:1', title: 'In Rainbows', subtitle: '', songIds: [1, 2, 3] }],
      bytes: 42_000_000,
      waitsForWifi: false
    };

    const { body } = render(DownloadsCard);
    expect(body).toContain('2 songs could not be downloaded');
    expect(body).toContain('Session expired — sign in again');
    expect(body).toContain('Sign in again');
    expect(body).not.toContain('Retry failed downloads');
    expect(body).toContain('<button');
  });

  it('shows Retry failed downloads row when only non-auth failures exist', () => {
    mockLibrary = {
      songs: new Map([
        [1, entry('ready', null)],
        [2, entry('failed', 'network')]
      ]),
      collections: [{ id: 'album:1', title: 'In Rainbows', subtitle: '', songIds: [1, 2] }],
      bytes: 42_000_000,
      waitsForWifi: false
    };

    const { body } = render(DownloadsCard);
    expect(body).toContain('1 song could not be downloaded');
    expect(body).toContain('Retry failed downloads');
    expect(body).not.toContain('Sign in again');
  });

  it('shows both Sign in again and Retry failed downloads when auth and non-auth failures coexist', () => {
    mockLibrary = {
      songs: new Map([
        [1, entry('ready', null)],
        [2, entry('failed', 'auth')],
        [3, entry('failed', 'network')]
      ]),
      collections: [{ id: 'album:1', title: 'In Rainbows', subtitle: '', songIds: [1, 2, 3] }],
      bytes: 42_000_000,
      waitsForWifi: false
    };

    const { body } = render(DownloadsCard);
    expect(body).toContain('Sign in again');
    expect(body).toContain('Retry failed downloads');
  });

  it('omits recovery rows when no songs have failed', () => {
    mockLibrary = {
      songs: new Map([[1, entry('ready', null)]]),
      collections: [{ id: 'album:1', title: 'In Rainbows', subtitle: '', songIds: [1] }],
      bytes: 42_000_000,
      waitsForWifi: false
    };

    const { body } = render(DownloadsCard);
    expect(body).toContain('1 song');
    expect(body).not.toContain('Sign in again');
    expect(body).not.toContain('Retry failed downloads');
  });

  it('offers Sign in again for auth failures but no retry on an app build whose plugin cannot retryFailed', () => {
    canRetryFailed = false;
    mockLibrary = {
      songs: new Map([
        [2, entry('failed', 'space')],
        [3, entry('failed', 'auth')]
      ]),
      collections: [],
      bytes: 0,
      waitsForWifi: false
    };

    const { body } = render(DownloadsCard);
    expect(body).toContain('could not be downloaded');
    expect(body).toContain('Sign in again');
    expect(body).not.toContain('Retry failed downloads');
  });

  it('renders Offline mode, Download lyrics, and Download music videos toggles when supported', () => {
    vi.stubGlobal('window', {
      Capacitor: {
        isNativePlatform: () => true,
        getPlatform: () => 'ios',
        PluginHeaders: [{ name: 'Downloads', methods: [{ name: 'offlineLibrary' }] }]
      }
    });
    try {
      const { body } = render(DownloadsCard);
      expect(body).toContain('Offline mode');
      expect(body).toContain('Download lyrics');
      expect(body).toContain('Download music videos');
    } finally {
      vi.unstubAllGlobals();
    }
  });
});
