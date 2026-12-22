import { flushSync } from 'svelte';
import { describe, expect, it, vi } from 'vitest';
import {
  createAsyncResource,
  createKeyedAsyncCache,
  formatAsyncError
} from '#lib/async-resource.svelte.ts';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

async function flushMicrotasks(): Promise<void> {
  await Promise.resolve();
  await Promise.resolve();
  flushSync();
}

describe('createAsyncResource', () => {
  it('transitions idle -> loading -> ready on success', async () => {
    const req = deferred<string[]>();
    const resource = createAsyncResource(() => req.promise);

    expect(resource.status).toBe('idle');
    expect(resource.isIdle).toBe(true);
    expect(resource.data).toBeUndefined();
    expect(resource.error).toBeNull();

    const pending = resource.load();
    expect(resource.status).toBe('loading');
    expect(resource.isLoading).toBe(true);
    expect(resource.isRetrying).toBe(false);

    req.resolve(['a', 'b']);
    const result = await pending;

    expect(result).toEqual(['a', 'b']);
    expect(resource.status).toBe('ready');
    expect(resource.isReady).toBe(true);
    expect(resource.data).toEqual(['a', 'b']);
    expect(resource.error).toBeNull();
  });

  it('transitions idle -> loading -> error on rejection', async () => {
    const resource = createAsyncResource(async () => {
      throw new Error('Server unreachable');
    });

    const result = await resource.load();

    expect(result).toBeUndefined();
    expect(resource.status).toBe('error');
    expect(resource.isError).toBe(true);
    expect(resource.error).toBe('Server unreachable');
    expect(resource.data).toBeUndefined();
  });

  it('uses fallbackError when rejection has no message', async () => {
    const resource = createAsyncResource(() => Promise.reject(new Error('')), {
      fallbackError: 'Could not load items'
    });

    await resource.load();

    expect(resource.status).toBe('error');
    expect(resource.error).toBe('Could not load items');
  });

  it('cancels stale requests when a newer load starts', async () => {
    const first = deferred<string>();
    const second = deferred<string>();
    const fetcher = vi
      .fn<(id: number) => Promise<string>>()
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise);

    const resource = createAsyncResource(fetcher);

    const p1 = resource.load(1);
    const p2 = resource.load(2);

    second.resolve('second');
    expect(await p2).toBe('second');
    expect(resource.data).toBe('second');

    // Late resolution or rejection from the superseded request is ignored.
    first.resolve('first');
    expect(await p1).toBeUndefined();
    expect(resource.status).toBe('ready');
    expect(resource.data).toBe('second');
  });

  it('ignores a stale rejection after a newer request succeeds', async () => {
    const first = deferred<string>();
    const second = deferred<string>();
    const fetcher = vi
      .fn<(id: number) => Promise<string>>()
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise);

    const resource = createAsyncResource(fetcher);

    const p1 = resource.load(1);
    const p2 = resource.load(2);

    second.resolve('fresh');
    await p2;

    first.reject(new Error('stale failure'));
    await p1;

    expect(resource.status).toBe('ready');
    expect(resource.data).toBe('fresh');
    expect(resource.error).toBeNull();
  });

  it('recovers via retry() with the previous arguments', async () => {
    const retryReq = deferred<string[]>();
    const fetcher = vi
      .fn<(filter: string) => Promise<string[]>>()
      .mockRejectedValueOnce(new Error('Network error'))
      .mockReturnValueOnce(retryReq.promise);

    const resource = createAsyncResource(fetcher);

    await resource.load('rock');
    expect(resource.status).toBe('error');
    expect(resource.error).toBe('Network error');

    const retrying = resource.retry();
    expect(resource.status).toBe('loading');
    expect(resource.isRetrying).toBe(true);

    retryReq.resolve(['Album A']);
    await retrying;

    expect(fetcher).toHaveBeenCalledTimes(2);
    expect(fetcher).toHaveBeenNthCalledWith(2, 'rock');
    expect(resource.status).toBe('ready');
    expect(resource.isRetrying).toBe(false);
    expect(resource.data).toEqual(['Album A']);
  });

  it('supports cancel(), reset(), and setData()', async () => {
    const req = deferred<number[]>();
    const resource = createAsyncResource(() => req.promise);

    const pending = resource.load();
    resource.cancel();
    req.resolve([1, 2, 3]);
    expect(await pending).toBeUndefined();
    expect(resource.data).toBeUndefined();

    resource.setData([4, 5]);
    expect(resource.status).toBe('ready');
    expect(resource.data).toEqual([4, 5]);

    resource.reset();
    expect(resource.status).toBe('idle');
    expect(resource.data).toBeUndefined();
    expect(await resource.retry()).toBeUndefined();
  });
});

describe('formatAsyncError', () => {
  it('trims non-empty Error messages and strings, falling back otherwise', () => {
    expect(formatAsyncError(new Error('  503 Service Unavailable  '), 'Fallback')).toBe(
      '503 Service Unavailable'
    );
    expect(formatAsyncError(new Error('   '), 'Fallback')).toBe('Fallback');
    expect(formatAsyncError('  Gateway timeout  ', 'Fallback')).toBe('Gateway timeout');
    expect(formatAsyncError('   ', 'Fallback')).toBe('Fallback');
    expect(formatAsyncError(null, 'Fallback')).toBe('Fallback');
    expect(formatAsyncError(undefined, 'Fallback')).toBe('Fallback');
    expect(formatAsyncError({ message: 'ignored' }, 'Fallback')).toBe('Fallback');
  });
});

describe('createKeyedAsyncCache', () => {
  it('handles nullish keys without fetching', () => {
    const fetcher = vi.fn<(key: number) => Promise<string>>();
    const cache = createKeyedAsyncCache({ fetcher });

    cache.ensureLoaded(null);
    cache.ensureLoaded(undefined);

    expect(fetcher).not.toHaveBeenCalled();
    expect(cache.valueOf(null)).toBeNull();
    expect(cache.valueOf(undefined)).toBeNull();
    expect(cache.errorOf(null)).toBeNull();
    expect(cache.errorOf(undefined)).toBeNull();
    expect(cache.isLoading(null)).toBe(false);
    expect(cache.isLoading(undefined)).toBe(false);
  });

  it('loads lazily inside $effect without re-running on loading or error updates', async () => {
    const fetcher = vi
      .fn<(key: number) => Promise<string>>()
      .mockRejectedValue(new Error('503 Service Unavailable'));
    const onError = vi.fn();
    const cache = createKeyedAsyncCache({
      fetcher,
      fallbackError: 'Load failed',
      onError
    });

    const selectedKey = $state<number | null>(101);
    let effectRuns = 0;

    const cleanup = $effect.root(() => {
      $effect(() => {
        effectRuns += 1;
        cache.ensureLoaded(selectedKey);
      });
    });

    flushSync();
    expect(effectRuns).toBe(1);
    expect(fetcher).toHaveBeenCalledTimes(1);
    expect(cache.isLoading(101)).toBe(true);

    await flushMicrotasks();

    expect(effectRuns).toBe(1);
    expect(fetcher).toHaveBeenCalledTimes(1);
    expect(cache.isLoading(101)).toBe(false);
    expect(cache.valueOf(101)).toBeNull();
    expect(cache.errorOf(101)).toBe('503 Service Unavailable');
    expect(onError).toHaveBeenCalledWith(101, '503 Service Unavailable');

    cleanup();
  });

  it('isolates out-of-order responses and errors per key across selection switches', async () => {
    const first = deferred<string>();
    const second = deferred<string>();
    const fetcher = vi
      .fn<(key: string) => Promise<string>>()
      .mockImplementation((key) => (key === 'a' ? first.promise : second.promise));
    const onSuccess = vi.fn();
    const onError = vi.fn();

    const cache = createKeyedAsyncCache({
      fetcher,
      fallbackError: 'Fallback error',
      onSuccess,
      onError
    });
    let selectedKey = $state<string | null>('a');

    const cleanup = $effect.root(() => {
      $effect(() => {
        cache.ensureLoaded(selectedKey);
      });
    });

    flushSync();
    selectedKey = 'b';
    flushSync();

    second.resolve('value-b');
    await flushMicrotasks();

    expect(cache.valueOf('b')).toBe('value-b');
    expect(cache.errorOf('b')).toBeNull();
    expect(cache.isLoading('a')).toBe(true);
    expect(onSuccess).toHaveBeenCalledWith('b', 'value-b');

    first.reject(null);
    await flushMicrotasks();

    expect(cache.errorOf('a')).toBe('Fallback error');
    expect(cache.valueOf('a')).toBeNull();
    expect(cache.valueOf('b')).toBe('value-b');
    expect(cache.errorOf('b')).toBeNull();
    expect(onError).toHaveBeenCalledWith('a', 'Fallback error');

    // Switching back to a failed key retains its error without auto-retrying.
    selectedKey = 'a';
    flushSync();
    await flushMicrotasks();
    expect(fetcher).toHaveBeenCalledTimes(2);

    cleanup();
  });

  it('deduplicates concurrent retry() calls and clears prior errors on success', async () => {
    const retryDeferred = deferred<string>();
    let calls = 0;
    const fetcher = vi.fn<(key: number) => Promise<string>>().mockImplementation(() => {
      calls += 1;
      if (calls === 1) return Promise.reject(new Error('502 Bad Gateway'));
      return retryDeferred.promise;
    });
    const onSuccess = vi.fn();
    const onError = vi.fn();

    const cache = createKeyedAsyncCache({ fetcher, onSuccess, onError });
    cache.ensureLoaded(42);
    await flushMicrotasks();

    expect(cache.errorOf(42)).toBe('502 Bad Gateway');
    expect(cache.isLoading(42)).toBe(false);
    expect(onError).toHaveBeenCalledTimes(1);

    const retryPromise = cache.retry(42);
    void cache.retry(42);
    expect(fetcher).toHaveBeenCalledTimes(2);
    expect(cache.isLoading(42)).toBe(true);
    expect(cache.errorOf(42)).toBe('502 Bad Gateway');

    retryDeferred.resolve('recovered');
    await retryPromise;
    flushSync();

    expect(cache.isLoading(42)).toBe(false);
    expect(cache.errorOf(42)).toBeNull();
    expect(cache.valueOf(42)).toBe('recovered');
    expect(onSuccess).toHaveBeenCalledWith(42, 'recovered');
  });

  it('clears state on reset() and ignores stale in-flight resolutions and rejections', async () => {
    const staleSuccess = deferred<string>();
    const staleFailure = deferred<string>();
    const freshSuccess = deferred<string>();
    const fetcher = vi
      .fn<(key: number) => Promise<string>>()
      .mockReturnValueOnce(staleSuccess.promise)
      .mockReturnValueOnce(staleFailure.promise)
      .mockReturnValueOnce(freshSuccess.promise);
    const onSuccess = vi.fn();
    const onError = vi.fn();

    const cache = createKeyedAsyncCache({ fetcher, onSuccess, onError });
    cache.ensureLoaded(1);
    cache.ensureLoaded(2);
    expect(cache.isLoading(1)).toBe(true);
    expect(cache.isLoading(2)).toBe(true);

    cache.reset();
    expect(cache.isLoading(1)).toBe(false);
    expect(cache.isLoading(2)).toBe(false);

    // Start a new request for key 1 after reset; stale completion must not clear its loading state.
    cache.ensureLoaded(1);
    expect(cache.isLoading(1)).toBe(true);

    staleSuccess.resolve('stale-1');
    staleFailure.reject(new Error('stale-2'));
    await flushMicrotasks();

    expect(cache.valueOf(1)).toBeNull();
    expect(cache.errorOf(2)).toBeNull();
    expect(cache.isLoading(1)).toBe(true);
    expect(onSuccess).not.toHaveBeenCalled();
    expect(onError).not.toHaveBeenCalled();

    freshSuccess.resolve('fresh-1');
    await flushMicrotasks();

    expect(cache.isLoading(1)).toBe(false);
    expect(cache.valueOf(1)).toBe('fresh-1');
    expect(onSuccess).toHaveBeenCalledWith(1, 'fresh-1');
  });

  it('preserves falsy cached values without treating them as missing', async () => {
    const fetcher = vi.fn<(key: string) => Promise<number>>().mockResolvedValue(0);
    const cache = createKeyedAsyncCache({ fetcher });

    cache.ensureLoaded('zero');
    await flushMicrotasks();

    expect(cache.valueOf('zero')).toBe(0);
    expect(cache.isLoading('zero')).toBe(false);

    cache.ensureLoaded('zero');
    expect(fetcher).toHaveBeenCalledTimes(1);
  });
});
