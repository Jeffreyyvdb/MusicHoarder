import { describe, expect, it, vi } from 'vitest';
import type { WishlistItem, WishlistItemsResponse } from '#lib/api-client.ts';
import {
  createWishlistItemsLoader,
  WISHLIST_PAGE_SIZE,
  type WishlistItemsLoaderDeps,
  type WishlistPageSource
} from './wishlist-items-loader.ts';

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

function createHarness<TFilter extends string>(
  options: {
    filter?: TFilter;
    admin?: boolean;
    items?: WishlistItem[];
    total?: number;
    albumFillItems?: WishlistItem[];
    albumFillTotal?: number;
    fetchPage?: WishlistItemsLoaderDeps<TFilter>['fetchPage'];
  } = {}
) {
  const state = {
    filter: (options.filter ?? 'All') as TFilter,
    admin: options.admin ?? false,
    loading: false,
    loadingHistory: [] as boolean[],
    error: null as string | null,
    errorIsPermission: false,
    items: options.items ?? [],
    total: options.total ?? options.items?.length ?? 0,
    albumFillItems: options.albumFillItems ?? [],
    albumFillTotal: options.albumFillTotal ?? 0,
    failedCount: 0,
    loadingMore: { user: false, albumfill: false } as Record<WishlistPageSource, boolean>,
    loadMoreError: { user: null, albumfill: null } as Record<WishlistPageSource, string | null>
  };

  const fetchPage = vi.fn(options.fetchPage ?? (async () => makePage(state.items, state.total)));
  const onErrorAnnounce = vi.fn();

  const loader = createWishlistItemsLoader<TFilter>({
    getFilter: () => state.filter,
    isAdmin: () => state.admin,
    getItems: () => state.items,
    getTotal: () => state.total,
    getAlbumFillItems: () => state.albumFillItems,
    getAlbumFillTotal: () => state.albumFillTotal,
    fetchPage,
    hasRequestsInFlight: () => false,
    isPermissionError: () => false,
    onLoadingChange: (next) => {
      state.loading = next;
      state.loadingHistory.push(next);
    },
    onErrorChange: (nextError, isPerm) => {
      state.error = nextError;
      state.errorIsPermission = isPerm;
    },
    onLoadingMoreChange: (source, next) => {
      state.loadingMore[source] = next;
    },
    onLoadMoreErrorChange: (source, next) => {
      state.loadMoreError[source] = next;
    },
    onSuccess: (res) => {
      state.items = res.items;
      state.total = res.total;
      state.failedCount = res.failedCount;
      state.albumFillItems = res.albumFillItems;
      state.albumFillTotal = res.albumFillTotal;
    },
    onAppendPage: (source, nextItems, nextTotal, nextFailedCount) => {
      if (source === 'user') {
        state.items = nextItems;
        state.total = nextTotal;
        if (nextFailedCount != null) state.failedCount = nextFailedCount;
      } else {
        state.albumFillItems = nextItems;
        state.albumFillTotal = nextTotal;
      }
    },
    onErrorAnnounce
  });

  return { state, loader, fetchPage, onErrorAnnounce };
}

describe('createWishlistItemsLoader', () => {
  it('aborts an earlier filter load and ignores its late response', async () => {
    type Filter = 'All' | 'Pending' | 'Failed';
    const firstUser = Promise.withResolvers<WishlistItemsResponse>();
    const firstFill = Promise.withResolvers<WishlistItemsResponse>();
    const secondUser = Promise.withResolvers<WishlistItemsResponse>();
    const secondFill = Promise.withResolvers<WishlistItemsResponse>();
    const signals: AbortSignal[] = [];

    const { state, loader } = createHarness<Filter>({
      filter: 'Pending',
      admin: true,
      fetchPage: (status, _offset, _limit, source, signal) => {
        signals.push(signal);
        if (status === 'Pending') {
          return source === 'user' ? firstUser.promise : firstFill.promise;
        }
        return source === 'user' ? secondUser.promise : secondFill.promise;
      }
    });

    const firstLoad = loader.loadItems(false, true);
    expect(state.loading).toBe(true);
    expect(signals).toHaveLength(2);
    expect(signals[0].aborted).toBe(false);

    state.filter = 'Failed';
    const secondLoad = loader.loadItems(false, true);
    expect(signals[0].aborted).toBe(true);
    expect(signals[1].aborted).toBe(true);

    const failedItem = makeItem(2, 'Failed');
    const failedFill = makeItem(20, 'Failed');
    secondUser.resolve(makePage([failedItem], 1));
    secondFill.resolve(makePage([failedFill], 1));
    await secondLoad;

    expect(state.loading).toBe(false);
    expect(state.items).toEqual([failedItem]);
    expect(state.total).toBe(1);
    expect(state.albumFillItems).toEqual([failedFill]);
    expect(state.albumFillTotal).toBe(1);
    expect(state.error).toBeNull();
    expect(state.errorIsPermission).toBe(false);

    // Late resolution of the superseded filter must not overwrite state.
    firstUser.resolve(makePage([makeItem(1, 'Pending')], 99));
    firstFill.resolve(makePage([makeItem(10, 'Pending')], 50));
    await firstLoad;

    expect(state.items).toEqual([failedItem]);
    expect(state.total).toBe(1);
    expect(state.albumFillItems).toEqual([failedFill]);
    expect(state.albumFillTotal).toBe(1);
    expect(state.loading).toBe(false);
    expect(state.error).toBeNull();
  });

  it('clears loading when a quiet poll supersedes an explicit load without flickering', async () => {
    const explicitReq = Promise.withResolvers<WishlistItemsResponse>();
    const quietReq = Promise.withResolvers<WishlistItemsResponse>();
    let call = 0;

    const { state, loader } = createHarness<'All'>({
      filter: 'All',
      fetchPage: () => {
        call += 1;
        return call === 1 ? explicitReq.promise : quietReq.promise;
      }
    });

    const explicitLoad = loader.loadItems(false);
    expect(state.loading).toBe(true);

    // Quiet poll supersedes explicit load: does not re-set loading=true.
    const quietLoad = loader.loadItems(true);
    expect(state.loadingHistory).toEqual([true]);

    explicitReq.reject(new DOMException('Aborted', 'AbortError'));
    await explicitLoad;
    // Superseded explicit load must not clear loading while quiet poll is active.
    expect(state.loading).toBe(true);

    const fresh = makeItem(7, 'Downloaded');
    quietReq.resolve(makePage([fresh], 1));
    await quietLoad;

    expect(state.loading).toBe(false);
    expect(state.items).toEqual([fresh]);
    expect(state.error).toBeNull();
  });

  it('ignores a stale error, but reports a poll failure that took over a load the person asked for', async () => {
    const explicitReq = Promise.withResolvers<WishlistItemsResponse>();
    const quietReq = Promise.withResolvers<WishlistItemsResponse>();
    let call = 0;

    const { state, loader, onErrorAnnounce } = createHarness<'All'>({
      filter: 'All',
      fetchPage: () => {
        call += 1;
        return call === 1 ? explicitReq.promise : quietReq.promise;
      }
    });

    const explicitLoad = loader.loadItems(false);
    const quietLoad = loader.loadItems(true);

    explicitReq.reject(new Error('Old network failure'));
    await explicitLoad;
    expect(state.error).toBeNull();

    quietReq.reject(new Error('Transient poll failure'));
    await quietLoad;

    expect(state.error).toBe('Transient poll failure');
    expect(onErrorAnnounce).toHaveBeenCalledTimes(1);
    expect(state.loading).toBe(false);

    // Nobody waits for the next poll, so its failure stays quiet.
    await loader.loadItems(true);
    expect(onErrorAnnounce).toHaveBeenCalledTimes(1);
  });

  it('advances offset on loadMore for user and albumfill and deduplicates by item id', async () => {
    const { state, loader, fetchPage } = createHarness<'All'>({
      filter: 'All',
      admin: true,
      items: [makeItem(1), makeItem(2)],
      total: 5,
      albumFillItems: [makeItem(101), makeItem(102)],
      albumFillTotal: 4,
      fetchPage: (_status, offset, limit, source) => {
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
    });
    state.failedCount = 1;

    await loader.loadMore('user');
    expect(fetchPage).toHaveBeenCalledWith(
      undefined,
      2,
      WISHLIST_PAGE_SIZE,
      'user',
      expect.any(AbortSignal)
    );
    expect(state.items.map((i) => i.id)).toEqual([1, 2, 3, 4]);
    expect(state.total).toBe(5);
    expect(state.failedCount).toBe(3);
    expect(state.loadingMore.user).toBe(false);

    await loader.loadMore('albumfill');
    expect(fetchPage).toHaveBeenCalledWith(
      undefined,
      2,
      WISHLIST_PAGE_SIZE,
      'albumfill',
      expect.any(AbortSignal)
    );
    expect(state.albumFillItems.map((i) => i.id)).toEqual([101, 102, 103, 104]);
    expect(state.albumFillTotal).toBe(4);
    expect(state.loadingMore.albumfill).toBe(false);
  });

  describe('a quiet poll and "load more" at the same time', () => {
    function setup() {
      const items = Array.from({ length: WISHLIST_PAGE_SIZE }, (_, i) => makeItem(i + 1));
      const answers: { offset: number; signal: AbortSignal; answer: () => void }[] = [];
      const { state, loader } = createHarness<'All'>({
        filter: 'All',
        items,
        total: 300,
        fetchPage: (_status, offset, _limit, _source, signal) => {
          const req = Promise.withResolvers<WishlistItemsResponse>();
          const page = offset === 0 ? items : [makeItem(offset + 1)];
          answers.push({ offset, signal, answer: () => req.resolve(makePage(page, 300)) });
          return req.promise;
        }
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
    const loadMoreReq = Promise.withResolvers<WishlistItemsResponse>();
    const filterReq = Promise.withResolvers<WishlistItemsResponse>();
    let loadMoreSignal: AbortSignal | null = null;

    const { state, loader } = createHarness<Filter>({
      filter: 'All',
      items: [makeItem(1)],
      total: 300,
      fetchPage: (status, offset, _limit, _source, signal) => {
        if (offset > 0) {
          loadMoreSignal = signal;
          return loadMoreReq.promise;
        }
        if (status === 'Failed') return filterReq.promise;
        return Promise.resolve(makePage([makeItem(1)], 300));
      }
    });

    const morePromise = loader.loadMore('user');
    expect(state.loadingMore.user).toBe(true);
    expect(loadMoreSignal).not.toBeNull();
    expect(loadMoreSignal!.aborted).toBe(false);

    state.filter = 'Failed';
    const reloadPromise = loader.loadItems(false, true);
    expect(loadMoreSignal!.aborted).toBe(true);
    expect(state.loadingMore.user).toBe(false);

    const onlyFailed = makeItem(99, 'Failed');
    filterReq.resolve(makePage([onlyFailed], 1));
    await reloadPromise;

    // Late loadMore response must be ignored.
    loadMoreReq.resolve(makePage([makeItem(201)], 300, { offset: 1 }));
    await morePromise;

    expect(state.items).toEqual([onlyFailed]);
    expect(state.total).toBe(1);
    expect(state.loadingMore.user).toBe(false);
    expect(state.loadMoreError.user).toBeNull();
  });

  it('preserves loaded page depth during quiet reloads', async () => {
    const page0 = Array.from({ length: WISHLIST_PAGE_SIZE }, (_, idx) =>
      makeItem(idx + 1, idx < 5 ? 'Failed' : 'Pending')
    );
    const page1 = Array.from({ length: WISHLIST_PAGE_SIZE }, (_, idx) =>
      makeItem(WISHLIST_PAGE_SIZE + idx + 1, 'Pending')
    );

    const { state, loader, fetchPage } = createHarness<'All'>({
      filter: 'All',
      items: Array.from({ length: 250 }, (_, idx) => makeItem(idx + 1)),
      total: 450,
      fetchPage: (_status, offset, limit) => {
        if (offset === 0) {
          return Promise.resolve(makePage(page0, 450, { offset, limit, failedCount: 12 }));
        }
        return Promise.resolve(makePage(page1, 450, { offset, limit, failedCount: 12 }));
      }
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
    expect(state.items).toHaveLength(400);
    expect(state.total).toBe(450);
    expect(state.failedCount).toBe(12);
  });

  it('preserves already-loaded rows and surfaces inline error when loadMore fails', async () => {
    const initial = [makeItem(1), makeItem(2)];
    const { state, loader, onErrorAnnounce } = createHarness<'All'>({
      filter: 'All',
      items: [...initial],
      total: 250,
      fetchPage: () => Promise.reject(new Error('Gateway timeout'))
    });

    await loader.loadMore('user');

    expect(state.items).toEqual(initial);
    expect(state.total).toBe(250);
    expect(state.loadingMore.user).toBe(false);
    expect(state.loadMoreError.user).toBe('Gateway timeout');
    expect(onErrorAnnounce).toHaveBeenCalledWith('Gateway timeout', 'user');
  });

  it('passes albumfill source to onErrorAnnounce on albumfill loadMore failure and omits source on loadItems failure', async () => {
    const { loader, onErrorAnnounce } = createHarness<'All'>({
      filter: 'All',
      admin: true,
      albumFillItems: [makeItem(101)],
      albumFillTotal: 10,
      fetchPage: (_status, _offset, _limit, source) =>
        Promise.reject(
          new Error(source === 'albumfill' ? 'Album fill unavailable' : 'Initial load failed')
        )
    });

    await loader.loadMore('albumfill');
    expect(onErrorAnnounce).toHaveBeenLastCalledWith('Album fill unavailable', 'albumfill');

    await loader.loadItems(false);
    expect(onErrorAnnounce).toHaveBeenLastCalledWith('Initial load failed');
  });
});
