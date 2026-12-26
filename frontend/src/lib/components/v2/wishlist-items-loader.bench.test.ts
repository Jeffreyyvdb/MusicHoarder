import { performance } from 'node:perf_hooks';
import { describe, expect, it } from 'vitest';
import type { WishlistItem, WishlistItemsResponse } from '#lib/api-client.ts';
import {
  createWishlistItemsLoader,
  WISHLIST_PAGE_CONCURRENCY,
  WISHLIST_PAGE_SIZE
} from './wishlist-items-loader.ts';

const SIMULATED_PAGE_LATENCY_MS = 50;

function makeItem(id: number): WishlistItem {
  return {
    id,
    spotifyTrackId: `sp-${id}`,
    title: `Track ${id}`,
    artist: `Artist ${id}`,
    durationMs: 180_000,
    status: 'Pending',
    attemptCount: 0,
    createdAtUtc: '2026-12-09T00:00:00Z',
    updatedAtUtc: '2026-12-09T00:00:00Z'
  };
}

function makeDataset(pageCount: number): WishlistItem[][] {
  return Array.from({ length: pageCount }, (_, pageIndex) =>
    Array.from({ length: WISHLIST_PAGE_SIZE }, (_, idx) =>
      makeItem(pageIndex * WISHLIST_PAGE_SIZE + idx + 1)
    )
  );
}

function legacyMergeUniqueById(existing: WishlistItem[], incoming: WishlistItem[]): WishlistItem[] {
  const seen = new Set(existing.map((item) => item.id));
  return [...existing, ...incoming.filter((item) => !seen.has(item.id))];
}

/**
 * Replicates the pre-optimization sequential loop in fetchSourcePages that awaited each page
 * one at a time and copied the accumulated array via mergeUniqueById on every page.
 */
async function runSequentialBaseline(
  targetPages: number,
  fetchPage: (offset: number) => Promise<WishlistItemsResponse>
): Promise<{ items: WishlistItem[]; copiedElements: number }> {
  const first = await fetchPage(0);
  if (targetPages <= 1 || first.items.length === 0) {
    return { items: first.items, copiedElements: first.items.length };
  }

  let merged = first.items;
  let total = first.total;
  let copiedElements = 0;

  for (let page = 1; page < targetPages; page += 1) {
    const offset = page * WISHLIST_PAGE_SIZE;
    if (offset >= total) break;
    const next = await fetchPage(offset);
    merged = legacyMergeUniqueById(merged, next.items);
    copiedElements += merged.length;
    total = next.total;
    if (next.items.length < WISHLIST_PAGE_SIZE) break;
  }

  return { items: merged, copiedElements };
}

async function runQuietPollBenchmark(pageCount: number) {
  const pages = makeDataset(pageCount);
  const total = pageCount * WISHLIST_PAGE_SIZE;
  const loadedItems = pages.flat();

  let baselineInFlight = 0;
  let baselineMaxInFlight = 0;
  const baselineFetch = async (offset: number): Promise<WishlistItemsResponse> => {
    baselineInFlight += 1;
    baselineMaxInFlight = Math.max(baselineMaxInFlight, baselineInFlight);
    await new Promise((resolve) => setTimeout(resolve, SIMULATED_PAGE_LATENCY_MS));
    baselineInFlight -= 1;
    const pageIndex = Math.floor(offset / WISHLIST_PAGE_SIZE);
    return {
      items: pages[pageIndex] ?? [],
      total,
      offset,
      limit: WISHLIST_PAGE_SIZE
    };
  };

  const baselineStart = performance.now();
  const baseline = await runSequentialBaseline(pageCount, baselineFetch);
  const baselineMs = performance.now() - baselineStart;

  let optimizedInFlight = 0;
  let optimizedMaxInFlight = 0;
  let currentItems = loadedItems;
  let currentTotal = total;

  const loader = createWishlistItemsLoader<'All'>({
    getFilter: () => 'All',
    isAdmin: () => false,
    getItems: () => currentItems,
    getTotal: () => currentTotal,
    getAlbumFillItems: () => [],
    getAlbumFillTotal: () => 0,
    fetchPage: async (_status, offset, _limit, _source, _signal) => {
      optimizedInFlight += 1;
      optimizedMaxInFlight = Math.max(optimizedMaxInFlight, optimizedInFlight);
      await new Promise((resolve) => setTimeout(resolve, SIMULATED_PAGE_LATENCY_MS));
      optimizedInFlight -= 1;
      const pageIndex = Math.floor(offset / WISHLIST_PAGE_SIZE);
      return {
        items: pages[pageIndex] ?? [],
        total,
        offset,
        limit: WISHLIST_PAGE_SIZE
      };
    },
    hasRequestsInFlight: () => false,
    isPermissionError: () => false,
    onLoadingChange: () => {},
    onErrorChange: () => {},
    onLoadingMoreChange: () => {},
    onLoadMoreErrorChange: () => {},
    onSuccess: (res) => {
      currentItems = res.items;
      currentTotal = res.total;
    },
    onAppendPage: () => {},
    onErrorAnnounce: () => {}
  });

  const optimizedStart = performance.now();
  await loader.loadItems(true);
  const optimizedMs = performance.now() - optimizedStart;

  const speedup = baselineMs / optimizedMs;
  const expectedRoundTrips = 1 + Math.ceil((pageCount - 1) / WISHLIST_PAGE_CONCURRENCY);

  console.info(
    `[wishlist-quiet-poll bench] ${pageCount} pages (${total} items, ${SIMULATED_PAGE_LATENCY_MS}ms/page): ` +
      `baseline=${baselineMs.toFixed(1)}ms (${pageCount} RTs, ${baseline.copiedElements} merge copies) vs ` +
      `optimized=${optimizedMs.toFixed(1)}ms (${expectedRoundTrips} RTs, ${currentItems.length} single-pass writes) -> ` +
      `${speedup.toFixed(2)}x speedup`
  );

  return {
    baseline,
    optimizedItems: currentItems,
    baselineMs,
    optimizedMs,
    speedup,
    baselineMaxInFlight,
    optimizedMaxInFlight
  };
}

describe('wishlist quiet-poll multi-page benchmark', () => {
  it('cuts quiet-poll latency on a 5-page (1,000-item) expanded list', async () => {
    const result = await runQuietPollBenchmark(5);

    expect(result.optimizedItems.map((i) => i.id)).toEqual(result.baseline.items.map((i) => i.id));
    expect(result.baselineMaxInFlight).toBe(1);
    expect(result.optimizedMaxInFlight).toBe(WISHLIST_PAGE_CONCURRENCY);
    expect(result.baseline.copiedElements).toBeGreaterThan(result.optimizedItems.length * 2);
    expect(result.optimizedMs).toBeLessThan(result.baselineMs * 0.65);
  });

  it('cuts quiet-poll latency on a 10-page (2,000-item) expanded list', async () => {
    const result = await runQuietPollBenchmark(10);

    expect(result.optimizedItems.map((i) => i.id)).toEqual(result.baseline.items.map((i) => i.id));
    expect(result.baselineMaxInFlight).toBe(1);
    expect(result.optimizedMaxInFlight).toBe(WISHLIST_PAGE_CONCURRENCY);
    expect(result.baseline.copiedElements).toBeGreaterThan(result.optimizedItems.length * 4);
    expect(result.optimizedMs).toBeLessThan(result.baselineMs * 0.65);
  });
});
