import {
  ApiError,
  type HistoryCategory,
  type HistoryFeedResponse,
  type HistorySummary
} from '#lib/api-client.ts';

export type HistoryDateWindow = { from?: string; to?: string };

export interface HistoryFeedLoaderDeps {
  getDateWindow: () => HistoryDateWindow | null;
  getSelectedCategories: () => HistoryCategory[] | undefined;
  getProblemsOnly: () => boolean;
  getSummaries: () => HistorySummary[];
  getNextCursor: () => string | null;
  fetchPage: (
    params: {
      from?: string;
      to?: string;
      category?: HistoryCategory[];
      problems?: boolean;
      cursor?: string;
    },
    signal?: AbortSignal
  ) => Promise<HistoryFeedResponse>;
  onLoadingChange: (loading: boolean) => void;
  onLoadingMoreChange: (loadingMore: boolean) => void;
  onLoadSuccess: (res: HistoryFeedResponse) => void;
  onEmptyWindow: () => void;
  onForbidden: () => void;
  onError: (message: string) => void;
  onLoadMoreErrorChange: (message: string | null) => void;
  onAppendPage: (summaries: HistorySummary[], nextCursor: string | null) => void;
}

function isAbortError(err: unknown): boolean {
  return (err instanceof DOMException || err instanceof Error) && err.name === 'AbortError';
}

/**
 * Last-writer-wins guard shared by HistoryV2's initial query (`load`) and pagination (`loadMore`).
 * A new query bumps `reqSeq`, aborts both the previous query and any in-flight pagination request,
 * and clears `loadingMore` so stale page responses or errors never mutate the active filter.
 */
export function createHistoryFeedLoader(deps: HistoryFeedLoaderDeps) {
  let reqSeq = 0;
  let inFlight: AbortController | null = null;
  let loadMoreInFlight: AbortController | null = null;

  async function load(): Promise<void> {
    const seq = ++reqSeq;
    inFlight?.abort();
    inFlight = null;
    loadMoreInFlight?.abort();
    loadMoreInFlight = null;
    deps.onLoadingMoreChange(false);
    deps.onLoadMoreErrorChange(null);

    const w = deps.getDateWindow();
    if (w === null) {
      deps.onEmptyWindow();
      deps.onLoadingChange(false);
      return;
    }

    const controller = new AbortController();
    inFlight = controller;
    deps.onLoadingChange(true);
    try {
      const res = await deps.fetchPage(
        {
          ...w,
          category: deps.getSelectedCategories(),
          problems: deps.getProblemsOnly() || undefined
        },
        controller.signal
      );
      if (seq !== reqSeq) return;
      deps.onLoadSuccess(res);
    } catch (e) {
      if (seq !== reqSeq || isAbortError(e)) return;
      if (e instanceof ApiError && e.status === 403) {
        deps.onForbidden();
      } else {
        deps.onError(e instanceof Error ? e.message : 'Failed to load history');
      }
    } finally {
      if (inFlight === controller) inFlight = null;
      if (seq === reqSeq) deps.onLoadingChange(false);
    }
  }

  async function loadMore(): Promise<void> {
    const w = deps.getDateWindow();
    const cursor = deps.getNextCursor();
    if (w === null || cursor == null) return;

    const seq = reqSeq;
    loadMoreInFlight?.abort();
    const controller = new AbortController();
    loadMoreInFlight = controller;
    deps.onLoadingMoreChange(true);
    deps.onLoadMoreErrorChange(null);
    try {
      const res = await deps.fetchPage(
        {
          ...w,
          category: deps.getSelectedCategories(),
          problems: deps.getProblemsOnly() || undefined,
          cursor
        },
        controller.signal
      );
      if (seq !== reqSeq || loadMoreInFlight !== controller) return;
      // De-dupe on append. The feed merges ten sources into one timestamp-ordered list, and a
      // duplicate key in HistoryV2's keyed {#each} is a white screen, not a cosmetic glitch — this repo has
      // shipped that crash twice.
      const existing = deps.getSummaries();
      const seen = new Set(existing.map((s) => s.id));
      deps.onLoadMoreErrorChange(null);
      deps.onAppendPage(
        [...existing, ...res.summaries.filter((s) => !seen.has(s.id))],
        res.nextCursor ?? null
      );
    } catch (e) {
      if (seq !== reqSeq || loadMoreInFlight !== controller || isAbortError(e)) return;
      if (e instanceof ApiError && e.status === 403) {
        deps.onForbidden();
      } else {
        deps.onLoadMoreErrorChange(e instanceof Error ? e.message : 'Failed to load more');
      }
    } finally {
      if (loadMoreInFlight === controller) loadMoreInFlight = null;
      if (seq === reqSeq && loadMoreInFlight === null) deps.onLoadingMoreChange(false);
    }
  }

  function abort(): void {
    reqSeq += 1;
    inFlight?.abort();
    inFlight = null;
    loadMoreInFlight?.abort();
    loadMoreInFlight = null;
  }

  return { load, loadMore, abort };
}
