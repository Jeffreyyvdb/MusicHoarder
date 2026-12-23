import { flushSync } from 'svelte';
import { describe, expect, it, vi } from 'vitest';
import { DedupQueueController } from './dedup-queue.svelte';

function deferred<T = void>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

describe('DedupQueueController', () => {
  it('runs the initial load effect and reports oncount (null while loading, then total)', async () => {
    const req = deferred();
    const oncount = vi.fn();
    let count = $state(0);

    let controller!: InstanceType<typeof DedupQueueController>;
    const cleanup = $effect.root(() => {
      controller = new DedupQueueController({
        fetch: async () => {
          await req.promise;
          count = 3;
        },
        total: () => count,
        oncount,
        loadErrorMessage: 'Failed to load items',
        reloadErrorMessage: 'Failed to reload items'
      });
    });

    try {
      flushSync();
      expect(controller.loading).toBe(true);
      expect(oncount).toHaveBeenCalledExactlyOnceWith(null);

      req.resolve();
      await req.promise;
      await Promise.resolve();
      flushSync();

      expect(controller.loading).toBe(false);
      expect(controller.error).toBeNull();
      expect(controller.total).toBe(3);
      expect(oncount).toHaveBeenLastCalledWith(3);

      count = 1;
      flushSync();
      expect(oncount).toHaveBeenLastCalledWith(1);
    } finally {
      cleanup();
    }
  });

  it('sets error on initial load failure, keeps oncount null, and recovers on retry', async () => {
    const oncount = vi.fn();
    let count = $state(0);
    const fetcher = vi
      .fn<() => Promise<void>>()
      .mockRejectedValueOnce(new Error('Network down'))
      .mockImplementationOnce(async () => {
        count = 4;
      });

    let controller!: InstanceType<typeof DedupQueueController>;
    const cleanup = $effect.root(() => {
      controller = new DedupQueueController({
        fetch: fetcher,
        total: () => count,
        oncount,
        loadErrorMessage: 'Failed to load items',
        reloadErrorMessage: 'Failed to reload items'
      });
    });

    try {
      flushSync();
      await vi.waitFor(() => expect(controller.loading).toBe(false));
      flushSync();

      expect(controller.hasLoaded).toBe(false);
      expect(controller.error).toBe('Network down');
      expect(controller.refreshError).toBeNull();
      expect(oncount).toHaveBeenLastCalledWith(null);
      expect(oncount).not.toHaveBeenCalledWith(0);

      await controller.retry();
      flushSync();
      expect(controller.hasLoaded).toBe(true);
      expect(controller.loading).toBe(false);
      expect(controller.error).toBeNull();
      expect(oncount).toHaveBeenLastCalledWith(4);
    } finally {
      cleanup();
    }
  });

  it('uses loadErrorMessage fallback when a non-quiet load rejects with a non-Error value', async () => {
    const fetcher = vi.fn<() => Promise<void>>().mockRejectedValueOnce('bad gateway');

    let controller!: InstanceType<typeof DedupQueueController>;
    const cleanup = $effect.root(() => {
      controller = new DedupQueueController({
        fetch: fetcher,
        total: () => 0,
        loadErrorMessage: 'Fallback load error',
        reloadErrorMessage: 'Fallback reload error'
      });
    });

    try {
      flushSync();
      await vi.waitFor(() => expect(controller.loading).toBe(false));

      expect(controller.error).toBe('Fallback load error');
      expect(controller.refreshError).toBeNull();
    } finally {
      cleanup();
    }
  });

  it('records refreshError on refresh failure without flashing loading, setting error, or clearing oncount', async () => {
    const oncount = vi.fn();
    const quietReq = deferred();
    const retryReq = deferred();
    const fetcher = vi
      .fn<() => Promise<void>>()
      .mockResolvedValueOnce(undefined)
      .mockReturnValueOnce(quietReq.promise)
      .mockRejectedValueOnce('string failure')
      .mockReturnValueOnce(retryReq.promise);

    let controller!: InstanceType<typeof DedupQueueController>;
    const cleanup = $effect.root(() => {
      controller = new DedupQueueController({
        fetch: fetcher,
        total: () => 2,
        oncount,
        loadErrorMessage: 'Fallback load error',
        reloadErrorMessage: 'Fallback reload error'
      });
    });

    try {
      flushSync();
      await vi.waitFor(() => expect(controller.loading).toBe(false));
      flushSync();
      expect(oncount).toHaveBeenLastCalledWith(2);

      const pendingRefresh = controller.refresh();
      expect(controller.loading).toBe(false);
      expect(controller.refreshing).toBe(true);
      quietReq.reject(new Error('Reload failed'));
      await pendingRefresh;
      flushSync();

      expect(controller.loading).toBe(false);
      expect(controller.refreshing).toBe(false);
      expect(controller.error).toBeNull();
      expect(controller.refreshError).toBe('Reload failed');
      expect(oncount).toHaveBeenLastCalledWith(2);

      controller.dismissRefreshError();
      expect(controller.refreshError).toBeNull();

      await controller.refresh();
      expect(controller.error).toBeNull();
      expect(controller.refreshError).toBe('Fallback reload error');

      const retrying = controller.retry();
      expect(controller.refreshing).toBe(true);
      retryReq.resolve();
      await retrying;
      expect(controller.refreshing).toBe(false);
      expect(controller.refreshError).toBeNull();
    } finally {
      cleanup();
    }
  });

  it('ignores stale overlapping refresh completions and rejections', async () => {
    const staleReq = deferred();
    const freshReq = deferred();
    const fetcher = vi
      .fn<() => Promise<void>>()
      .mockResolvedValueOnce(undefined)
      .mockReturnValueOnce(staleReq.promise)
      .mockReturnValueOnce(freshReq.promise);

    let controller!: InstanceType<typeof DedupQueueController>;
    const cleanup = $effect.root(() => {
      controller = new DedupQueueController({
        fetch: fetcher,
        total: () => 2,
        loadErrorMessage: 'Fallback load error',
        reloadErrorMessage: 'Fallback reload error'
      });
    });

    try {
      flushSync();
      await vi.waitFor(() => expect(controller.loading).toBe(false));

      const p1 = controller.reloadAll();
      const p2 = controller.refresh();
      expect(controller.refreshing).toBe(true);

      freshReq.resolve();
      await p2;
      expect(controller.refreshing).toBe(false);
      expect(controller.refreshError).toBeNull();

      staleReq.reject(new Error('Stale failure'));
      await p1;
      expect(controller.refreshing).toBe(false);
      expect(controller.refreshError).toBeNull();
      expect(controller.error).toBeNull();
    } finally {
      cleanup();
    }
  });

  it('reloadAll increments historyVersion and performs a quiet reload', async () => {
    const reloadReq = deferred();
    const fetcher = vi
      .fn<() => Promise<void>>()
      .mockResolvedValueOnce(undefined)
      .mockReturnValueOnce(reloadReq.promise);

    let controller!: InstanceType<typeof DedupQueueController>;
    const cleanup = $effect.root(() => {
      controller = new DedupQueueController({
        fetch: fetcher,
        total: () => 1,
        loadErrorMessage: 'Failed to load',
        reloadErrorMessage: 'Failed to reload'
      });
    });

    try {
      flushSync();
      await vi.waitFor(() => expect(controller.loading).toBe(false));
      expect(controller.historyVersion).toBe(0);

      const pending = controller.reloadAll();
      expect(controller.historyVersion).toBe(1);
      expect(controller.loading).toBe(false);

      reloadReq.resolve();
      await pending;
      expect(fetcher).toHaveBeenCalledTimes(2);
    } finally {
      cleanup();
    }
  });

  it('serializes run() calls, forwards focusOpts, increments historyVersion, and restores focus', async () => {
    const fetcher = vi.fn<() => Promise<void>>().mockResolvedValue(undefined);
    const firstAction = deferred();
    const secondAction = vi.fn<() => Promise<void>>().mockResolvedValue(undefined);

    let controller!: InstanceType<typeof DedupQueueController>;
    const cleanup = $effect.root(() => {
      controller = new DedupQueueController({
        fetch: fetcher,
        total: () => 2,
        loadErrorMessage: 'Failed to load',
        reloadErrorMessage: 'Failed to reload'
      });
    });

    try {
      flushSync();
      await vi.waitFor(() => expect(controller.loading).toBe(false));

      const captureSpy = vi.spyOn(controller.queueFocus, 'capture').mockReturnValue(true);
      const restoreSpy = vi.spyOn(controller.queueFocus, 'restore').mockResolvedValue(true);

      const firstRun = controller.run('heal', () => firstAction.promise, {
        force: true,
        index: 0
      });

      expect(controller.actingKey).toBe('heal');
      expect(captureSpy).toHaveBeenCalledExactlyOnceWith({
        itemKey: 'heal',
        force: true,
        index: 0
      });

      // Concurrent run is ignored while actingKey is non-null.
      await controller.run('other', secondAction);
      expect(secondAction).not.toHaveBeenCalled();
      expect(controller.actingKey).toBe('heal');
      expect(captureSpy).toHaveBeenCalledTimes(1);

      firstAction.resolve();
      await firstRun;

      expect(controller.actingKey).toBeNull();
      expect(controller.actionError).toBeNull();
      expect(controller.historyVersion).toBe(1);
      expect(restoreSpy).toHaveBeenCalledTimes(1);
    } finally {
      cleanup();
    }
  });

  it('records actionError, skips reloadAll, clears actingKey, and restores focus on failure', async () => {
    const fetcher = vi.fn<() => Promise<void>>().mockResolvedValue(undefined);

    let controller!: InstanceType<typeof DedupQueueController>;
    const cleanup = $effect.root(() => {
      controller = new DedupQueueController({
        fetch: fetcher,
        total: () => 1,
        loadErrorMessage: 'Failed to load',
        reloadErrorMessage: 'Failed to reload'
      });
    });

    try {
      flushSync();
      await vi.waitFor(() => expect(controller.loading).toBe(false));

      const captureSpy = vi.spyOn(controller.queueFocus, 'capture').mockReturnValue(true);
      const restoreSpy = vi.spyOn(controller.queueFocus, 'restore').mockResolvedValue(true);

      await controller.run('pair-1', async () => {
        throw new Error('Merge conflict');
      });

      expect(captureSpy).toHaveBeenCalledExactlyOnceWith({
        itemKey: 'pair-1',
        force: undefined,
        index: undefined
      });
      expect(controller.actingKey).toBeNull();
      expect(controller.actionError).toEqual({ key: 'pair-1', message: 'Merge conflict' });
      expect(controller.historyVersion).toBe(0);
      expect(restoreSpy).toHaveBeenCalledTimes(1);

      // Non-Error rejection falls back to 'Action failed'.
      const nonErrorAction = vi.fn<() => Promise<void>>().mockRejectedValueOnce('unknown');
      await controller.run('pair-2', nonErrorAction);
      expect(controller.actionError).toEqual({ key: 'pair-2', message: 'Action failed' });
      expect(restoreSpy).toHaveBeenCalledTimes(2);
    } finally {
      cleanup();
    }
  });
});
