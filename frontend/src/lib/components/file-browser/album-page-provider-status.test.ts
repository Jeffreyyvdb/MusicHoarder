import { beforeEach, describe, expect, it, vi } from 'vitest';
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

async function flushMicrotasks(): Promise<void> {
  await Promise.resolve();
  await Promise.resolve();
  await Promise.resolve();
}

describe('AlbumPage provider status presentation', () => {
  it('formats status line across pending, error, localOnly, and linked states', () => {
    expect(
      formatAlbumStatusLine({
        linkStatus: 'pending',
        sourceLabels: [],
        completeness: null
      })
    ).toBe('Checking providers…');

    expect(
      formatAlbumStatusLine({
        linkStatus: 'error',
        sourceLabels: [],
        completeness: null
      })
    ).toBe('Could not check providers');

    expect(
      formatAlbumStatusLine({
        linkStatus: 'localOnly',
        sourceLabels: [],
        completeness: null
      })
    ).toBe('Local only');

    expect(
      formatAlbumStatusLine({
        linkStatus: 'linked',
        sourceLabels: ['Spotify', 'Deezer'],
        completeness: { owned: 8, total: 10 }
      })
    ).toBe('Linked · Spotify, Deezer · 8/10');

    expect(
      formatAlbumStatusLine({
        linkStatus: 'linked',
        sourceLabels: [],
        completeness: null
      })
    ).toBe('Linked');
  });
});

describe('runAlbumDetailLoad transitions', () => {
  let linkStatus: 'linked' | 'localOnly' | 'pending' | 'error' = 'pending';

  beforeEach(() => {
    linkStatus = 'pending';
  });

  function start(promise: Promise<AlbumDetailResult>) {
    return runAlbumDetailLoad({
      fetchDetail: () => promise,
      onSuccess: (d: AlbumDetailResult) => {
        linkStatus = d.status;
      },
      onError: () => {
        linkStatus = 'error';
      }
    });
  }

  it('transitions pending -> error on failure, then retries into linked', async () => {
    const first = Promise.withResolvers<AlbumDetailResult>();
    start(first.promise);

    expect(linkStatus).toBe('pending');

    first.reject(new Error('500 Internal Server Error'));
    await flushMicrotasks();

    expect(linkStatus).toBe('error');
    expect(albumSheetStatusValue(linkStatus)).toBe('Could not check providers');

    // Retry resets to pending before fetching again.
    linkStatus = 'pending';
    const retry = Promise.withResolvers<AlbumDetailResult>();
    start(retry.promise);

    expect(linkStatus).toBe('pending');
    expect(albumSheetStatusValue(linkStatus)).toBe('Checking providers…');

    retry.resolve({ status: 'linked', tracklist: null, grade: { graded: false } });
    await flushMicrotasks();

    expect(linkStatus).toBe('linked');
  });

  it('drops stale success, error, and finally callbacks when cancelled on navigation', async () => {
    const staleReq = Promise.withResolvers<AlbumDetailResult>();
    const cancelStale = start(staleReq.promise);

    // Navigate to another album while the previous request is still in flight.
    cancelStale();
    linkStatus = 'pending';
    const nextReq = Promise.withResolvers<AlbumDetailResult>();
    start(nextReq.promise);

    // Stale request rejects while the new request is still in flight — must not set error.
    staleReq.reject(new Error('stale failure'));
    await flushMicrotasks();

    expect(linkStatus).toBe('pending');

    nextReq.resolve({ status: 'linked', tracklist: null, grade: { graded: false } });
    await flushMicrotasks();

    expect(linkStatus).toBe('linked');
  });
});
