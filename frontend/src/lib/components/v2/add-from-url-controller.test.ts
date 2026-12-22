import { describe, expect, it, vi } from 'vitest';
import {
  ApiError,
  type AddWishlistSourceResult,
  type DiscoverResolveResult,
  type ImportResolveResult,
  type ImportTrackPayload,
  type ImportTrackResult,
  type SettingsResponse
} from '#lib/api-client.ts';
import {
  createAddFromUrlController,
  type AddFromUrlControllerDeps,
  type ImportError
} from './add-from-url-controller.ts';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function makeTrack(overrides: Partial<ImportResolveResult> = {}): ImportResolveResult {
  return {
    source: 'spotify',
    title: 'Track One',
    artist: 'Artist One',
    album: 'Album One',
    durationMs: 210_000,
    coverUrl: 'https://example.com/cover.jpg',
    spotifyTrackId: 'sp-1',
    isrc: 'US1234567890',
    sourceUrl: 'https://open.spotify.com/track/1',
    ...overrides
  };
}

function makePlaylist(overrides: Partial<DiscoverResolveResult> = {}): DiscoverResolveResult {
  return {
    provider: 'spotify',
    playlistId: 'pl-1',
    title: 'Playlist One',
    coverUrl: null,
    trackCount: 12,
    subscribed: false,
    ...overrides
  };
}

function makeSubscribeResult(
  overrides: Partial<AddWishlistSourceResult> = {}
): AddWishlistSourceResult {
  return {
    sourceId: 42,
    queued: true,
    ...overrides
  };
}

function makeImportResult(overrides: Partial<ImportTrackResult> = {}): ImportTrackResult {
  return {
    wishlistItemId: 7,
    jobStarted: true,
    jobId: 'job-1',
    ...overrides
  };
}

function makeSettings(enabled: boolean): Pick<SettingsResponse, 'downloads'> {
  return {
    downloads: {
      enabled,
      autoDownload: enabled,
      albumCompletion: false,
      releaseStagedSources: false,
      autoDownloadMusicVideos: false
    }
  };
}

function createHarness(overrides: Partial<AddFromUrlControllerDeps> = {}) {
  const state = {
    url: '',
    resolving: false,
    resolved: null as ImportResolveResult | null,
    title: '',
    artist: '',
    album: '',
    error: null as ImportError | null,
    submitting: false,
    done: null as string | null,
    downloadVideo: false,
    playlist: null as DiscoverResolveResult | null,
    subscribing: false,
    downloadsEnabled: null as boolean | null,
    admin: true
  };

  const onPlaylistSubscribed = vi.fn<AddFromUrlControllerDeps['onPlaylistSubscribed']>();
  const notifyWishlistActivity = vi.fn<AddFromUrlControllerDeps['notifyWishlistActivity']>();
  const resolveImportUrl = vi.fn<AddFromUrlControllerDeps['resolveImportUrl']>();
  const resolveDiscoverUrl = vi.fn<AddFromUrlControllerDeps['resolveDiscoverUrl']>();
  const subscribeToResolvedPlaylist =
    vi.fn<AddFromUrlControllerDeps['subscribeToResolvedPlaylist']>();
  const importTrack = vi.fn<AddFromUrlControllerDeps['importTrack']>();
  const fetchSettings = vi.fn<AddFromUrlControllerDeps['fetchSettings']>();

  const controller = createAddFromUrlController({
    getUrl: () => state.url,
    setUrl: (value) => {
      state.url = value;
    },
    setResolving: (value) => {
      state.resolving = value;
    },
    getResolved: () => state.resolved,
    setResolved: (value) => {
      state.resolved = value;
    },
    getTitle: () => state.title,
    setTitle: (value) => {
      state.title = value;
    },
    getArtist: () => state.artist,
    setArtist: (value) => {
      state.artist = value;
    },
    getAlbum: () => state.album,
    setAlbum: (value) => {
      state.album = value;
    },
    setError: (value) => {
      state.error = value;
    },
    setSubmitting: (value) => {
      state.submitting = value;
    },
    setDone: (value) => {
      state.done = value;
    },
    getDownloadVideo: () => state.downloadVideo,
    setDownloadVideo: (value) => {
      state.downloadVideo = value;
    },
    getPlaylist: () => state.playlist,
    setPlaylist: (value) => {
      state.playlist = value;
    },
    setSubscribing: (value) => {
      state.subscribing = value;
    },
    getDownloadsEnabled: () => state.downloadsEnabled,
    setDownloadsEnabled: (value) => {
      state.downloadsEnabled = value;
    },
    isAdmin: () => state.admin,
    onPlaylistSubscribed,
    notifyWishlistActivity,
    resolveImportUrl,
    resolveDiscoverUrl,
    subscribeToResolvedPlaylist,
    importTrack,
    fetchSettings,
    ...overrides
  });

  return {
    state,
    controller,
    mocks: {
      onPlaylistSubscribed,
      notifyWishlistActivity,
      resolveImportUrl,
      resolveDiscoverUrl,
      subscribeToResolvedPlaylist,
      importTrack,
      fetchSettings
    }
  };
}

describe('createAddFromUrlController', () => {
  it('discards a stale resolve response after closing the sheet', async () => {
    const req = deferred<ImportResolveResult>();
    const { state, controller, mocks } = createHarness();
    mocks.resolveImportUrl.mockReturnValueOnce(req.promise);

    state.url = 'https://open.spotify.com/track/1';
    const pending = controller.resolve();
    expect(state.resolving).toBe(true);

    // Sheet closes while resolve is in flight.
    controller.reset();
    expect(state.resolving).toBe(false);
    expect(state.url).toBe('');

    req.resolve(makeTrack({ title: 'Stale Track', artist: 'Stale Artist', album: 'Stale Album' }));
    await pending;

    expect(state.resolved).toBeNull();
    expect(state.title).toBe('');
    expect(state.artist).toBe('');
    expect(state.album).toBe('');
    expect(state.error).toBeNull();
    expect(state.resolving).toBe(false);
  });

  it('discards stale playlist fallback and inner errors when closed during resolve', async () => {
    const importReq = deferred<ImportResolveResult>();
    const { state, controller, mocks } = createHarness();
    mocks.resolveImportUrl.mockReturnValueOnce(importReq.promise);

    state.url = 'https://open.spotify.com/playlist/1';
    const pending = controller.resolve();
    controller.reset();

    importReq.reject(new ApiError('Playlist link', 'playlist_link', 400));
    await pending;

    // Must not start resolveDiscoverUrl after close invalidated the request.
    expect(mocks.resolveDiscoverUrl).not.toHaveBeenCalled();
    expect(state.playlist).toBeNull();
    expect(state.error).toBeNull();

    // Now test closing during the second await (resolveDiscoverUrl).
    const discoverReq = deferred<DiscoverResolveResult>();
    mocks.resolveImportUrl.mockRejectedValueOnce(
      new ApiError('Playlist link', 'playlist_link', 400)
    );
    mocks.resolveDiscoverUrl.mockReturnValueOnce(discoverReq.promise);

    state.url = 'https://open.spotify.com/playlist/2';
    const secondPending = controller.resolve();
    await Promise.resolve();
    expect(mocks.resolveDiscoverUrl).toHaveBeenCalledTimes(1);

    controller.reset();
    discoverReq.resolve(makePlaylist({ title: 'Stale Playlist' }));
    await secondPending;

    expect(state.playlist).toBeNull();
    expect(state.error).toBeNull();
    expect(state.resolving).toBe(false);
  });

  it('keeps the newer request state when reopened with a new URL before the old resolve settles', async () => {
    const firstReq = deferred<ImportResolveResult>();
    const secondReq = deferred<ImportResolveResult>();
    const { state, controller, mocks } = createHarness();
    mocks.resolveImportUrl
      .mockReturnValueOnce(firstReq.promise)
      .mockReturnValueOnce(secondReq.promise);

    state.url = 'https://open.spotify.com/track/old';
    const firstPending = controller.resolve();
    expect(state.resolving).toBe(true);

    // Close and reopen with a fresh URL.
    controller.reset();
    state.url = 'https://youtu.be/new-video';
    const secondPending = controller.resolve();
    expect(state.resolving).toBe(true);

    // Old resolve fails late — must not clear the new spinner or paint an error.
    firstReq.reject(new Error('Old request timed out'));
    await firstPending;
    expect(state.resolving).toBe(true);
    expect(state.error).toBeNull();
    expect(state.resolved).toBeNull();

    const freshTrack = makeTrack({
      source: 'youtube',
      title: 'Fresh Video',
      artist: 'Fresh Channel',
      album: null
    });
    secondReq.resolve(freshTrack);
    await secondPending;

    expect(state.resolving).toBe(false);
    expect(state.resolved).toEqual(freshTrack);
    expect(state.title).toBe('Fresh Video');
    expect(state.artist).toBe('Fresh Channel');
    expect(state.album).toBe('Fresh Video');
    expect(state.downloadVideo).toBe(true);
    expect(state.error).toBeNull();
  });

  it('suppresses stale onSubscribe UI mutations and callback while still notifying wishlist activity', async () => {
    const subReq = deferred<AddWishlistSourceResult>();
    const { state, controller, mocks } = createHarness();
    mocks.subscribeToResolvedPlaylist.mockReturnValueOnce(subReq.promise);

    state.playlist = makePlaylist({ title: 'Roadtrip' });
    const pending = controller.subscribe();
    expect(state.subscribing).toBe(true);

    // User closes sheet after the subscribe request was already dispatched.
    controller.reset();
    expect(state.subscribing).toBe(false);
    expect(state.playlist).toBeNull();

    subReq.resolve(makeSubscribeResult());
    await pending;

    // Server mutation succeeded, so wishlist polling should still be notified.
    expect(mocks.notifyWishlistActivity).toHaveBeenCalledTimes(1);
    // Dialog state and caller callback must stay untouched.
    expect(mocks.onPlaylistSubscribed).not.toHaveBeenCalled();
    expect(state.playlist).toBeNull();
    expect(state.done).toBeNull();
    expect(state.error).toBeNull();
    expect(state.subscribing).toBe(false);
  });

  it('suppresses stale onConfirm state writes while still notifying wishlist activity', async () => {
    const importReq = deferred<ImportTrackResult>();
    const { state, controller, mocks } = createHarness();
    mocks.importTrack.mockReturnValueOnce(importReq.promise);

    state.resolved = makeTrack();
    state.url = 'https://open.spotify.com/track/1';
    state.title = 'Edited Title';
    state.artist = 'Edited Artist';
    state.album = 'Edited Album';

    const pending = controller.confirm();
    expect(state.submitting).toBe(true);
    expect(mocks.importTrack).toHaveBeenCalledWith(
      expect.objectContaining<Partial<ImportTrackPayload>>({
        title: 'Edited Title',
        artist: 'Edited Artist',
        album: 'Edited Album'
      })
    );

    // User closes and reopens with a new URL before importTrack resolves.
    controller.reset();
    state.url = 'https://open.spotify.com/track/2';
    state.title = 'Next Draft';

    importReq.resolve(makeImportResult({ jobStarted: true }));
    await pending;

    // Server mutation succeeded, so wishlist polling should still be notified.
    expect(mocks.notifyWishlistActivity).toHaveBeenCalledTimes(1);
    // Reopened form fields must not be wiped or overwritten by the stale confirmation.
    expect(state.done).toBeNull();
    expect(state.url).toBe('https://open.spotify.com/track/2');
    expect(state.title).toBe('Next Draft');
    expect(state.error).toBeNull();
    expect(state.submitting).toBe(false);
  });

  it('suppresses stale onSubscribe and onConfirm errors without clobbering active spinners', async () => {
    const subReq = deferred<AddWishlistSourceResult>();
    const resolveReq = deferred<ImportResolveResult>();
    const { state, controller, mocks } = createHarness();
    mocks.subscribeToResolvedPlaylist.mockReturnValueOnce(subReq.promise);
    mocks.resolveImportUrl.mockReturnValueOnce(resolveReq.promise);

    state.playlist = makePlaylist();
    const subPending = controller.subscribe();

    controller.reset();
    state.url = 'https://open.spotify.com/track/next';
    const resolvePending = controller.resolve();

    subReq.reject(new Error('Stale subscribe error'));
    await subPending;

    expect(mocks.notifyWishlistActivity).not.toHaveBeenCalled();
    expect(state.error).toBeNull();
    expect(state.resolving).toBe(true);

    resolveReq.resolve(makeTrack());
    await resolvePending;
    expect(state.resolving).toBe(false);
  });

  it('deduplicates concurrent fetchSettings calls and caches responses arriving after close', async () => {
    const settingsReq = deferred<Pick<SettingsResponse, 'downloads'>>();
    const { state, controller, mocks } = createHarness();
    mocks.fetchSettings.mockReturnValueOnce(settingsReq.promise);

    const firstOpen = controller.ensureSettingsLoaded();
    // Close and reopen while the first settings request is still in flight.
    controller.reset();
    const secondOpen = controller.ensureSettingsLoaded();
    expect(mocks.fetchSettings).toHaveBeenCalledTimes(1);

    // Close again before fetchSettings resolves — valid response should still cache.
    controller.reset();
    settingsReq.resolve(makeSettings(true));
    await Promise.all([firstOpen, secondOpen]);

    expect(state.downloadsEnabled).toBe(true);

    // Subsequent open must reuse the cached setting without fetching again.
    await controller.ensureSettingsLoaded();
    expect(mocks.fetchSettings).toHaveBeenCalledTimes(1);
  });

  it('retries fetchSettings on a future open after a transient failure', async () => {
    const { state, controller, mocks } = createHarness();
    mocks.fetchSettings
      .mockRejectedValueOnce(new Error('503 Service Unavailable'))
      .mockResolvedValueOnce(makeSettings(true));

    await controller.ensureSettingsLoaded();
    expect(state.downloadsEnabled).toBeNull();
    expect(mocks.fetchSettings).toHaveBeenCalledTimes(1);

    // Next open retries because settingsLoaded was not latched on failure.
    await controller.ensureSettingsLoaded();
    expect(state.downloadsEnabled).toBe(true);
    expect(mocks.fetchSettings).toHaveBeenCalledTimes(2);

    // Once loaded, further opens do not refetch.
    await controller.ensureSettingsLoaded();
    expect(mocks.fetchSettings).toHaveBeenCalledTimes(2);
  });
});
