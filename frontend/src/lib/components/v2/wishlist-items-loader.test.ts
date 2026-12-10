import { afterEach, describe, expect, it, vi } from 'vitest';
import { fetchWishlist, type WishlistItem, type WishlistItemsResponse } from '#lib/api-client.ts';
import { createWishlistItemsLoader } from './wishlist-items-loader.ts';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function makeItem(id: number, status: WishlistItem['status'] = 'Pending'): WishlistItem {
  return {
    id,
    spotifyTrackId: `sp-${id}`,
    title: `Track ${id}`,
    artist: `Artist ${id}`,
    durationMs: 180_000,
    status,
    attemptCount: 0,
    createdAtUtc: '2026-12-09T00:00:00Z',
    updatedAtUtc: '2026-12-09T00:00:00Z'
  };
}

function makePage(items: WishlistItem[], total: number): WishlistItemsResponse {
  return { items, total, offset: 0, limit: 200 };
}

describe('fetchWishlist AbortSignal support', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('forwards the AbortSignal to fetch', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockResolvedValue(
      new Response(JSON.stringify({ items: [], total: 0 }), {
        status: 200,
        headers: { 'content-type': 'application/json' }
      })
    );
    vi.stubGlobal('fetch', fetchMock);

    const controller = new AbortController();
    await fetchWishlist('Pending', 0, 200, 'user', controller.signal);

    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [, init] = fetchMock.mock.calls[0];
    expect(init?.signal).toBe(controller.signal);
  });
});

describe('createWishlistItemsLoader', () => {
  it('aborts an earlier filter load and ignores its late response', async () => {
    type Filter = 'All' | 'Pending' | 'Failed';
    let filter: Filter = 'Pending';
    let loading = false;
    let error: string | null = null;
    let errorIsPermission = false;
    let items: WishlistItem[] = [];
    let total = 0;
    let albumFillItems: WishlistItem[] = [];
    let albumFillTotal = 0;

    const firstUser = deferred<WishlistItemsResponse>();
    const firstFill = deferred<WishlistItemsResponse>();
    const secondUser = deferred<WishlistItemsResponse>();
    const secondFill = deferred<WishlistItemsResponse>();
    const signals: AbortSignal[] = [];

    const fetchPage = vi.fn(
      (
        status: WishlistItem['status'] | undefined,
        _offset: number,
        _limit: number,
        source: 'user' | 'albumfill' | 'all',
        signal: AbortSignal
      ) => {
        signals.push(signal);
        if (status === 'Pending') {
          return source === 'user' ? firstUser.promise : firstFill.promise;
        }
        return source === 'user' ? secondUser.promise : secondFill.promise;
      }
    );

    const loader = createWishlistItemsLoader<Filter>({
      getFilter: () => filter,
      isAdmin: () => true,
      fetchPage,
      hasRequestsInFlight: () => false,
      isPermissionError: () => false,
      onLoadingChange: (next) => {
        loading = next;
      },
      onErrorChange: (nextError, isPerm) => {
        error = nextError;
        errorIsPermission = isPerm;
      },
      onSuccess: (res) => {
        items = res.items;
        total = res.total;
        albumFillItems = res.albumFillItems;
        albumFillTotal = res.albumFillTotal;
      },
      onErrorAnnounce: vi.fn()
    });

    const firstLoad = loader.loadItems(false, true);
    expect(loading).toBe(true);
    expect(signals).toHaveLength(2);
    expect(signals[0].aborted).toBe(false);

    filter = 'Failed';
    const secondLoad = loader.loadItems(false, true);
    expect(signals[0].aborted).toBe(true);
    expect(signals[1].aborted).toBe(true);

    const failedItem = makeItem(2, 'Failed');
    const failedFill = makeItem(20, 'Failed');
    secondUser.resolve(makePage([failedItem], 1));
    secondFill.resolve(makePage([failedFill], 1));
    await secondLoad;

    expect(loading).toBe(false);
    expect(items).toEqual([failedItem]);
    expect(total).toBe(1);
    expect(albumFillItems).toEqual([failedFill]);
    expect(albumFillTotal).toBe(1);
    expect(error).toBeNull();
    expect(errorIsPermission).toBe(false);

    // Late resolution of the superseded filter must not overwrite state.
    firstUser.resolve(makePage([makeItem(1, 'Pending')], 99));
    firstFill.resolve(makePage([makeItem(10, 'Pending')], 50));
    await firstLoad;

    expect(items).toEqual([failedItem]);
    expect(total).toBe(1);
    expect(albumFillItems).toEqual([failedFill]);
    expect(albumFillTotal).toBe(1);
    expect(loading).toBe(false);
    expect(error).toBeNull();
  });

  it('clears loading when a quiet poll supersedes an explicit load without flickering', async () => {
    let loading = false;
    const loadingHistory: boolean[] = [];
    let error: string | null = null;
    let items: WishlistItem[] = [];

    const explicitReq = deferred<WishlistItemsResponse>();
    const quietReq = deferred<WishlistItemsResponse>();
    let call = 0;

    const loader = createWishlistItemsLoader<'All'>({
      getFilter: () => 'All',
      isAdmin: () => false,
      fetchPage: () => {
        call += 1;
        return call === 1 ? explicitReq.promise : quietReq.promise;
      },
      hasRequestsInFlight: () => false,
      isPermissionError: () => false,
      onLoadingChange: (next) => {
        loading = next;
        loadingHistory.push(next);
      },
      onErrorChange: (nextError) => {
        error = nextError;
      },
      onSuccess: (res) => {
        items = res.items;
      },
      onErrorAnnounce: vi.fn()
    });

    const explicitLoad = loader.loadItems(false);
    expect(loading).toBe(true);

    // Quiet poll supersedes explicit load: does not re-set loading=true.
    const quietLoad = loader.loadItems(true);
    expect(loadingHistory).toEqual([true]);

    explicitReq.reject(new DOMException('Aborted', 'AbortError'));
    await explicitLoad;
    // Superseded explicit load must not clear loading while quiet poll is active.
    expect(loading).toBe(true);

    const fresh = makeItem(7, 'Downloaded');
    quietReq.resolve(makePage([fresh], 1));
    await quietLoad;

    expect(loading).toBe(false);
    expect(items).toEqual([fresh]);
    expect(error).toBeNull();
  });

  it('ignores stale errors and quiet poll failures while still clearing loading', async () => {
    let loading = false;
    let error: string | null = null;
    const onErrorAnnounce = vi.fn();

    const explicitReq = deferred<WishlistItemsResponse>();
    const quietReq = deferred<WishlistItemsResponse>();
    let call = 0;

    const loader = createWishlistItemsLoader<'All'>({
      getFilter: () => 'All',
      isAdmin: () => false,
      fetchPage: () => {
        call += 1;
        return call === 1 ? explicitReq.promise : quietReq.promise;
      },
      hasRequestsInFlight: () => false,
      isPermissionError: () => false,
      onLoadingChange: (next) => {
        loading = next;
      },
      onErrorChange: (nextError) => {
        error = nextError;
      },
      onSuccess: vi.fn(),
      onErrorAnnounce
    });

    const explicitLoad = loader.loadItems(false);
    const quietLoad = loader.loadItems(true);

    explicitReq.reject(new Error('Old network failure'));
    await explicitLoad;
    expect(error).toBeNull();

    quietReq.reject(new Error('Transient poll failure'));
    await quietLoad;

    expect(error).toBeNull();
    expect(onErrorAnnounce).not.toHaveBeenCalled();
    expect(loading).toBe(false);
  });
});
