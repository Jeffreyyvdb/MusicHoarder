import { flushSync } from 'svelte';
import { describe, expect, it } from 'vitest';
import { ApiError } from '#lib/api-client.ts';
import { loadCatalog } from './catalog-page.svelte.ts';

type Deferred<T> = {
  promise: Promise<T>;
  resolve: (value: T) => void;
  reject: (err: unknown) => void;
};

function deferred<T>(): Deferred<T> {
  let resolve!: (value: T) => void;
  let reject!: (err: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

async function flushMicrotasks(): Promise<void> {
  await Promise.resolve();
  await Promise.resolve();
}

describe('loadCatalog', () => {
  it('loads data, preserves retry() loading skeleton behavior, and handles 404/error states', async () => {
    const req1 = deferred<{ name: string }>();
    const req2 = deferred<{ name: string }>();
    const req3 = deferred<{ name: string }>();
    const queue = [req1, req2, req3];

    let load!: ReturnType<typeof loadCatalog<{ name: string }>>;
    const cleanup = $effect.root(() => {
      load = loadCatalog(() => queue.shift()!.promise);
    });

    flushSync();
    expect(load.state).toEqual({ status: 'loading' });
    expect(load.refreshing).toBe(false);
    expect(load.refreshError).toBeNull();

    req1.reject(new ApiError('Not found', null, 404));
    await flushMicrotasks();
    expect(load.state).toEqual({ status: 'missing' });

    load.retry();
    flushSync();
    expect(load.state).toEqual({ status: 'loading' });

    req2.reject(new ApiError('Disabled', 'provider_disabled', 503));
    await flushMicrotasks();
    expect(load.state).toEqual({
      status: 'error',
      message: 'The catalog is switched off on this server.'
    });

    load.retry();
    flushSync();
    expect(load.state).toEqual({ status: 'loading' });

    req3.resolve({ name: 'Radiohead' });
    await flushMicrotasks();
    expect(load.state).toEqual({ status: 'ready', data: { name: 'Radiohead' } });

    cleanup();
  });

  it('refreshes in the background while keeping ready state visible and updates data on success', async () => {
    const initial = deferred<{ name: string; releasesUnavailable: boolean }>();
    const refreshed = deferred<{ name: string; releasesUnavailable: boolean }>();
    const queue = [initial, refreshed];

    let load!: ReturnType<typeof loadCatalog<{ name: string; releasesUnavailable: boolean }>>;
    const cleanup = $effect.root(() => {
      load = loadCatalog(() => queue.shift()!.promise);
    });

    flushSync();
    initial.resolve({ name: 'Radiohead', releasesUnavailable: true });
    await flushMicrotasks();

    expect(load.state).toEqual({
      status: 'ready',
      data: { name: 'Radiohead', releasesUnavailable: true }
    });

    const refreshPromise = load.refresh();
    expect(load.refreshing).toBe(true);
    expect(load.refreshError).toBeNull();
    expect(load.state).toEqual({
      status: 'ready',
      data: { name: 'Radiohead', releasesUnavailable: true }
    });

    refreshed.resolve({ name: 'Radiohead', releasesUnavailable: false });
    await refreshPromise;

    expect(load.refreshing).toBe(false);
    expect(load.refreshError).toBeNull();
    expect(load.state).toEqual({
      status: 'ready',
      data: { name: 'Radiohead', releasesUnavailable: false }
    });

    cleanup();
  });

  it('keeps existing ready data and exposes refreshError when background refresh fails, then clears on next success', async () => {
    const initial = deferred<{ name: string; version: number }>();
    const failedRefresh = deferred<{ name: string; version: number }>();
    const succeededRefresh = deferred<{ name: string; version: number }>();
    const queue = [initial, failedRefresh, succeededRefresh];

    let load!: ReturnType<typeof loadCatalog<{ name: string; version: number }>>;
    const cleanup = $effect.root(() => {
      load = loadCatalog(() => queue.shift()!.promise);
    });

    flushSync();
    initial.resolve({ name: 'Radiohead', version: 1 });
    await flushMicrotasks();

    const failPromise = load.refresh();
    expect(load.refreshing).toBe(true);
    failedRefresh.reject(new Error('Network down'));
    await failPromise;

    expect(load.refreshing).toBe(false);
    expect(load.state).toEqual({ status: 'ready', data: { name: 'Radiohead', version: 1 } });
    expect(load.refreshError).toBe('The catalog is not answering right now.');

    const okPromise = load.refresh();
    expect(load.refreshing).toBe(true);
    expect(load.refreshError).toBeNull();

    succeededRefresh.resolve({ name: 'Radiohead', version: 2 });
    await okPromise;

    expect(load.refreshing).toBe(false);
    expect(load.refreshError).toBeNull();
    expect(load.state).toEqual({ status: 'ready', data: { name: 'Radiohead', version: 2 } });

    cleanup();
  });

  it('aborts an earlier refresh when a newer refresh overlaps and ignores stale responses', async () => {
    const initial = deferred<{ version: number }>();
    const refresh1 = deferred<{ version: number }>();
    const refresh2 = deferred<{ version: number }>();
    const signals: AbortSignal[] = [];
    const queue = [initial, refresh1, refresh2];

    let load!: ReturnType<typeof loadCatalog<{ version: number }>>;
    const cleanup = $effect.root(() => {
      load = loadCatalog((signal) => {
        signals.push(signal);
        return queue.shift()!.promise;
      });
    });

    flushSync();
    initial.resolve({ version: 1 });
    await flushMicrotasks();

    const p1 = load.refresh();
    expect(signals[1].aborted).toBe(false);

    const p2 = load.refresh();
    expect(signals[1].aborted).toBe(true);
    expect(signals[2].aborted).toBe(false);
    expect(load.refreshing).toBe(true);

    // Resolve stale first refresh even after abort
    refresh1.resolve({ version: 999 });
    await p1;
    expect(load.state).toEqual({ status: 'ready', data: { version: 1 } });
    expect(load.refreshing).toBe(true);

    refresh2.resolve({ version: 2 });
    await p2;
    expect(load.state).toEqual({ status: 'ready', data: { version: 2 } });
    expect(load.refreshing).toBe(false);

    cleanup();
  });

  it('aborts in-flight refresh when route id changes or retry() is called and never writes stale data', async () => {
    let id = $state('artist-1');
    const initial = deferred<{ id: string; rev: number }>();
    const staleRefresh = deferred<{ id: string; rev: number }>();
    const nextRoute = deferred<{ id: string; rev: number }>();
    const retryRefresh = deferred<{ id: string; rev: number }>();
    const retryLoad = deferred<{ id: string; rev: number }>();
    const signals: AbortSignal[] = [];
    const queue = [initial, staleRefresh, nextRoute, retryRefresh, retryLoad];

    let load!: ReturnType<typeof loadCatalog<{ id: string; rev: number }>>;
    const cleanup = $effect.root(() => {
      load = loadCatalog((signal) => {
        void id;
        signals.push(signal);
        return queue.shift()!.promise;
      });
    });

    flushSync();
    initial.resolve({ id: 'artist-1', rev: 1 });
    await flushMicrotasks();

    // Overlap refresh with route id change
    const refreshP = load.refresh();
    expect(load.refreshing).toBe(true);

    id = 'artist-2';
    flushSync();
    expect(signals[1].aborted).toBe(true);
    expect(load.refreshing).toBe(false);
    expect(load.state).toEqual({ status: 'loading' });

    staleRefresh.resolve({ id: 'artist-1', rev: 2 });
    await refreshP;
    expect(load.state).toEqual({ status: 'loading' });

    nextRoute.resolve({ id: 'artist-2', rev: 1 });
    await flushMicrotasks();
    expect(load.state).toEqual({ status: 'ready', data: { id: 'artist-2', rev: 1 } });

    // Overlap refresh with retry()
    const refreshP2 = load.refresh();
    expect(load.refreshing).toBe(true);

    load.retry();
    flushSync();
    expect(signals[3].aborted).toBe(true);
    expect(load.refreshing).toBe(false);
    expect(load.state).toEqual({ status: 'loading' });

    retryRefresh.resolve({ id: 'artist-2', rev: 99 });
    await refreshP2;
    expect(load.state).toEqual({ status: 'loading' });

    retryLoad.resolve({ id: 'artist-2', rev: 2 });
    await flushMicrotasks();
    expect(load.state).toEqual({ status: 'ready', data: { id: 'artist-2', rev: 2 } });

    cleanup();
  });

  it('aborts in-flight refresh on unmount and ignores late settlement', async () => {
    const initial = deferred<{ name: string }>();
    const inFlightRefresh = deferred<{ name: string }>();
    const signals: AbortSignal[] = [];
    const queue = [initial, inFlightRefresh];

    let load!: ReturnType<typeof loadCatalog<{ name: string }>>;
    const cleanup = $effect.root(() => {
      load = loadCatalog((signal) => {
        signals.push(signal);
        return queue.shift()!.promise;
      });
    });

    flushSync();
    initial.resolve({ name: 'Radiohead' });
    await flushMicrotasks();

    const refreshP = load.refresh();
    expect(load.refreshing).toBe(true);
    expect(signals[1].aborted).toBe(false);

    cleanup();
    expect(signals[1].aborted).toBe(true);
    expect(load.refreshing).toBe(false);

    inFlightRefresh.resolve({ name: 'Stale Artist' });
    await refreshP;
    expect(load.state).toEqual({ status: 'ready', data: { name: 'Radiohead' } });
    expect(load.refreshing).toBe(false);

    // Calling refresh after unmount is a no-op
    await load.refresh();
    expect(signals).toHaveLength(2);
  });
});
