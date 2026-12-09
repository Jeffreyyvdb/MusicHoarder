import type {
  WishlistItem,
  WishlistItemStatus,
  WishlistItemsResponse,
  WishlistSourceFilter
} from '#lib/api-client.ts';

export type WishlistLoadResult = {
  items: WishlistItem[];
  total: number;
  albumFillItems: WishlistItem[];
  albumFillTotal: number;
  hasOutstanding: boolean | undefined;
};

export interface WishlistItemsLoaderDeps<TFilter extends string> {
  getFilter: () => TFilter;
  isAdmin: () => boolean;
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
  onSuccess: (
    result: WishlistLoadResult,
    activeFilter: TFilter,
    quiet: boolean,
    announceFilter: boolean
  ) => void;
  onErrorAnnounce: (message: string) => void;
}

function isAbortError(err: unknown): boolean {
  return (err instanceof DOMException || err instanceof Error) && err.name === 'AbortError';
}

/**
 * Monotonic sequence + AbortController guard for WishlistV2 item loads.
 * Prevents overlapping filter switches, SSE refreshes, and quiet polls from painting stale data
 * over the active filter or stranding the loading spinner when a quiet poll supersedes an explicit load.
 */
export function createWishlistItemsLoader<TFilter extends string>(
  deps: WishlistItemsLoaderDeps<TFilter>
) {
  let reqSeq = 0;
  let inFlight: AbortController | null = null;

  async function loadItems(quiet = false, announceFilter = false): Promise<void> {
    const seq = ++reqSeq;
    inFlight?.abort();
    const controller = new AbortController();
    inFlight = controller;

    // Quiet reloads (live polling during a download) skip the spinner + error banner so the list
    // updates in place without flicker; only an explicit load surfaces those.
    if (!quiet) {
      deps.onLoadingChange(true);
      deps.onErrorChange(null, false);
    }

    const activeFilter = deps.getFilter();
    const status = (activeFilter === 'All' ? undefined : activeFilter) as
      | WishlistItemStatus
      | undefined;

    try {
      // Two separate paged requests, not one list partitioned client-side: album-fill items can
      // outnumber real wishlist rows by orders of magnitude and would consume every page.
      const [mine, fill] = await Promise.all([
        deps.fetchPage(status, 0, 200, 'user', controller.signal),
        deps.isAdmin()
          ? deps.fetchPage(status, 0, 200, 'albumfill', controller.signal)
          : Promise.resolve({ items: [] as WishlistItem[], total: 0 })
      ]);
      if (seq !== reqSeq) return;
      deps.onErrorChange(null, false);
      deps.onSuccess(
        {
          items: mine.items,
          total: mine.total,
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
      if (!quiet) {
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

  function abort(): void {
    reqSeq += 1;
    inFlight?.abort();
    inFlight = null;
  }

  return { loadItems, abort };
}
