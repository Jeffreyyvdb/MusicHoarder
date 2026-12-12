import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  canOpenOfflineDownloads,
  EMPTY_DOWNLOADS,
  hasReadyDownload,
  openOfflineDownloads,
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
    songs: new Map(states.map((state, index) => [index + 1, { state, failure: null }])),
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
