import { describe, expect, it, vi } from 'vitest';
import type { WishlistItem, WishlistItemsResponse } from '#lib/api-client.ts';
import {
  createWishlistItemsLoader,
  WISHLIST_PAGE_SIZE,
  type WishlistPageSource
} from './wishlist-items-loader.ts';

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

function makePage(
  items: WishlistItem[],
  total: number,
  extra: Partial<WishlistItemsResponse> = {}
): WishlistItemsResponse {
  return {
    items,
    total,
    offset: extra.offset ?? 0,
    limit: extra.limit ?? WISHLIST_PAGE_SIZE,
    ...extra
  };
}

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
      getItems: () => items,
      getTotal: () => total,
      getAlbumFillItems: () => albumFillItems,
      getAlbumFillTotal: () => albumFillTotal,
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
      onLoadingMoreChange: vi.fn(),
      onLoadMoreErrorChange: vi.fn(),
      onSuccess: (res) => {
        items = res.items;
        total = res.total;
        albumFillItems = res.albumFillItems;
        albumFillTotal = res.albumFillTotal;
      },
      onAppendPage: vi.fn(),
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
      getItems: () => items,
      getTotal: () => items.length,
      getAlbumFillItems: () => [],
      getAlbumFillTotal: () => 0,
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
      onLoadingMoreChange: vi.fn(),
      onLoadMoreErrorChange: vi.fn(),
      onSuccess: (res) => {
        items = res.items;
      },
      onAppendPage: vi.fn(),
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

  it('ignores a stale error, but reports a poll failure that took over a load the person asked for', async () => {
    let loading = false;
    let error: string | null = null;
    const onErrorAnnounce = vi.fn();

    const explicitReq = deferred<WishlistItemsResponse>();
    const quietReq = deferred<WishlistItemsResponse>();
    let call = 0;

    const loader = createWishlistItemsLoader<'All'>({
      getFilter: () => 'All',
      isAdmin: () => false,
      getItems: () => [],
      getTotal: () => 0,
      getAlbumFillItems: () => [],
      getAlbumFillTotal: () => 0,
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
      onLoadingMoreChange: vi.fn(),
      onLoadMoreErrorChange: vi.fn(),
      onSuccess: vi.fn(),
      onAppendPage: vi.fn(),
      onErrorAnnounce
    });

    const explicitLoad = loader.loadItems(false);
    const quietLoad = loader.loadItems(true);

    explicitReq.reject(new Error('Old network failure'));
    await explicitLoad;
    expect(error).toBeNull();

    quietReq.reject(new Error('Transient poll failure'));
    await quietLoad;

    expect(error).toBe('Transient poll failure');
    expect(onErrorAnnounce).toHaveBeenCalledTimes(1);
    expect(loading).toBe(false);

    // Nobody waits for the next poll, so its failure stays quiet.
    await loader.loadItems(true);
    expect(onErrorAnnounce).toHaveBeenCalledTimes(1);
  });

  it('advances offset on loadMore for user and albumfill and deduplicates by item id', async () => {
    let items: WishlistItem[] = [makeItem(1), makeItem(2)];
    let total = 5;
    let failedCount = 1;
    let albumFillItems: WishlistItem[] = [makeItem(101), makeItem(102)];
    let albumFillTotal = 4;
    const loadingMoreState: Record<WishlistPageSource, boolean> = { user: false, albumfill: false };

    const fetchPage = vi.fn(
      (
        _status: WishlistItem['status'] | undefined,
        offset: number,
        limit: number,
        source: 'user' | 'albumfill' | 'all'
      ) => {
        if (source === 'user') {
          // Simulate a new row shifting offset so id=2 reappears in the next page.
          return Promise.resolve(
            makePage([makeItem(2), makeItem(3), makeItem(4)], 5, {
              offset,
              limit,
              failedCount: 3
            })
          );
        }
        return Promise.resolve(
          makePage([makeItem(102), makeItem(103), makeItem(104)], 4, { offset, limit })
        );
      }
    );

    const loader = createWishlistItemsLoader<'All'>({
      getFilter: () => 'All',
      isAdmin: () => true,
      getItems: () => items,
      getTotal: () => total,
      getAlbumFillItems: () => albumFillItems,
      getAlbumFillTotal: () => albumFillTotal,
      fetchPage,
      hasRequestsInFlight: () => false,
      isPermissionError: () => false,
      onLoadingChange: vi.fn(),
      onErrorChange: vi.fn(),
      onLoadingMoreChange: (source, next) => {
        loadingMoreState[source] = next;
      },
      onLoadMoreErrorChange: vi.fn(),
      onSuccess: vi.fn(),
      onAppendPage: (source, nextItems, nextTotal, nextFailedCount) => {
        if (source === 'user') {
          items = nextItems;
          total = nextTotal;
          if (nextFailedCount != null) failedCount = nextFailedCount;
        } else {
          albumFillItems = nextItems;
          albumFillTotal = nextTotal;
        }
      },
      onErrorAnnounce: vi.fn()
    });

    await loader.loadMore('user');
    expect(fetchPage).toHaveBeenCalledWith(
      undefined,
      2,
      WISHLIST_PAGE_SIZE,
      'user',
      expect.any(AbortSignal)
    );
    expect(items.map((i) => i.id)).toEqual([1, 2, 3, 4]);
    expect(total).toBe(5);
    expect(failedCount).toBe(3);
    expect(loadingMoreState.user).toBe(false);

    await loader.loadMore('albumfill');
    expect(fetchPage).toHaveBeenCalledWith(
      undefined,
      2,
      WISHLIST_PAGE_SIZE,
      'albumfill',
      expect.any(AbortSignal)
    );
    expect(albumFillItems.map((i) => i.id)).toEqual([101, 102, 103, 104]);
    expect(albumFillTotal).toBe(4);
    expect(loadingMoreState.albumfill).toBe(false);
  });

  describe('a quiet poll and "load more" at the same time', () => {
    function setup() {
      const items = Array.from({ length: WISHLIST_PAGE_SIZE }, (_, i) => makeItem(i + 1));
      const state = { items, total: 300 };
      const answers: { offset: number; signal: AbortSignal; answer: () => void }[] = [];
      const loader = createWishlistItemsLoader<'All'>({
        getFilter: () => 'All',
        isAdmin: () => false,
        getItems: () => state.items,
        getTotal: () => state.total,
        getAlbumFillItems: () => [],
        getAlbumFillTotal: () => 0,
        fetchPage: (_status, offset, _limit, _source, signal) => {
          const req = deferred<WishlistItemsResponse>();
          const page = offset === 0 ? items : [makeItem(offset + 1)];
          answers.push({ offset, signal, answer: () => req.resolve(makePage(page, 300)) });
          return req.promise;
        },
        hasRequestsInFlight: () => false,
        isPermissionError: () => false,
        onLoadingChange: vi.fn(),
        onErrorChange: vi.fn(),
        onLoadingMoreChange: vi.fn(),
        onLoadMoreErrorChange: vi.fn(),
        onSuccess: (res) => {
          state.items = res.items;
        },
        onAppendPage: (_source, next) => {
          state.items = next;
        },
        onErrorAnnounce: vi.fn()
      });
      return { loader, state, answers };
    }

    it('holds the poll back until the page is in', async () => {
      const { loader, state, answers } = setup();
      const more = loader.loadMore('user');
      await loader.loadItems(true);
      expect(answers.map((a) => a.offset)).toEqual([WISHLIST_PAGE_SIZE]);

      answers[0].answer();
      await more;
      expect(state.items).toHaveLength(WISHLIST_PAGE_SIZE + 1);
      expect(answers.map((a) => a.offset)).toEqual([WISHLIST_PAGE_SIZE, 0]);
    });

    it('drops a poll that was asked for before the page', async () => {
      const { loader, state, answers } = setup();
      const poll = loader.loadItems(true);
      const more = loader.loadMore('user');
      expect(answers[0].signal.aborted).toBe(true);

      answers[1].answer();
      await more;
      answers[0].answer();
      await poll;
      expect(state.items).toHaveLength(WISHLIST_PAGE_SIZE + 1);
    });
  });

  it('aborts in-flight loadMore when switching filters via loadItems', async () => {
    type Filter = 'All' | 'Failed';
    let filter: Filter = 'All';
    let items: WishlistItem[] = [makeItem(1)];
    let total = 300;
    let loadingMoreUser = false;
    let loadMoreUserError: string | null = null;

    const loadMoreReq = deferred<WishlistItemsResponse>();
    const filterReq = deferred<WishlistItemsResponse>();
    let loadMoreSignal: AbortSignal | null = null;

    const fetchPage = vi.fn(
      (
        status: WishlistItem['status'] | undefined,
        offset: number,
        _limit: number,
        _source: 'user' | 'albumfill' | 'all',
        signal: AbortSignal
      ) => {
        if (offset > 0) {
          loadMoreSignal = signal;
          return loadMoreReq.promise;
        }
        if (status === 'Failed') return filterReq.promise;
        return Promise.resolve(makePage([makeItem(1)], 300));
      }
    );

    const loader = createWishlistItemsLoader<Filter>({
      getFilter: () => filter,
      isAdmin: () => false,
      getItems: () => items,
      getTotal: () => total,
      getAlbumFillItems: () => [],
      getAlbumFillTotal: () => 0,
      fetchPage,
      hasRequestsInFlight: () => false,
      isPermissionError: () => false,
      onLoadingChange: vi.fn(),
      onErrorChange: vi.fn(),
      onLoadingMoreChange: (source, next) => {
        if (source === 'user') loadingMoreUser = next;
      },
      onLoadMoreErrorChange: (source, next) => {
        if (source === 'user') loadMoreUserError = next;
      },
      onSuccess: (res) => {
        items = res.items;
        total = res.total;
      },
      onAppendPage: (source, nextItems, nextTotal) => {
        if (source === 'user') {
          items = nextItems;
          total = nextTotal;
        }
      },
      onErrorAnnounce: vi.fn()
    });

    const morePromise = loader.loadMore('user');
    expect(loadingMoreUser).toBe(true);
    expect(loadMoreSignal).not.toBeNull();
    expect(loadMoreSignal!.aborted).toBe(false);

    filter = 'Failed';
    const reloadPromise = loader.loadItems(false, true);
    expect(loadMoreSignal!.aborted).toBe(true);
    expect(loadingMoreUser).toBe(false);

    const onlyFailed = makeItem(99, 'Failed');
    filterReq.resolve(makePage([onlyFailed], 1));
    await reloadPromise;

    // Late loadMore response must be ignored.
    loadMoreReq.resolve(makePage([makeItem(201)], 300, { offset: 1 }));
    await morePromise;

    expect(items).toEqual([onlyFailed]);
    expect(total).toBe(1);
    expect(loadingMoreUser).toBe(false);
    expect(loadMoreUserError).toBeNull();
  });

  it('preserves loaded page depth during quiet reloads', async () => {
    let items: WishlistItem[] = Array.from({ length: 250 }, (_, idx) => makeItem(idx + 1));
    let total = 450;
    let failedCount = 0;

    const page0 = Array.from({ length: WISHLIST_PAGE_SIZE }, (_, idx) =>
      makeItem(idx + 1, idx < 5 ? 'Failed' : 'Pending')
    );
    const page1 = Array.from({ length: WISHLIST_PAGE_SIZE }, (_, idx) =>
      makeItem(WISHLIST_PAGE_SIZE + idx + 1, 'Pending')
    );

    const fetchPage = vi.fn(
      (
        _status: WishlistItem['status'] | undefined,
        offset: number,
        limit: number,
        _source: 'user' | 'albumfill' | 'all'
      ) => {
        if (offset === 0) {
          return Promise.resolve(makePage(page0, 450, { offset, limit, failedCount: 12 }));
        }
        return Promise.resolve(makePage(page1, 450, { offset, limit, failedCount: 12 }));
      }
    );

    const loader = createWishlistItemsLoader<'All'>({
      getFilter: () => 'All',
      isAdmin: () => false,
      getItems: () => items,
      getTotal: () => total,
      getAlbumFillItems: () => [],
      getAlbumFillTotal: () => 0,
      fetchPage,
      hasRequestsInFlight: () => false,
      isPermissionError: () => false,
      onLoadingChange: vi.fn(),
      onErrorChange: vi.fn(),
      onLoadingMoreChange: vi.fn(),
      onLoadMoreErrorChange: vi.fn(),
      onSuccess: (res) => {
        items = res.items;
        total = res.total;
        failedCount = res.failedCount;
      },
      onAppendPage: vi.fn(),
      onErrorAnnounce: vi.fn()
    });

    await loader.loadItems(true);

    expect(fetchPage).toHaveBeenCalledTimes(2);
    expect(fetchPage).toHaveBeenNthCalledWith(
      1,
      undefined,
      0,
      WISHLIST_PAGE_SIZE,
      'user',
      expect.any(AbortSignal)
    );
    expect(fetchPage).toHaveBeenNthCalledWith(
      2,
      undefined,
      WISHLIST_PAGE_SIZE,
      WISHLIST_PAGE_SIZE,
      'user',
      expect.any(AbortSignal)
    );
    expect(items).toHaveLength(400);
    expect(total).toBe(450);
    expect(failedCount).toBe(12);
  });

  it('preserves already-loaded rows and surfaces inline error when loadMore fails', async () => {
    const initial = [makeItem(1), makeItem(2)];
    let items: WishlistItem[] = [...initial];
    let total = 250;
    let loadingMoreUser = false;
    let loadMoreUserError: string | null = null;
    const onErrorAnnounce = vi.fn();

    const loader = createWishlistItemsLoader<'All'>({
      getFilter: () => 'All',
      isAdmin: () => false,
      getItems: () => items,
      getTotal: () => total,
      getAlbumFillItems: () => [],
      getAlbumFillTotal: () => 0,
      fetchPage: () => Promise.reject(new Error('Gateway timeout')),
      hasRequestsInFlight: () => false,
      isPermissionError: () => false,
      onLoadingChange: vi.fn(),
      onErrorChange: vi.fn(),
      onLoadingMoreChange: (source, next) => {
        if (source === 'user') loadingMoreUser = next;
      },
      onLoadMoreErrorChange: (source, next) => {
        if (source === 'user') loadMoreUserError = next;
      },
      onSuccess: vi.fn(),
      onAppendPage: (source, nextItems, nextTotal) => {
        if (source === 'user') {
          items = nextItems;
          total = nextTotal;
        }
      },
      onErrorAnnounce
    });

    await loader.loadMore('user');

    expect(items).toEqual(initial);
    expect(total).toBe(250);
    expect(loadingMoreUser).toBe(false);
    expect(loadMoreUserError).toBe('Gateway timeout');
    expect(onErrorAnnounce).toHaveBeenCalledWith('Gateway timeout', 'user');
  });

  it('passes albumfill source to onErrorAnnounce on albumfill loadMore failure and omits source on loadItems failure', async () => {
    const onErrorAnnounce = vi.fn();

    const loader = createWishlistItemsLoader<'All'>({
      getFilter: () => 'All',
      isAdmin: () => true,
      getItems: () => [],
      getTotal: () => 0,
      getAlbumFillItems: () => [makeItem(101)],
      getAlbumFillTotal: () => 10,
      fetchPage: (_status, _offset, _limit, source) =>
        Promise.reject(
          new Error(source === 'albumfill' ? 'Album fill unavailable' : 'Initial load failed')
        ),
      hasRequestsInFlight: () => false,
      isPermissionError: () => false,
      onLoadingChange: vi.fn(),
      onErrorChange: vi.fn(),
      onLoadingMoreChange: vi.fn(),
      onLoadMoreErrorChange: vi.fn(),
      onSuccess: vi.fn(),
      onAppendPage: vi.fn(),
      onErrorAnnounce
    });

    await loader.loadMore('albumfill');
    expect(onErrorAnnounce).toHaveBeenLastCalledWith('Album fill unavailable', 'albumfill');

    await loader.loadItems(false);
    expect(onErrorAnnounce).toHaveBeenLastCalledWith('Initial load failed');
  });
});
