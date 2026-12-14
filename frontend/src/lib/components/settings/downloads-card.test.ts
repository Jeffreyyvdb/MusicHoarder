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
  it('shows failure summary and interactive Retry failed downloads row when failed > 0', () => {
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
    expect(body).toContain('Retry failed downloads');
    expect(body).toContain('<button');
  });

  it('omits Retry failed downloads row when no songs have failed', () => {
    mockLibrary = {
      songs: new Map([[1, entry('ready', null)]]),
      collections: [{ id: 'album:1', title: 'In Rainbows', subtitle: '', songIds: [1] }],
      bytes: 42_000_000,
      waitsForWifi: false
    };

    const { body } = render(DownloadsCard);
    expect(body).toContain('1 song');
    expect(body).not.toContain('Retry failed downloads');
  });

  it('offers no retry on an app build whose plugin cannot do it', () => {
    canRetryFailed = false;
    mockLibrary = {
      songs: new Map([[2, entry('failed', 'space')]]),
      collections: [],
      bytes: 0,
      waitsForWifi: false
    };

    const { body } = render(DownloadsCard);
    expect(body).toContain('could not be downloaded');
    expect(body).not.toContain('Retry failed downloads');
  });
});
