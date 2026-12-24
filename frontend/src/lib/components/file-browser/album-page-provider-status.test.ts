import { describe, expect, it, vi } from 'vitest';
import type { AlbumDetailResult } from '#lib/api-client.ts';
import {
  albumSheetStatusValue,
  formatAlbumStatusLine,
  runAlbumDetailLoad
} from './AlbumPage.svelte';

const { stubModuleProxy } = vi.hoisted(() => ({
  stubModuleProxy(leaf: unknown): Record<string, unknown> {
    return new Proxy<Record<string, unknown>>(
      {},
      {
        has(_target, prop) {
          return typeof prop === 'string' && prop !== 'then';
        },
        get(_target, prop) {
          if (prop === '__esModule') return true;
          if (prop === 'then' || typeof prop === 'symbol') return undefined;
          return leaf;
        },
        getOwnPropertyDescriptor(_target, prop) {
          if (typeof prop === 'string' && prop !== 'then') {
            return { enumerable: true, configurable: true, value: leaf };
          }
          return undefined;
        }
      }
    );
  }
}));

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/library/album'),
    data: { user: null }
  }
}));
vi.mock('@lucide/svelte', () => stubModuleProxy(() => null));
vi.mock('bits-ui', () => stubModuleProxy(stubModuleProxy(() => null)));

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
  await Promise.resolve();
}

describe('AlbumPage provider status presentation', () => {
  it('formats status line across pending, error, localOnly, and linked states', () => {
    expect(
      formatAlbumStatusLine({
        loadingDetail: false,
        linkStatus: 'pending',
        sourceLabels: [],
        completeness: null
      })
    ).toBe('Checking providers…');

    expect(
      formatAlbumStatusLine({
        loadingDetail: false,
        linkStatus: 'error',
        sourceLabels: [],
        completeness: null
      })
    ).toBe('Could not check providers');

    // loadingDetail takes precedence over error while a retry is in flight.
    expect(
      formatAlbumStatusLine({
        loadingDetail: true,
        linkStatus: 'error',
        sourceLabels: [],
        completeness: null
      })
    ).toBe('Checking providers…');

    expect(
      formatAlbumStatusLine({
        loadingDetail: false,
        linkStatus: 'localOnly',
        sourceLabels: [],
        completeness: null
      })
    ).toBe('Local only');

    expect(
      formatAlbumStatusLine({
        loadingDetail: false,
        linkStatus: 'linked',
        sourceLabels: ['Spotify', 'Deezer'],
        completeness: { owned: 8, total: 10 }
      })
    ).toBe('Linked · Spotify, Deezer · 8/10');

    expect(
      formatAlbumStatusLine({
        loadingDetail: false,
        linkStatus: 'linked',
        sourceLabels: [],
        completeness: null
      })
    ).toBe('Linked');
  });
});

describe('runAlbumDetailLoad transitions', () => {
  it('transitions pending -> error on failure, then retries into linked', async () => {
    let loadingDetail = false;
    let linkStatus: 'linked' | 'localOnly' | 'pending' | 'error' = 'pending';

    const first = deferred<AlbumDetailResult>();
    runAlbumDetailLoad({
      fetchDetail: () => first.promise,
      onStart: () => {
        loadingDetail = true;
      },
      onSuccess: (d: AlbumDetailResult) => {
        linkStatus = d.status;
      },
      onError: () => {
        linkStatus = 'error';
      },
      onFinally: () => {
        loadingDetail = false;
      }
    });

    expect(loadingDetail).toBe(true);
    expect(linkStatus).toBe('pending');

    first.reject(new Error('500 Internal Server Error'));
    await flushMicrotasks();

    expect(loadingDetail).toBe(false);
    expect(linkStatus).toBe('error');
    expect(albumSheetStatusValue(loadingDetail, linkStatus)).toBe('Could not check providers');

    // Retry resets to pending and enters loadingDetail before fetching again.
    linkStatus = 'pending';
    const retry = deferred<AlbumDetailResult>();
    runAlbumDetailLoad({
      fetchDetail: () => retry.promise,
      onStart: () => {
        loadingDetail = true;
      },
      onSuccess: (d: AlbumDetailResult) => {
        linkStatus = d.status;
      },
      onError: () => {
        linkStatus = 'error';
      },
      onFinally: () => {
        loadingDetail = false;
      }
    });

    expect(loadingDetail).toBe(true);
    expect(linkStatus).toBe('pending');
    expect(albumSheetStatusValue(loadingDetail, linkStatus)).toBe('Checking providers…');

    retry.resolve({ status: 'linked', tracklist: null, grade: { graded: false } });
    await flushMicrotasks();

    expect(loadingDetail).toBe(false);
    expect(linkStatus).toBe('linked');
  });

  it('drops stale success, error, and finally callbacks when cancelled on navigation', async () => {
    let loadingDetail = false;
    let linkStatus: 'linked' | 'localOnly' | 'pending' | 'error' = 'pending';

    const staleReq = deferred<AlbumDetailResult>();
    const cancelStale = runAlbumDetailLoad({
      fetchDetail: () => staleReq.promise,
      onStart: () => {
        loadingDetail = true;
      },
      onSuccess: (d: AlbumDetailResult) => {
        linkStatus = d.status;
      },
      onError: () => {
        linkStatus = 'error';
      },
      onFinally: () => {
        loadingDetail = false;
      }
    });

    // Navigate to another album while the previous request is still in flight.
    cancelStale();
    linkStatus = 'pending';
    const nextReq = deferred<AlbumDetailResult>();
    runAlbumDetailLoad({
      fetchDetail: () => nextReq.promise,
      onStart: () => {
        loadingDetail = true;
      },
      onSuccess: (d: AlbumDetailResult) => {
        linkStatus = d.status;
      },
      onError: () => {
        linkStatus = 'error';
      },
      onFinally: () => {
        loadingDetail = false;
      }
    });

    // Stale request rejects while the new request is still in flight — must not set error or clear loadingDetail.
    staleReq.reject(new Error('stale failure'));
    await flushMicrotasks();

    expect(loadingDetail).toBe(true);
    expect(linkStatus).toBe('pending');

    nextReq.resolve({ status: 'linked', tracklist: null, grade: { graded: false } });
    await flushMicrotasks();

    expect(loadingDetail).toBe(false);
    expect(linkStatus).toBe('linked');
  });
});
