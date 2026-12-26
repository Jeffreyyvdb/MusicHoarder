import type {
  WishlistItem,
  WishlistItemStatus,
  WishlistItemsResponse,
  WishlistSourceFilter
} from '#lib/api-client.ts';
import { isAbortError } from '#lib/utils.ts';

export const WISHLIST_PAGE_SIZE = 200;
export const WISHLIST_PAGE_CONCURRENCY = 4;

export type WishlistPageSource = 'user' | 'albumfill';

export type WishlistLoadResult = {
  items: WishlistItem[];
  total: number;
  failedCount: number;
  albumFillItems: WishlistItem[];
  albumFillTotal: number;
  hasOutstanding: boolean | undefined;
};

export interface WishlistItemsLoaderDeps<TFilter extends string> {
  getFilter: () => TFilter;
  isAdmin: () => boolean;
  getItems: () => WishlistItem[];
  getTotal: () => number;
  getAlbumFillItems: () => WishlistItem[];
  getAlbumFillTotal: () => number;
  fetchPage: (
    status: WishlistItemStatus | undefined,
    offset: number,
    limit: number,
    source: WishlistSourceFilter,
    signal: AbortSignal
  ) => Promise<WishlistItemsResponse>;
  hasRequestsInFlight: (items: WishlistItem[]) => boolean;
  isPermissionError: (err: unknown) => boolean;
  onLoadingChange: (loading: boolean) => void;
  onErrorChange: (error: string | null, isPermission: boolean) => void;
  onLoadingMoreChange: (source: WishlistPageSource, loading: boolean) => void;
  onLoadMoreErrorChange: (source: WishlistPageSource, error: string | null) => void;
  onSuccess: (
    result: WishlistLoadResult,
    activeFilter: TFilter,
    quiet: boolean,
    announceFilter: boolean
  ) => void;
  onAppendPage: (
    source: WishlistPageSource,
    items: WishlistItem[],
    total: number,
    failedCount?: number
  ) => void;
  onErrorAnnounce: (message: string, source?: WishlistPageSource) => void;
}

function countFailed(items: WishlistItem[]): number {
  return items.filter((item) => item.status === 'Failed' || item.status === 'NotFound').length;
}

function mergeUniqueById(existing: WishlistItem[], incoming: WishlistItem[]): WishlistItem[] {
  const seen = new Set(existing.map((item) => item.id));
  return [...existing, ...incoming.filter((item) => !seen.has(item.id))];
}

/**
 * Monotonic sequence + AbortController guard for WishlistV2 item loads and pagination.
 * Prevents overlapping filter switches, SSE refreshes, quiet polls, and Load more requests from
 * painting stale data over the active filter or stranding spinners when superseded.
 */
export function createWishlistItemsLoader<TFilter extends string>(
  deps: WishlistItemsLoaderDeps<TFilter>
) {
  let reqSeq = 0;
  let inFlight: AbortController | null = null;
  let inFlightIsQuiet = false;
  /** A quiet reload that waits for a "load more" to finish. */
  let quietLoadOwed = false;
  const loadMoreInFlight: Record<WishlistPageSource, AbortController | null> = {
    user: null,
    albumfill: null
  };

  function abortLoadMore(source: WishlistPageSource): void {
    loadMoreInFlight[source]?.abort();
    loadMoreInFlight[source] = null;
  }

  async function fetchSourcePages(
    source: WishlistPageSource,
    status: WishlistItemStatus | undefined,
    targetPages: number,
    signal: AbortSignal,
    seq: number
  ): Promise<WishlistItemsResponse> {
    const first = await deps.fetchPage(status, 0, WISHLIST_PAGE_SIZE, source, signal);
    if (seq !== reqSeq || targetPages <= 1 || first.items.length === 0) {
      return first;
    }

    const pageCount = Math.min(targetPages, Math.ceil(first.total / WISHLIST_PAGE_SIZE));
    if (pageCount <= 1) {
      return first;
    }

    const results = Array.from<WishlistItemsResponse | undefined>({ length: pageCount - 1 });
    let nextPage = 1;
    let limitPage = pageCount;

    const worker = async (): Promise<void> => {
      while (true) {
        if (seq !== reqSeq || signal.aborted) return;
        const page = nextPage;
        if (page >= limitPage) return;
        nextPage += 1;
        const offset = page * WISHLIST_PAGE_SIZE;
        const res = await deps.fetchPage(status, offset, WISHLIST_PAGE_SIZE, source, signal);
        if (seq !== reqSeq || signal.aborted) return;
        results[page - 1] = res;
        if (res.items.length < WISHLIST_PAGE_SIZE) {
          limitPage = Math.min(limitPage, page + 1);
        }
      }
    };

    const workerCount = Math.min(WISHLIST_PAGE_CONCURRENCY, pageCount - 1);
    await Promise.all(Array.from({ length: workerCount }, () => worker()));
    if (seq !== reqSeq) return first;

    const seen = new Set<number>();
    const merged: WishlistItem[] = [];
    const appendUnique = (items: WishlistItem[]): void => {
      for (const item of items) {
        if (!seen.has(item.id)) {
          seen.add(item.id);
          merged.push(item);
        }
      }
    };

    appendUnique(first.items);

    let total = first.total;
    let failedCount = first.failedCount;
    let hasOutstanding = first.hasOutstanding;

    for (let i = 0; i < results.length; i += 1) {
      const offset = (i + 1) * WISHLIST_PAGE_SIZE;
      if (offset >= total) break;
      const next = results[i];
      if (!next) break;
      appendUnique(next.items);
      total = next.total;
      if (next.failedCount != null) failedCount = next.failedCount;
      if (next.hasOutstanding != null) hasOutstanding = next.hasOutstanding;
      if (next.items.length < WISHLIST_PAGE_SIZE) break;
    }

    return {
      ...first,
      items: merged,
      total,
      failedCount,
      hasOutstanding
    };
  }

  /** The person asked for a list and has seen neither it nor an error: a poll may have taken over. */
  let unanswered = false;

  async function loadItems(quiet = false, announceFilter = false): Promise<void> {
    // A poll would cancel the page the person asked for; it runs once that page is in.
    if (quiet && (loadMoreInFlight.user || loadMoreInFlight.albumfill)) {
      quietLoadOwed = true;
      return;
    }
    quietLoadOwed = false;
    if (!quiet) unanswered = true;
    const seq = ++reqSeq;
    inFlight?.abort();
    abortLoadMore('user');
    abortLoadMore('albumfill');
    deps.onLoadingMoreChange('user', false);
    deps.onLoadingMoreChange('albumfill', false);

    const controller = new AbortController();
    inFlight = controller;
    inFlightIsQuiet = quiet;

    // Quiet reloads (live polling during a download) skip the spinner + error banner so the list
    // updates in place without flicker; only an explicit load surfaces those.
    if (!quiet) {
      deps.onLoadingChange(true);
      deps.onErrorChange(null, false);
      deps.onLoadMoreErrorChange('user', null);
      deps.onLoadMoreErrorChange('albumfill', null);
    }

    const activeFilter = deps.getFilter();
    const status = (activeFilter === 'All' ? undefined : activeFilter) as
      | WishlistItemStatus
      | undefined;

    // Preserve loaded page depth during quiet reloads so live download polling does not snap
    // expanded lists back to 200 rows.
    const userPages = quiet
      ? Math.max(1, Math.ceil(deps.getItems().length / WISHLIST_PAGE_SIZE))
      : 1;
    const fillPages = quiet
      ? Math.max(1, Math.ceil(deps.getAlbumFillItems().length / WISHLIST_PAGE_SIZE))
      : 1;

    try {
      // Two separate paged requests, not one list partitioned client-side: album-fill items can
      // outnumber real wishlist rows by orders of magnitude and would consume every page.
      const [mine, fill] = await Promise.all([
        fetchSourcePages('user', status, userPages, controller.signal, seq),
        deps.isAdmin()
          ? fetchSourcePages('albumfill', status, fillPages, controller.signal, seq)
          : Promise.resolve<WishlistItemsResponse>({
              items: [],
              total: 0,
              offset: 0,
              limit: WISHLIST_PAGE_SIZE
            })
      ]);
      if (seq !== reqSeq) return;
      unanswered = false;
      deps.onErrorChange(null, false);
      deps.onLoadMoreErrorChange('user', null);
      deps.onLoadMoreErrorChange('albumfill', null);
      const resolvedFailedCount =
        mine.failedCount ??
        (activeFilter === 'All' && mine.items.length >= mine.total ? countFailed(mine.items) : 0);
      deps.onSuccess(
        {
          items: mine.items,
          total: mine.total,
          failedCount: resolvedFailedCount,
          albumFillItems: fill.items,
          albumFillTotal: fill.total,
          hasOutstanding: mine.hasOutstanding ?? deps.hasRequestsInFlight(mine.items)
        },
        activeFilter,
        quiet,
        announceFilter
      );
    } catch (err) {
      if (seq !== reqSeq || isAbortError(err)) return;
      if (unanswered) {
        unanswered = false;
        const message = err instanceof Error ? err.message : 'Failed to load wishlist';
        deps.onErrorChange(message, deps.isPermissionError(err));
        deps.onErrorAnnounce(message);
      }
    } finally {
      if (seq === reqSeq) {
        if (inFlight === controller) inFlight = null;
        // Clear loading even when a quiet poll superseded an explicit load so the spinner never sticks.
        deps.onLoadingChange(false);
      }
    }
  }

  async function loadMore(source: WishlistPageSource): Promise<void> {
    if (source === 'albumfill' && !deps.isAdmin()) return;

    const currentItems = source === 'user' ? deps.getItems() : deps.getAlbumFillItems();
    const currentTotal = source === 'user' ? deps.getTotal() : deps.getAlbumFillTotal();
    if (currentItems.length >= currentTotal) return;

    // The poll's list was asked for before this page, and would drop it again.
    if (inFlight && inFlightIsQuiet) {
      reqSeq += 1;
      inFlight.abort();
      inFlight = null;
      quietLoadOwed = true;
      deps.onLoadingChange(false);
    }

    const seq = reqSeq;
    abortLoadMore(source);
    const controller = new AbortController();
    loadMoreInFlight[source] = controller;

    deps.onLoadingMoreChange(source, true);
    deps.onLoadMoreErrorChange(source, null);

    const activeFilter = deps.getFilter();
    const status = (activeFilter === 'All' ? undefined : activeFilter) as
      | WishlistItemStatus
      | undefined;

    try {
      const res = await deps.fetchPage(
        status,
        currentItems.length,
        WISHLIST_PAGE_SIZE,
        source,
        controller.signal
      );
      if (seq !== reqSeq || loadMoreInFlight[source] !== controller) return;
      const latestItems = source === 'user' ? deps.getItems() : deps.getAlbumFillItems();
      const merged = mergeUniqueById(latestItems, res.items);
      deps.onAppendPage(source, merged, res.total, res.failedCount);
    } catch (err) {
      if (seq !== reqSeq || loadMoreInFlight[source] !== controller || isAbortError(err)) return;
      const message = err instanceof Error ? err.message : 'Failed to load more tracks';
      deps.onLoadMoreErrorChange(source, message);
      deps.onErrorAnnounce(message, source);
    } finally {
      if (loadMoreInFlight[source] === controller) loadMoreInFlight[source] = null;
      if (seq === reqSeq && loadMoreInFlight[source] === null) {
        deps.onLoadingMoreChange(source, false);
      }
      if (quietLoadOwed && !loadMoreInFlight.user && !loadMoreInFlight.albumfill) {
        void loadItems(true);
      }
    }
  }

  function abort(): void {
    quietLoadOwed = false;
    reqSeq += 1;
    inFlight?.abort();
    inFlight = null;
    abortLoadMore('user');
    abortLoadMore('albumfill');
  }

  return { loadItems, loadMore, abort };
}
