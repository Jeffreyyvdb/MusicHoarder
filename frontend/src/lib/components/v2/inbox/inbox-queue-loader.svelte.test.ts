import { flushSync } from 'svelte';
import { describe, expect, it, vi } from 'vitest';
import { createInboxQueueLoader } from './inbox-queue-loader.svelte';

function deferred<T = void>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

describe('createInboxQueueLoader', () => {
  it('completes an initial load and transitions loading -> loaded', async () => {
    const req = deferred<string[]>();
    const onSuccess = vi.fn();
    const loader = createInboxQueueLoader({
      fetch: () => req.promise,
      onSuccess,
      loadErrorMessage: 'Failed to load items'
    });

    expect(loader.hasLoaded).toBe(false);
    expect(loader.loading).toBe(true);
    expect(loader.refreshing).toBe(false);
    expect(loader.error).toBeNull();
    expect(loader.refreshError).toBeNull();

    const pending = loader.load();
    expect(loader.loading).toBe(true);
    expect(loader.refreshing).toBe(false);

    req.resolve(['a', 'b']);
    const result = await pending;

    expect(result).toEqual(['a', 'b']);
    expect(onSuccess).toHaveBeenCalledExactlyOnceWith(['a', 'b']);
    expect(loader.hasLoaded).toBe(true);
    expect(loader.loading).toBe(false);
    expect(loader.refreshing).toBe(false);
    expect(loader.error).toBeNull();
    expect(loader.refreshError).toBeNull();
  });

  it('sets initial error on first load failure and recovers on retry()', async () => {
    const retryReq = deferred<string[]>();
    const onSuccess = vi.fn();
    const fetcher = vi
      .fn<() => Promise<string[]>>()
      .mockRejectedValueOnce(new Error('Network down'))
      .mockReturnValueOnce(retryReq.promise);

    const loader = createInboxQueueLoader({
      fetch: fetcher,
      onSuccess,
      loadErrorMessage: 'Fallback load error',
      reloadErrorMessage: 'Fallback reload error'
    });

    const first = await loader.load();
    expect(first).toBeUndefined();
    expect(loader.hasLoaded).toBe(false);
    expect(loader.loading).toBe(false);
    expect(loader.refreshing).toBe(false);
    expect(loader.error).toBe('Network down');
    expect(loader.refreshError).toBeNull();
    expect(onSuccess).not.toHaveBeenCalled();

    const retrying = loader.retry();
    expect(loader.loading).toBe(true);
    expect(loader.refreshing).toBe(false);
    expect(loader.error).toBeNull();

    retryReq.resolve(['recovered']);
    await retrying;

    expect(loader.hasLoaded).toBe(true);
    expect(loader.loading).toBe(false);
    expect(loader.error).toBeNull();
    expect(loader.refreshError).toBeNull();
    expect(onSuccess).toHaveBeenCalledExactlyOnceWith(['recovered']);
  });

  it('falls back to initial load when refresh() is called before initial load completes', async () => {
    const req = deferred<number[]>();
    const onSuccess = vi.fn();
    const loader = createInboxQueueLoader({
      fetch: () => req.promise,
      onSuccess,
      initialLoading: false
    });

    expect(loader.loading).toBe(false);
    expect(loader.hasLoaded).toBe(false);

    const pending = loader.refresh();
    expect(loader.loading).toBe(true);
    expect(loader.refreshing).toBe(false);

    req.resolve([1, 2]);
    await pending;

    expect(loader.hasLoaded).toBe(true);
    expect(loader.loading).toBe(false);
    expect(loader.refreshing).toBe(false);
    expect(onSuccess).toHaveBeenCalledExactlyOnceWith([1, 2]);
  });

  it('preserves loaded data during quiet refresh, records refreshError on failure, supports dismiss and retry', async () => {
    let items: string[] = [];
    const refreshFailReq = deferred<string[]>();
    const retrySuccessReq = deferred<string[]>();
    const fetcher = vi
      .fn<() => Promise<string[]>>()
      .mockResolvedValueOnce(['initial-1', 'initial-2'])
      .mockReturnValueOnce(refreshFailReq.promise)
      .mockReturnValueOnce(retrySuccessReq.promise);

    const loader = createInboxQueueLoader({
      fetch: fetcher,
      onSuccess: (next) => {
        items = next;
      },
      loadErrorMessage: 'Failed to load',
      reloadErrorMessage: 'Failed to reload'
    });

    await loader.load();
    expect(items).toEqual(['initial-1', 'initial-2']);
    expect(loader.hasLoaded).toBe(true);

    // Trigger manual refresh after initial load.
    const failingRefresh = loader.refresh();
    expect(loader.loading).toBe(false);
    expect(loader.refreshing).toBe(true);
    expect(loader.error).toBeNull();

    refreshFailReq.reject(new Error('503 Service Unavailable'));
    await failingRefresh;

    expect(loader.hasLoaded).toBe(true);
    expect(loader.loading).toBe(false);
    expect(loader.refreshing).toBe(false);
    expect(loader.error).toBeNull();
    expect(loader.refreshError).toBe('503 Service Unavailable');
    expect(items).toEqual(['initial-1', 'initial-2']);

    // Dismissing clears refreshError without wiping loaded data.
    loader.dismissRefreshError();
    expect(loader.refreshError).toBeNull();
    expect(items).toEqual(['initial-1', 'initial-2']);

    // Retry refreshes again and clears any error on success.
    const retrying = loader.retry();
    expect(loader.loading).toBe(false);
    expect(loader.refreshing).toBe(true);

    retrySuccessReq.resolve(['fresh-1']);
    await retrying;

    expect(loader.loading).toBe(false);
    expect(loader.refreshing).toBe(false);
    expect(loader.refreshError).toBeNull();
    expect(items).toEqual(['fresh-1']);
  });

  it('keeps refreshError visible while retry is in flight and clears it on success', async () => {
    const retryReq = deferred<string[]>();
    const fetcher = vi
      .fn<() => Promise<string[]>>()
      .mockResolvedValueOnce(['v1'])
      .mockRejectedValueOnce(new Error('Temporary outage'))
      .mockReturnValueOnce(retryReq.promise);

    const loader = createInboxQueueLoader({
      fetch: fetcher,
      loadErrorMessage: 'Load failed',
      reloadErrorMessage: 'Reload failed'
    });

    await loader.load();
    await loader.refresh();
    expect(loader.refreshError).toBe('Temporary outage');

    const retrying = loader.retry();
    expect(loader.refreshing).toBe(true);
    expect(loader.refreshError).toBe('Temporary outage');

    retryReq.resolve(['v2']);
    await retrying;
    expect(loader.refreshing).toBe(false);
    expect(loader.refreshError).toBeNull();
  });

  it('uses fallback error messages for non-Error or blank rejections', async () => {
    const fetcher = vi
      .fn<() => Promise<string[]>>()
      .mockRejectedValueOnce('bad gateway')
      .mockResolvedValueOnce(['ok'])
      .mockRejectedValueOnce(new Error('   '));

    const loader = createInboxQueueLoader({
      fetch: fetcher,
      loadErrorMessage: 'Fallback initial error',
      reloadErrorMessage: 'Fallback refresh error'
    });

    await loader.load();
    expect(loader.error).toBe('Fallback initial error');

    await loader.retry();
    expect(loader.hasLoaded).toBe(true);
    expect(loader.error).toBeNull();

    await loader.refresh();
    expect(loader.refreshError).toBe('Fallback refresh error');
  });

  it('ignores stale responses and stale rejections from overlapping requests', async () => {
    let items: string[] = [];
    const postDecisionReq = deferred<string[]>();
    const manualRefreshReq = deferred<string[]>();
    const staleRejectionReq = deferred<string[]>();
    const latestSuccessReq = deferred<string[]>();

    const fetcher = vi
      .fn<() => Promise<string[]>>()
      .mockResolvedValueOnce(['seed'])
      .mockReturnValueOnce(postDecisionReq.promise)
      .mockReturnValueOnce(manualRefreshReq.promise)
      .mockReturnValueOnce(staleRejectionReq.promise)
      .mockReturnValueOnce(latestSuccessReq.promise);

    const onSuccess = vi.fn((next: string[]) => {
      items = next;
    });

    const loader = createInboxQueueLoader({
      fetch: fetcher,
      onSuccess,
      loadErrorMessage: 'Load failed',
      reloadErrorMessage: 'Reload failed'
    });

    await loader.load();
    expect(items).toEqual(['seed']);

    // Start post-decision reload, then overlap with manual refresh.
    const p1 = loader.refresh();
    const p2 = loader.refresh();
    expect(loader.refreshing).toBe(true);

    // Newer manual refresh settles first.
    manualRefreshReq.resolve(['newer']);
    expect(await p2).toEqual(['newer']);
    expect(items).toEqual(['newer']);
    expect(loader.refreshing).toBe(false);

    // Stale post-decision reload resolves later — must be ignored.
    postDecisionReq.resolve(['stale']);
    expect(await p1).toBeUndefined();
    expect(items).toEqual(['newer']);
    expect(onSuccess).toHaveBeenCalledTimes(2);

    // Overlap a failing stale request with a succeeding latest request.
    const p3 = loader.refresh();
    const p4 = loader.refresh();
    expect(loader.refreshing).toBe(true);

    staleRejectionReq.reject(new Error('stale failure'));
    await p3;
    // Stale rejection must not set refreshError or clear refreshing while p4 is still running.
    expect(loader.refreshing).toBe(true);
    expect(loader.refreshError).toBeNull();

    latestSuccessReq.resolve(['latest']);
    await p4;
    expect(loader.refreshing).toBe(false);
    expect(loader.refreshError).toBeNull();
    expect(items).toEqual(['latest']);
  });

  it('does not re-trigger a caller $effect when initial load completes and sets hasLoaded', async () => {
    const fetcher = vi.fn<() => Promise<string[]>>().mockResolvedValue(['one']);
    const loader = createInboxQueueLoader({ fetch: fetcher });

    let effectRuns = 0;
    const cleanup = $effect.root(() => {
      $effect(() => {
        effectRuns += 1;
        void loader.load();
      });
    });

    try {
      flushSync();
      await vi.waitFor(() => expect(loader.hasLoaded).toBe(true));
      flushSync();

      expect(effectRuns).toBe(1);
      expect(fetcher).toHaveBeenCalledTimes(1);
    } finally {
      cleanup();
    }
  });
});
