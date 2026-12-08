import { describe, expect, it, vi } from 'vitest';
import { createAsyncResource } from '#lib/async-resource.svelte.ts';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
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
