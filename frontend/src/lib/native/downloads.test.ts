import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  canOpenOfflineDownloads,
  EMPTY_DOWNLOADS,
  hasReadyDownload,
  openOfflineDownloads,
  parseDownloadDelta,
  parseDownloads,
  shouldShowOfflineDownloadsBanner,
  type DownloadLibrary
} from './downloads.ts';

afterEach(() => {
  vi.unstubAllGlobals();
});

function shellWithHeaders(
  headers: { name: string; methods?: { name: string }[] }[],
  nativePromise = vi.fn(() => Promise.resolve(undefined))
) {
  vi.stubGlobal('window', {
    Capacitor: {
      isNativePlatform: () => true,
      getPlatform: () => 'ios',
      PluginHeaders: headers,
      nativePromise,
      addListener: vi.fn()
    }
  });
  return nativePromise;
}

function libraryWithStates(states: ('waiting' | 'ready' | 'failed')[]): DownloadLibrary {
  return {
    songs: new Map(
      states.map((state, index) => [
        index + 1,
        { state, failure: null, bytes: null, title: '', artist: '', album: '' }
      ])
    ),
    collections: [],
    bytes: 0,
    waitsForWifi: false
  };
}

describe('Downloads.openOffline capability guard', () => {
  it('is false in a browser or when Downloads plugin lacks openOffline', () => {
    vi.stubGlobal('window', {});
    expect(canOpenOfflineDownloads()).toBe(false);

    shellWithHeaders([{ name: 'Downloads', methods: [{ name: 'library' }, { name: 'open' }] }]);
    expect(canOpenOfflineDownloads()).toBe(false);
  });

  it('is true only when Downloads lists openOffline in PluginHeaders', () => {
    shellWithHeaders([
      { name: 'Downloads', methods: [{ name: 'library' }, { name: 'openOffline' }] }
    ]);
    expect(canOpenOfflineDownloads()).toBe(true);
  });

  it('does not call nativePromise when openOffline is absent (prevents hanging promises)', async () => {
    const nativePromise = shellWithHeaders([{ name: 'Downloads', methods: [{ name: 'library' }] }]);
    await expect(openOfflineDownloads()).resolves.toBe(false);
    expect(nativePromise).not.toHaveBeenCalled();
  });

  it('calls Downloads.openOffline when available', async () => {
    const nativePromise = shellWithHeaders([
      { name: 'Downloads', methods: [{ name: 'library' }, { name: 'openOffline' }] }
    ]);
    await expect(openOfflineDownloads()).resolves.toBe(true);
    expect(nativePromise).toHaveBeenCalledWith('Downloads', 'openOffline', {});
  });
});

describe('offline Downloads banner visibility', () => {
  it('detects ready downloaded songs', () => {
    expect(hasReadyDownload(EMPTY_DOWNLOADS)).toBe(false);
    expect(hasReadyDownload(libraryWithStates(['waiting', 'failed']))).toBe(false);
    expect(hasReadyDownload(libraryWithStates(['waiting', 'ready']))).toBe(true);
  });

  it('shows only when offline, Downloads is available, openOffline is supported, and a ready song exists', () => {
    const readyLibrary = libraryWithStates(['ready']);
    const waitingLibrary = libraryWithStates(['waiting']);

    expect(
      shouldShowOfflineDownloadsBanner({
        offline: true,
        available: true,
        canOpenOffline: true,
        library: readyLibrary
      })
    ).toBe(true);

    // Dismissed when connectivity returns.
    expect(
      shouldShowOfflineDownloadsBanner({
        offline: false,
        available: true,
        canOpenOffline: true,
        library: readyLibrary
      })
    ).toBe(false);

    // Hidden when Downloads is unavailable or older native binary lacks openOffline.
    expect(
      shouldShowOfflineDownloadsBanner({
        offline: true,
        available: false,
        canOpenOffline: true,
        library: readyLibrary
      })
    ).toBe(false);
    expect(
      shouldShowOfflineDownloadsBanner({
        offline: true,
        available: true,
        canOpenOffline: false,
        library: readyLibrary
      })
    ).toBe(false);

    // Hidden when no song is ready yet.
    expect(
      shouldShowOfflineDownloadsBanner({
        offline: true,
        available: true,
        canOpenOffline: true,
        library: waitingLibrary
      })
    ).toBe(false);
  });
});

describe('parseDownloads', () => {
  it('parses additive per-song bytes and metadata alongside collection subtitles', () => {
    const lib = parseDownloads({
      songs: [
        {
          id: 1,
          state: 'ready',
          bytes: 32_500_000,
          title: 'Instant Crush',
          artist: 'Daft Punk',
          album: 'Random Access Memories'
        },
        {
          id: 2,
          state: 'failed',
          failure: 'space',
          bytes: 0,
          title: 'Touch',
          artist: 'Daft Punk',
          album: 'Random Access Memories'
        }
      ],
      collections: [
        {
          id: 'album:daft-punk::random-access-memories',
          title: 'Random Access Memories',
          subtitle: 'Daft Punk',
          songIds: [1, 2]
        }
      ],
      bytes: 32_500_000,
      waitsForWifi: true
    });

    expect(lib.bytes).toBe(32_500_000);
    expect(lib.waitsForWifi).toBe(true);
    expect(lib.songs.get(1)).toEqual({
      state: 'ready',
      failure: null,
      bytes: 32_500_000,
      title: 'Instant Crush',
      artist: 'Daft Punk',
      album: 'Random Access Memories'
    });
    expect(lib.songs.get(2)).toEqual({
      state: 'failed',
      failure: 'space',
      bytes: 0,
      title: 'Touch',
      artist: 'Daft Punk',
      album: 'Random Access Memories'
    });
    expect(lib.collections).toEqual([
      {
        id: 'album:daft-punk::random-access-memories',
        title: 'Random Access Memories',
        subtitle: 'Daft Punk',
        songIds: [1, 2]
      }
    ]);
  });

  it('leaves song bytes as null when an older iOS build omits them', () => {
    const lib = parseDownloads({
      songs: [{ id: 7, state: 'ready' }],
      collections: [{ id: 'songs', title: 'Songs', songIds: [7] }],
      bytes: 12_000_000
    });

    expect(lib.songs.get(7)).toEqual({
      state: 'ready',
      failure: null,
      bytes: null,
      title: '',
      artist: '',
      album: ''
    });
    expect(lib.collections[0]).toEqual({
      id: 'songs',
      title: 'Songs',
      subtitle: '',
      songIds: [7]
    });
    expect(lib.version).toBeUndefined();
  });

  it('parses monotonic version when reported by native plugin', () => {
    const lib = parseDownloads({
      songs: [],
      collections: [],
      bytes: 0,
      waitsForWifi: false,
      version: 42
    });
    expect(lib.version).toBe(42);
  });
});

describe('parseDownloadDelta', () => {
  it('returns null for legacy empty payloads or missing version fields', () => {
    expect(parseDownloadDelta(undefined)).toBeNull();
    expect(parseDownloadDelta(null)).toBeNull();
    expect(parseDownloadDelta({})).toBeNull();
    expect(parseDownloadDelta({ version: 5 })).toBeNull();
    expect(parseDownloadDelta({ baseVersion: 4 })).toBeNull();
    expect(parseDownloadDelta({ version: -1, baseVersion: 0 })).toBeNull();
    expect(parseDownloadDelta({ version: 1.5, baseVersion: 1 })).toBeNull();
  });

  it('parses a coalesced delta payload with changed songs, removals, and optional collections', () => {
    const delta = parseDownloadDelta({
      version: 12,
      baseVersion: 10,
      fullSync: false,
      bytes: 45_000_000,
      waitsForWifi: true,
      songs: [
        {
          id: 3,
          state: 'ready',
          bytes: 15_000_000,
          title: 'Song 3',
          artist: 'Artist',
          album: 'Album'
        },
        {
          id: 4,
          state: 'failed',
          failure: 'network',
          bytes: 0,
          title: 'Song 4',
          artist: 'Artist',
          album: 'Album'
        }
      ],
      removedSongIds: [9, 'ignored', 10]
    });

    expect(delta).not.toBeNull();
    expect(delta?.version).toBe(12);
    expect(delta?.baseVersion).toBe(10);
    expect(delta?.fullSync).toBe(false);
    expect(delta?.bytes).toBe(45_000_000);
    expect(delta?.waitsForWifi).toBe(true);
    expect(delta?.collections).toBeNull();
    expect(delta?.removedSongIds).toEqual([9, 10]);
    expect(delta?.songs.get(3)).toEqual({
      state: 'ready',
      failure: null,
      bytes: 15_000_000,
      title: 'Song 3',
      artist: 'Artist',
      album: 'Album'
    });
    expect(delta?.songs.get(4)).toMatchObject({ state: 'failed', failure: 'network' });
  });

  it('parses fullSync and collections when present', () => {
    const delta = parseDownloadDelta({
      version: 2,
      baseVersion: 1,
      fullSync: true,
      bytes: 0,
      waitsForWifi: false,
      songs: [],
      removedSongIds: [],
      collections: [{ id: 'album:1', title: 'A', subtitle: 'B', songIds: [1, 2] }]
    });
    expect(delta?.fullSync).toBe(true);
    expect(delta?.collections).toEqual([
      { id: 'album:1', title: 'A', subtitle: 'B', songIds: [1, 2] }
    ]);
  });
});
