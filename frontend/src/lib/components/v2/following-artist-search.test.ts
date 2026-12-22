import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError, searchCatalogArtists, type CatalogArtist } from '#lib/api-client.ts';
import { liveAnnouncer, type LivePoliteness } from '#lib/stores/live-announcer.svelte.ts';
import {
  classifyFollowingSearchError,
  createFollowingArtistSearchRunner,
  FOLLOWING_SEARCH_DEBOUNCE_MS,
  FOLLOWING_SEARCH_FALLBACK_ERROR,
  type FollowingArtistSearchError
} from './following-artist-search.ts';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((_resolve, _reject) => {
    resolve = _resolve;
    reject = _reject;
  });
  return { promise, resolve, reject };
}

function makeArtist(id: string, name: string): CatalogArtist {
  return {
    id,
    name,
    pictureUrl: null,
    fans: 1200,
    albumCount: 5
  };
}

describe('searchCatalogArtists AbortSignal support', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('forwards the AbortSignal to fetch', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockResolvedValue(
      new Response(JSON.stringify({ artists: [makeArtist('1', 'Radiohead')] }), {
        status: 200,
        headers: { 'content-type': 'application/json' }
      })
    );
    vi.stubGlobal('fetch', fetchMock);

    const controller = new AbortController();
    const artists = await searchCatalogArtists('Radiohead', controller.signal);

    expect(artists).toHaveLength(1);
    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [, init] = fetchMock.mock.calls[0];
    expect(init?.signal).toBe(controller.signal);
  });
});

describe('classifyFollowingSearchError', () => {
  it('marks 503 provider_disabled responses as non-retryable and preserves the server message', () => {
    const serverMessage = 'Deezer artist discography provider is switched off in Settings.';
    const result = classifyFollowingSearchError(
      new ApiError(serverMessage, 'provider_disabled', 503)
    );
    expect(result).toEqual({
      message: serverMessage,
      retryable: false
    });
  });

  it('marks other ApiError responses as retryable with the server message', () => {
    const result = classifyFollowingSearchError(
      new ApiError('Upstream Deezer request timed out.', 'upstream_timeout', 504)
    );
    expect(result).toEqual({
      message: 'Upstream Deezer request timed out.',
      retryable: true
    });
  });

  it('falls back to the generic catalog search error message for non-Error failures', () => {
    expect(classifyFollowingSearchError(null)).toEqual({
      message: FOLLOWING_SEARCH_FALLBACK_ERROR,
      retryable: true
    });
    expect(classifyFollowingSearchError(new Error(''))).toEqual({
      message: FOLLOWING_SEARCH_FALLBACK_ERROR,
      retryable: true
    });
  });
});

describe('createFollowingArtistSearchRunner', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    liveAnnouncer.reset();
  });

  afterEach(() => {
    vi.useRealTimers();
    liveAnnouncer.reset();
  });

  function setup(search: (q: string, signal: AbortSignal) => Promise<CatalogArtist[]>) {
    let searching = false;
    let results: CatalogArtist[] = [];
    let searchError: FollowingArtistSearchError | null = null;
    const announcements: Array<{ message: string; politeness: LivePoliteness }> = [];

    const runner = createFollowingArtistSearchRunner({
      search,
      onSearchingChange: (next) => {
        searching = next;
      },
      onResultsChange: (next) => {
        results = next;
      },
      onErrorChange: (next) => {
        searchError = next;
      },
      onAnnounce: (message, politeness) => {
        announcements.push({ message, politeness });
        liveAnnouncer.announce(message, {
          politeness,
          channel: 'following-artist-search'
        });
      }
    });

    return {
      runner,
      get searching() {
        return searching;
      },
      get results() {
        return results;
      },
      get searchError() {
        return searchError;
      },
      announcements
    };
  }

  it('surfaces transient errors as retryable and announces assertively instead of missing artist', async () => {
    const search = vi.fn().mockRejectedValue(new Error('Network down'));
    const harness = setup(search);

    harness.runner.schedule('Radiohead');
    expect(harness.searching).toBe(true);
    expect(harness.searchError).toBeNull();

    await vi.advanceTimersByTimeAsync(FOLLOWING_SEARCH_DEBOUNCE_MS);

    expect(harness.searching).toBe(false);
    expect(harness.results).toEqual([]);
    expect(harness.searchError).toEqual({
      message: 'Network down',
      retryable: true
    });
    expect(harness.announcements).toEqual([{ message: 'Network down', politeness: 'assertive' }]);
    expect(liveAnnouncer.assertiveMessage).toBe('Network down');
    expect(liveAnnouncer.politeMessage).toBe('');
  });

  it('surfaces 503 provider_disabled as non-retryable with the server message and assertive announcement', async () => {
    const serverMessage = 'Deezer artist discography provider is switched off in Settings.';
    const search = vi.fn().mockRejectedValue(new ApiError(serverMessage, 'provider_disabled', 503));
    const harness = setup(search);

    harness.runner.schedule('Radiohead');
    await vi.advanceTimersByTimeAsync(FOLLOWING_SEARCH_DEBOUNCE_MS);

    expect(harness.searching).toBe(false);
    expect(harness.results).toEqual([]);
    expect(harness.searchError).toEqual({
      message: serverMessage,
      retryable: false
    });
    expect(harness.announcements).toEqual([{ message: serverMessage, politeness: 'assertive' }]);
    expect(liveAnnouncer.assertiveMessage).toBe(serverMessage);
  });

  it('re-executes on retry, clears stale searchError, and recovers with results', async () => {
    const radiohead = makeArtist('399', 'Radiohead');
    const search = vi
      .fn<(q: string, signal: AbortSignal) => Promise<CatalogArtist[]>>()
      .mockRejectedValueOnce(new Error('Temporary 502'))
      .mockResolvedValueOnce([radiohead]);
    const harness = setup(search);

    const cleanupFirst = harness.runner.schedule('Radiohead');
    await vi.advanceTimersByTimeAsync(FOLLOWING_SEARCH_DEBOUNCE_MS);

    expect(harness.searchError).toEqual({ message: 'Temporary 502', retryable: true });
    expect(harness.results).toEqual([]);

    cleanupFirst();
    harness.runner.schedule('Radiohead');
    expect(harness.searching).toBe(true);
    expect(harness.searchError).toBeNull();

    await vi.advanceTimersByTimeAsync(FOLLOWING_SEARCH_DEBOUNCE_MS);

    expect(search).toHaveBeenCalledTimes(2);
    expect(harness.searching).toBe(false);
    expect(harness.searchError).toBeNull();
    expect(harness.results).toEqual([radiohead]);
  });

  it('aborts in-flight requests and ignores late rejections on rapid typing or short queries', async () => {
    const first = deferred<CatalogArtist[]>();
    const second = deferred<CatalogArtist[]>();
    const signals: AbortSignal[] = [];

    const search = vi.fn((q: string, signal: AbortSignal) => {
      signals.push(signal);
      return q === 'Rad' ? first.promise : second.promise;
    });
    const harness = setup(search);

    const cleanupFirst = harness.runner.schedule('Rad');
    await vi.advanceTimersByTimeAsync(FOLLOWING_SEARCH_DEBOUNCE_MS);
    expect(signals).toHaveLength(1);
    expect(signals[0].aborted).toBe(false);

    // User types more characters before first request finishes.
    cleanupFirst();
    expect(signals[0].aborted).toBe(true);

    const cleanupSecond = harness.runner.schedule('Radiohead');
    first.reject(new DOMException('The operation was aborted.', 'AbortError'));
    await Promise.resolve();

    expect(harness.searchError).toBeNull();
    expect(harness.announcements).toEqual([]);

    // User clears query below 2 characters before second request finishes.
    await vi.advanceTimersByTimeAsync(FOLLOWING_SEARCH_DEBOUNCE_MS);
    expect(signals).toHaveLength(2);
    cleanupSecond();
    expect(signals[1].aborted).toBe(true);

    harness.runner.schedule('R');
    second.reject(new Error('Late network error after abort'));
    await Promise.resolve();

    expect(harness.searching).toBe(false);
    expect(harness.results).toEqual([]);
    expect(harness.searchError).toBeNull();
    expect(harness.announcements).toEqual([]);
  });

  it('announces missing artist politely on a successful empty response', async () => {
    const search = vi.fn().mockResolvedValue([]);
    const harness = setup(search);

    harness.runner.schedule('NoSuchArtistXYZ');
    await vi.advanceTimersByTimeAsync(FOLLOWING_SEARCH_DEBOUNCE_MS);

    expect(harness.searching).toBe(false);
    expect(harness.searchError).toBeNull();
    expect(harness.results).toEqual([]);
    expect(harness.announcements).toEqual([
      { message: 'No artist called “NoSuchArtistXYZ”.', politeness: 'polite' }
    ]);
    expect(liveAnnouncer.politeMessage).toBe('No artist called “NoSuchArtistXYZ”.');
    expect(liveAnnouncer.assertiveMessage).toBe('');
  });
});
