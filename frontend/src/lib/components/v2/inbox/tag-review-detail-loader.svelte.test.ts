import { flushSync } from 'svelte';
import { describe, expect, it, vi } from 'vitest';
import type { EnrichmentDetail } from '#lib/api-client.ts';
import {
  createTagReviewDetailLoader,
  formatTagReviewDetailError,
  mergeSeededMetadata
} from './tag-review-detail-loader.svelte.ts';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

async function flushMicrotasks(): Promise<void> {
  await Promise.resolve();
  await Promise.resolve();
  flushSync();
}

function makeDetail(songId: number): EnrichmentDetail {
  return {
    id: songId,
    fileName: `track-${songId}.flac`,
    sourcePath: `/inbox/track-${songId}.flac`,
    destinationPath: `/library/Artist ${songId}/Album ${songId}/01 - Track ${songId}.flac`,
    enrichmentStatus: 'NeedsReview',
    matchConfidence: 0.84,
    originalMetadataCaptured: true,
    source: {
      title: `Embedded Title ${songId}`,
      artist: `Embedded Artist ${songId}`,
      album: `Embedded Album ${songId}`
    },
    current: {
      title: `Track ${songId}`,
      artist: `Artist ${songId}`,
      albumArtist: `Artist ${songId}`,
      album: `Album ${songId}`,
      year: 2024,
      trackNumber: 1
    },
    diff: [],
    providerAttempts: [],
    changeLog: []
  };
}

describe('createTagReviewDetailLoader', () => {
  it('calls fetchEnrichmentDetail once on failure, notifies onError, and does not re-trigger $effect', async () => {
    const fetchEnrichmentDetail = vi
      .fn<(id: number) => Promise<EnrichmentDetail>>()
      .mockRejectedValue(new Error('503 Service Unavailable'));
    const onError = vi.fn();

    const loader = createTagReviewDetailLoader({ fetchEnrichmentDetail, onError });
    const selectedId = $state<number | null>(101);
    let effectRuns = 0;

    const cleanup = $effect.root(() => {
      $effect(() => {
        effectRuns += 1;
        loader.ensureLoaded(selectedId);
      });
    });

    flushSync();
    expect(effectRuns).toBe(1);
    expect(fetchEnrichmentDetail).toHaveBeenCalledTimes(1);
    expect(loader.isLoading(101)).toBe(true);

    await flushMicrotasks();

    expect(effectRuns).toBe(1);
    expect(fetchEnrichmentDetail).toHaveBeenCalledTimes(1);
    expect(loader.isLoading(101)).toBe(false);
    expect(loader.detailOf(101)).toBeNull();
    expect(loader.errorOf(101)).toBe('503 Service Unavailable');
    expect(onError).toHaveBeenCalledWith(101, '503 Service Unavailable');

    cleanup();
  });

  it('isolates errors per song across track switches and retains errors until explicitly retried', async () => {
    const fetchEnrichmentDetail = vi
      .fn<(id: number) => Promise<EnrichmentDetail>>()
      .mockImplementation((id) =>
        id === 1 ? Promise.reject(new Error('Detail timeout')) : Promise.resolve(makeDetail(id))
      );

    const loader = createTagReviewDetailLoader({ fetchEnrichmentDetail });
    let selectedId = $state<number | null>(1);

    const cleanup = $effect.root(() => {
      $effect(() => {
        loader.ensureLoaded(selectedId);
      });
    });

    flushSync();
    await flushMicrotasks();

    expect(loader.errorOf(1)).toBe('Detail timeout');
    expect(fetchEnrichmentDetail).toHaveBeenCalledTimes(1);

    // Switch to healthy track 2.
    selectedId = 2;
    flushSync();
    await flushMicrotasks();

    expect(loader.errorOf(2)).toBeNull();
    expect(loader.detailOf(2)?.id).toBe(2);
    expect(fetchEnrichmentDetail).toHaveBeenCalledTimes(2);

    // Switch back to failed track 1 — must keep its error without auto-retrying.
    selectedId = 1;
    flushSync();
    await flushMicrotasks();

    expect(loader.errorOf(1)).toBe('Detail timeout');
    expect(loader.detailOf(1)).toBeNull();
    expect(fetchEnrichmentDetail).toHaveBeenCalledTimes(2);

    cleanup();
  });

  it('applies out-of-order responses from rapid track switching only to their matching song ID', async () => {
    const d1 = deferred<EnrichmentDetail>();
    const d2 = deferred<EnrichmentDetail>();

    const fetchEnrichmentDetail = vi
      .fn<(id: number) => Promise<EnrichmentDetail>>()
      .mockImplementation((id) => (id === 1 ? d1.promise : d2.promise));

    const loader = createTagReviewDetailLoader({ fetchEnrichmentDetail });
    let selectedId = $state<number | null>(1);

    const cleanup = $effect.root(() => {
      $effect(() => {
        loader.ensureLoaded(selectedId);
      });
    });

    flushSync();
    selectedId = 2;
    flushSync();

    // Track 2 resolves before track 1 settles.
    d2.resolve(makeDetail(2));
    await flushMicrotasks();

    expect(loader.detailOf(2)?.id).toBe(2);
    expect(loader.errorOf(2)).toBeNull();
    expect(loader.isLoading(1)).toBe(true);

    // Track 1 rejects later — must only affect track 1.
    d1.reject(new Error('Upstream failure'));
    await flushMicrotasks();

    expect(loader.errorOf(1)).toBe('Upstream failure');
    expect(loader.detailOf(2)?.id).toBe(2);
    expect(loader.errorOf(2)).toBeNull();

    cleanup();
  });

  it('retries once on explicit retry, deduplicates concurrent calls, and clears error on success', async () => {
    const retryDeferred = deferred<EnrichmentDetail>();
    let callCount = 0;

    const fetchEnrichmentDetail = vi
      .fn<(id: number) => Promise<EnrichmentDetail>>()
      .mockImplementation(() => {
        callCount += 1;
        if (callCount === 1) return Promise.reject(new Error('502 Bad Gateway'));
        return retryDeferred.promise;
      });
    const onSuccess = vi.fn();
    const onError = vi.fn();

    const loader = createTagReviewDetailLoader({ fetchEnrichmentDetail, onSuccess, onError });
    loader.ensureLoaded(42);
    await flushMicrotasks();

    expect(loader.errorOf(42)).toBe('502 Bad Gateway');
    expect(loader.isLoading(42)).toBe(false);
    expect(onError).toHaveBeenCalledTimes(1);

    // Concurrent retry clicks must not fire a duplicate fetch.
    const retryPromise = loader.retry(42);
    void loader.retry(42);
    expect(fetchEnrichmentDetail).toHaveBeenCalledTimes(2);
    expect(loader.isLoading(42)).toBe(true);
    expect(loader.errorOf(42)).toBe('502 Bad Gateway');

    const detail = makeDetail(42);
    retryDeferred.resolve(detail);
    await retryPromise;
    flushSync();

    expect(loader.isLoading(42)).toBe(false);
    expect(loader.errorOf(42)).toBeNull();
    expect(loader.detailOf(42)?.id).toBe(42);
    expect(onSuccess).toHaveBeenCalledWith(42, detail);
  });

  it('ignores stale in-flight responses after reset()', async () => {
    const pending = deferred<EnrichmentDetail>();
    const fetchEnrichmentDetail = vi
      .fn<(id: number) => Promise<EnrichmentDetail>>()
      .mockReturnValueOnce(pending.promise);
    const onSuccess = vi.fn();

    const loader = createTagReviewDetailLoader({ fetchEnrichmentDetail, onSuccess });
    loader.ensureLoaded(7);
    expect(loader.isLoading(7)).toBe(true);

    loader.reset();
    expect(loader.isLoading(7)).toBe(false);

    pending.resolve(makeDetail(7));
    await flushMicrotasks();

    expect(loader.detailOf(7)).toBeNull();
    expect(onSuccess).not.toHaveBeenCalled();
  });

  it('formats fallback messages for non-Error rejection reasons', () => {
    expect(formatTagReviewDetailError(new Error('  Network error  '))).toBe('Network error');
    expect(formatTagReviewDetailError('Gateway timeout')).toBe('Gateway timeout');
    expect(formatTagReviewDetailError(null)).toContain("couldn't load enrichment details");
  });
});

describe('mergeSeededMetadata', () => {
  it('preserves user-edited fields while updating untouched fields from newly loaded candidate data', () => {
    const existing = {
      title: 'Manual Title Fix',
      artist: 'Old Artist',
      album: 'Old Album',
      albumArtist: 'Old Album Artist',
      year: '1999',
      trackNumber: '3'
    };
    const dirty = {
      title: true as const,
      year: true as const
    };
    const seeded = {
      title: 'Provider Title',
      artist: 'Provider Artist',
      album: 'Provider Album',
      albumArtist: 'Provider Album Artist',
      year: '2024',
      trackNumber: '7'
    };

    expect(mergeSeededMetadata(existing, dirty, seeded)).toEqual({
      title: 'Manual Title Fix',
      artist: 'Provider Artist',
      album: 'Provider Album',
      albumArtist: 'Provider Album Artist',
      year: '1999',
      trackNumber: '7'
    });
  });

  it('uses all seeded fields when no fields are marked dirty', () => {
    const seeded = {
      title: 'Provider Title',
      artist: 'Provider Artist',
      album: 'Provider Album',
      albumArtist: '',
      year: '2024',
      trackNumber: ''
    };

    expect(mergeSeededMetadata(undefined, undefined, seeded)).toEqual(seeded);
  });
});
