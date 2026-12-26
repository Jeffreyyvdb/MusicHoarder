import { describe, expect, it, vi } from 'vitest';
import type { WishlistItem, WishlistItemsResponse } from '#lib/api-client.ts';
import {
  createWishlistItemsLoader,
  WISHLIST_PAGE_CONCURRENCY,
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
    hasOutstanding: undefined as boolean | undefined,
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
      state.hasOutstanding = res.hasOutstanding;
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

  it('fetches remaining pages concurrently up to WISHLIST_PAGE_CONCURRENCY after page 0', async () => {
    const totalPages = 10;
    const total = totalPages * WISHLIST_PAGE_SIZE;
    const pending = new Map<
      number,
      ReturnType<typeof Promise.withResolvers<WishlistItemsResponse>>
    >();
    const startedOffsets: number[] = [];
    let inFlight = 0;
    let maxInFlight = 0;

    const { state, loader } = createHarness<'All'>({
      filter: 'All',
      items: Array.from({ length: total }, (_, idx) => makeItem(idx + 1)),
      total,
      fetchPage: (_status, offset) => {
        startedOffsets.push(offset);
        inFlight += 1;
        maxInFlight = Math.max(maxInFlight, inFlight);
        const deferred = Promise.withResolvers<WishlistItemsResponse>();
        pending.set(offset, deferred);
        return deferred.promise;
      }
    });

    const resolveOffset = (offset: number) => {
      const deferred = pending.get(offset);
      if (!deferred) throw new Error(`No pending request for offset ${offset}`);
      pending.delete(offset);
      inFlight -= 1;
      const pageItems = Array.from({ length: WISHLIST_PAGE_SIZE }, (_, idx) =>
        makeItem(offset + idx + 1)
      );
      deferred.resolve(makePage(pageItems, total, { offset }));
    };

    const loadPromise = loader.loadItems(true);

    // Page 0 must be fetched alone first to learn total/metadata.
    expect(startedOffsets).toEqual([0]);
    expect(maxInFlight).toBe(1);

    resolveOffset(0);
    await Promise.resolve();
    await Promise.resolve();

    // Remaining pages start concurrently up to WISHLIST_PAGE_CONCURRENCY.
    expect(inFlight).toBe(WISHLIST_PAGE_CONCURRENCY);
    expect(maxInFlight).toBe(WISHLIST_PAGE_CONCURRENCY);
    expect(startedOffsets).toEqual([
      0,
      WISHLIST_PAGE_SIZE,
      WISHLIST_PAGE_SIZE * 2,
      WISHLIST_PAGE_SIZE * 3,
      WISHLIST_PAGE_SIZE * 4
    ]);

    // Drain remaining pages as they become in-flight.
    while (pending.size > 0) {
      const batch = [...pending.keys()];
      for (const offset of batch) resolveOffset(offset);
      await Promise.resolve();
      await Promise.resolve();
    }

    await loadPromise;

    expect(maxInFlight).toBe(WISHLIST_PAGE_CONCURRENCY);
    expect(startedOffsets).toHaveLength(totalPages);
    expect(state.items).toHaveLength(total);
    expect(state.items[0].id).toBe(1);
    expect(state.items[total - 1].id).toBe(total);
  });

  it('merges out-of-order parallel pages in strict offset order with single-pass deduplication and metadata precedence', async () => {
    const total = WISHLIST_PAGE_SIZE * 4;
    const resolvers = new Map<
      number,
      ReturnType<typeof Promise.withResolvers<WishlistItemsResponse>>
    >();

    const { state, loader } = createHarness<'All'>({
      filter: 'All',
      items: Array.from({ length: total }, (_, idx) => makeItem(idx + 1)),
      total,
      fetchPage: (_status, offset) => {
        const deferred = Promise.withResolvers<WishlistItemsResponse>();
        resolvers.set(offset, deferred);
        return deferred.promise;
      }
    });

    const page0 = Array.from({ length: WISHLIST_PAGE_SIZE }, (_, idx) =>
      makeItem(idx + 1, idx === WISHLIST_PAGE_SIZE - 1 ? 'Downloaded' : 'Pending')
    );
    // Page 1 repeats page 0's last item (id=200) with a stale status, simulating shifted offsets.
    const page1 = [
      makeItem(WISHLIST_PAGE_SIZE, 'Pending'),
      ...Array.from({ length: WISHLIST_PAGE_SIZE - 1 }, (_, idx) =>
        makeItem(WISHLIST_PAGE_SIZE + idx + 1, 'Pending')
      )
    ];
    // Page 2 repeats page 1's last item (id=399).
    const page2 = [
      makeItem(WISHLIST_PAGE_SIZE * 2 - 1, 'Failed'),
      ...Array.from({ length: WISHLIST_PAGE_SIZE - 1 }, (_, idx) =>
        makeItem(WISHLIST_PAGE_SIZE * 2 + idx, 'Pending')
      )
    ];
    const page3 = Array.from({ length: 50 }, (_, idx) =>
      makeItem(WISHLIST_PAGE_SIZE * 3 + idx, 'Pending')
    );

    const loadPromise = loader.loadItems(true);

    resolvers.get(0)!.resolve(
      makePage(page0, total, {
        offset: 0,
        failedCount: 3,
        hasOutstanding: true
      })
    );
    await Promise.resolve();
    await Promise.resolve();

    // Resolve pages 1..3 out of order: page 3 first, then page 1, then page 2.
    resolvers.get(WISHLIST_PAGE_SIZE * 3)!.resolve(
      makePage(page3, 648, {
        offset: WISHLIST_PAGE_SIZE * 3
      })
    );
    resolvers.get(WISHLIST_PAGE_SIZE)!.resolve(
      makePage(page1, 650, {
        offset: WISHLIST_PAGE_SIZE,
        failedCount: 7,
        hasOutstanding: true
      })
    );
    resolvers.get(WISHLIST_PAGE_SIZE * 2)!.resolve(
      makePage(page2, 649, {
        offset: WISHLIST_PAGE_SIZE * 2,
        failedCount: 9,
        hasOutstanding: false
      })
    );

    await loadPromise;

    // Strict offset order: page 0 -> page 1 (deduped) -> page 2 (deduped) -> page 3.
    const expectedIds = [
      ...page0.map((i) => i.id),
      ...page1.slice(1).map((i) => i.id),
      ...page2.slice(1).map((i) => i.id),
      ...page3.map((i) => i.id)
    ];
    expect(state.items.map((i) => i.id)).toEqual(expectedIds);
    // First-seen copy from page 0 wins for duplicated id=200.
    expect(state.items[WISHLIST_PAGE_SIZE - 1].status).toBe('Downloaded');
    // Metadata precedence follows strict offset order: total from page 3, failedCount & hasOutstanding from page 2.
    expect(state.total).toBe(648);
    expect(state.failedCount).toBe(9);
    expect(state.hasOutstanding).toBe(false);
  });

  it('respects total bounds returned by page 0 and avoids fetching pages beyond total', async () => {
    const requestedOffsets: number[] = [];
    const { state, loader } = createHarness<'All'>({
      filter: 'All',
      // Previously expanded to 5 pages (1,000 items), but server now has only 450 items (3 pages).
      items: Array.from({ length: WISHLIST_PAGE_SIZE * 5 }, (_, idx) => makeItem(idx + 1)),
      total: WISHLIST_PAGE_SIZE * 5,
      fetchPage: (_status, offset) => {
        requestedOffsets.push(offset);
        const remaining = Math.max(0, 450 - offset);
        const count = Math.min(WISHLIST_PAGE_SIZE, remaining);
        const items = Array.from({ length: count }, (_, idx) => makeItem(offset + idx + 1));
        return Promise.resolve(makePage(items, 450, { offset }));
      }
    });

    await loader.loadItems(true);

    expect(requestedOffsets).toEqual([0, WISHLIST_PAGE_SIZE, WISHLIST_PAGE_SIZE * 2]);
    expect(state.items).toHaveLength(450);
    expect(state.total).toBe(450);
  });

  it('stops scheduling queued parallel pages when superseded by a newer load', async () => {
    const total = WISHLIST_PAGE_SIZE * 10;
    const requestedOffsets: number[] = [];
    const resolvers: Array<ReturnType<typeof Promise.withResolvers<WishlistItemsResponse>>> = [];
    let isSecondLoad = false;

    const { state, loader } = createHarness<'All'>({
      filter: 'All',
      items: Array.from({ length: total }, (_, idx) => makeItem(idx + 1)),
      total,
      fetchPage: (_status, offset) => {
        if (isSecondLoad) {
          return Promise.resolve(makePage([makeItem(9999)], 1, { offset: 0 }));
        }
        requestedOffsets.push(offset);
        const deferred = Promise.withResolvers<WishlistItemsResponse>();
        resolvers.push(deferred);
        return deferred.promise;
      }
    });

    const firstLoad = loader.loadItems(true);
    // Resolve page 0 so the first concurrent batch of 4 pages starts.
    resolvers[0].resolve(
      makePage(
        Array.from({ length: WISHLIST_PAGE_SIZE }, (_, idx) => makeItem(idx + 1)),
        total,
        { offset: 0 }
      )
    );
    await Promise.resolve();
    await Promise.resolve();
    expect(requestedOffsets).toHaveLength(1 + WISHLIST_PAGE_CONCURRENCY);

    // Supersede with an explicit reload before the first batch settles.
    isSecondLoad = true;
    await loader.loadItems(false);

    // Settle the aborted first batch; workers must exit without requesting pages 5..9.
    for (let i = 1; i < resolvers.length; i += 1) {
      resolvers[i].reject(new DOMException('Aborted', 'AbortError'));
    }
    await firstLoad;

    expect(requestedOffsets).toHaveLength(1 + WISHLIST_PAGE_CONCURRENCY);
    expect(state.items.map((i) => i.id)).toEqual([9999]);
    expect(state.total).toBe(1);
  });

  it('does not abort an in-flight loadMore during a quiet poll, while an explicit filter switch aborts it', async () => {
    type Filter = 'All' | 'Failed';
    const firstMore = Promise.withResolvers<WishlistItemsResponse>();
    const secondMore = Promise.withResolvers<WishlistItemsResponse>();
    const filterReload = Promise.withResolvers<WishlistItemsResponse>();
    const loadMoreSignals: AbortSignal[] = [];

    let more1Captured = false;
    let more2Captured = false;

    const { state, loader } = createHarness<Filter>({
      filter: 'All',
      items: Array.from({ length: WISHLIST_PAGE_SIZE }, (_, idx) => makeItem(idx + 1)),
      total: 600,
      fetchPage: (status, offset, _limit, _source, signal) => {
        if (status === 'Failed') return filterReload.promise;
        if (offset === WISHLIST_PAGE_SIZE && !more1Captured) {
          more1Captured = true;
          loadMoreSignals.push(signal);
          return firstMore.promise;
        }
        if (offset === WISHLIST_PAGE_SIZE * 2 && !more2Captured) {
          more2Captured = true;
          loadMoreSignals.push(signal);
          return secondMore.promise;
        }
        return Promise.resolve(
          makePage(
            Array.from({ length: WISHLIST_PAGE_SIZE }, (_, idx) => makeItem(offset + idx + 1)),
            600,
            { offset }
          )
        );
      }
    });

    const more1 = loader.loadMore('user');
    expect(loadMoreSignals).toHaveLength(1);
    expect(loadMoreSignals[0].aborted).toBe(false);

    // Quiet poll must NOT abort the in-flight loadMore request.
    await loader.loadItems(true);
    expect(loadMoreSignals[0].aborted).toBe(false);
    expect(state.loadingMore.user).toBe(true);

    firstMore.resolve(
      makePage(
        Array.from({ length: WISHLIST_PAGE_SIZE }, (_, idx) =>
          makeItem(WISHLIST_PAGE_SIZE + idx + 1)
        ),
        600,
        { offset: WISHLIST_PAGE_SIZE }
      )
    );
    await more1;
    expect(state.items).toHaveLength(WISHLIST_PAGE_SIZE * 2);

    // Now start another loadMore and perform an explicit filter switch: this MUST abort loadMore.
    const more2 = loader.loadMore('user');
    expect(loadMoreSignals).toHaveLength(2);
    expect(loadMoreSignals[1].aborted).toBe(false);

    state.filter = 'Failed';
    const explicitSwitch = loader.loadItems(false, true);
    expect(loadMoreSignals[1].aborted).toBe(true);
    expect(state.loadingMore.user).toBe(false);

    filterReload.resolve(makePage([makeItem(77, 'Failed')], 1));
    await explicitSwitch;
    secondMore.reject(new DOMException('Aborted', 'AbortError'));
    await more2;

    expect(state.items.map((i) => i.id)).toEqual([77]);
  });
});
