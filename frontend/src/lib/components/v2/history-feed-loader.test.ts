import { describe, expect, it, vi } from 'vitest';
import type { HistoryCategory, HistoryFeedResponse, HistorySummary } from '#lib/api-client.ts';
import { createHistoryFeedLoader, type HistoryDateWindow } from './history-feed-loader.ts';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function makeSummary(id: string): HistorySummary {
  return {
    id,
    category: 'library',
    severity: 'info',
    headline: `Event ${id}`,
    latestWrittenAtUtc: '2026-12-09T12:00:00Z',
    occurrenceCount: 1,
    changes: []
  } as unknown as HistorySummary;
}

function makeFeed(
  summaries: HistorySummary[],
  nextCursor: string | null = null
): HistoryFeedResponse {
  return {
    summaries,
    categoryCounts: {},
    nextCursor,
    totalEventsInWindow: summaries.length
  };
}

describe('createHistoryFeedLoader', () => {
  it('aborts in-flight loadMore, resets loadingMore, and discards late payload when load starts', async () => {
    const dateWindow: HistoryDateWindow | null = { from: '2026-12-01' };
    let categories: HistoryCategory[] | undefined = undefined;
    let summaries: HistorySummary[] = [makeSummary('a1')];
    let nextCursor: string | null = 'cursor-1';
    let loading = false;
    let loadingMore = false;
    let error: string | null = null;

    const loadMoreReq = deferred<HistoryFeedResponse>();
    const newLoadReq = deferred<HistoryFeedResponse>();
    let loadMoreSignal: AbortSignal | undefined;

    const loader = createHistoryFeedLoader({
      getDateWindow: () => dateWindow,
      getSelectedCategories: () => categories,
      getProblemsOnly: () => false,
      getSummaries: () => summaries,
      getNextCursor: () => nextCursor,
      fetchPage: (params, signal) => {
        if (params.cursor) {
          loadMoreSignal = signal;
          return loadMoreReq.promise;
        }
        return newLoadReq.promise;
      },
      onLoadingChange: (next) => {
        loading = next;
      },
      onLoadingMoreChange: (next) => {
        loadingMore = next;
      },
      onLoadSuccess: (res) => {
        summaries = res.summaries;
        nextCursor = res.nextCursor ?? null;
        error = null;
      },
      onEmptyWindow: () => {
        summaries = [];
      },
      onForbidden: vi.fn(),
      onError: (msg) => {
        error = msg;
      },
      onAppendPage: (nextSummaries, cursor) => {
        summaries = nextSummaries;
        nextCursor = cursor;
      }
    });

    const paginationPromise = loader.loadMore();
    expect(loadingMore).toBe(true);
    expect(loadMoreSignal).toBeDefined();
    expect(loadMoreSignal?.aborted).toBe(false);

    // Filter changes while pagination is pending -> load() starts.
    categories = ['acquired'];
    const loadPromise = loader.load();

    expect(loadMoreSignal?.aborted).toBe(true);
    expect(loadingMore).toBe(false);
    expect(loading).toBe(true);

    // Resolve the new filter query first.
    const filteredRow = makeSummary('b1');
    newLoadReq.resolve(makeFeed([filteredRow], 'cursor-b'));
    await loadPromise;

    expect(loading).toBe(false);
    expect(summaries).toEqual([filteredRow]);
    expect(nextCursor).toBe('cursor-b');

    // Now the stale pagination response arrives late — must be discarded completely.
    loadMoreReq.resolve(makeFeed([makeSummary('stale-page-row')], 'stale-cursor'));
    await paginationPromise;

    expect(summaries).toEqual([filteredRow]);
    expect(nextCursor).toBe('cursor-b');
    expect(loadingMore).toBe(false);
    expect(error).toBeNull();
  });

  it('discards late loadMore errors after a new load begins', async () => {
    let summaries: HistorySummary[] = [makeSummary('a1')];
    let nextCursor: string | null = 'cursor-1';
    let loadingMore = false;
    let error: string | null = null;

    const loadMoreReq = deferred<HistoryFeedResponse>();
    const newLoadReq = deferred<HistoryFeedResponse>();

    const loader = createHistoryFeedLoader({
      getDateWindow: () => ({ from: '2026-12-01' }),
      getSelectedCategories: () => undefined,
      getProblemsOnly: () => false,
      getSummaries: () => summaries,
      getNextCursor: () => nextCursor,
      fetchPage: (params) => (params.cursor ? loadMoreReq.promise : newLoadReq.promise),
      onLoadingChange: vi.fn(),
      onLoadingMoreChange: (next) => {
        loadingMore = next;
      },
      onLoadSuccess: (res) => {
        summaries = res.summaries;
        nextCursor = res.nextCursor ?? null;
        error = null;
      },
      onEmptyWindow: vi.fn(),
      onForbidden: vi.fn(),
      onError: (msg) => {
        error = msg;
      },
      onAppendPage: (nextSummaries, cursor) => {
        summaries = nextSummaries;
        nextCursor = cursor;
      }
    });

    const paginationPromise = loader.loadMore();
    const loadPromise = loader.load();

    newLoadReq.resolve(makeFeed([makeSummary('fresh')], null));
    await loadPromise;

    // Late non-abort error from the superseded pagination request must be ignored.
    loadMoreReq.reject(new Error('Server 500 on stale page'));
    await paginationPromise;

    expect(error).toBeNull();
    expect(loadingMore).toBe(false);
  });

  it('aborts an overlapping loadMore call and de-dupes appended rows', async () => {
    let summaries: HistorySummary[] = [makeSummary('row-1')];
    let nextCursor: string | null = 'cursor-1';
    let loadingMore = false;

    const firstPage = deferred<HistoryFeedResponse>();
    const secondPage = deferred<HistoryFeedResponse>();
    const signals: (AbortSignal | undefined)[] = [];

    const loader = createHistoryFeedLoader({
      getDateWindow: () => ({ from: '2026-12-01' }),
      getSelectedCategories: () => undefined,
      getProblemsOnly: () => false,
      getSummaries: () => summaries,
      getNextCursor: () => nextCursor,
      fetchPage: (_params, signal) => {
        signals.push(signal);
        return signals.length === 1 ? firstPage.promise : secondPage.promise;
      },
      onLoadingChange: vi.fn(),
      onLoadingMoreChange: (next) => {
        loadingMore = next;
      },
      onLoadSuccess: vi.fn(),
      onEmptyWindow: vi.fn(),
      onForbidden: vi.fn(),
      onError: vi.fn(),
      onAppendPage: (nextSummaries, cursor) => {
        summaries = nextSummaries;
        nextCursor = cursor;
      }
    });

    const p1 = loader.loadMore();
    const p2 = loader.loadMore();

    expect(signals[0]?.aborted).toBe(true);
    expect(signals[1]?.aborted).toBe(false);
    expect(loadingMore).toBe(true);

    firstPage.resolve(makeFeed([makeSummary('row-stale')], 'cursor-stale'));
    await p1;
    // Superseded loadMore must not clear loadingMore while second is still pending.
    expect(loadingMore).toBe(true);
    expect(summaries.map((s) => s.id)).toEqual(['row-1']);

    secondPage.resolve(makeFeed([makeSummary('row-1'), makeSummary('row-2')], 'cursor-2'));
    await p2;

    expect(loadingMore).toBe(false);
    expect(summaries.map((s) => s.id)).toEqual(['row-1', 'row-2']);
    expect(nextCursor).toBe('cursor-2');
  });
});
