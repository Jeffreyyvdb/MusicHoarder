import { flushSync } from 'svelte';
import { describe, expect, it, vi } from 'vitest';
import type { EnrichmentDetail } from '#lib/api-client.ts';
import {
  createTagReviewDetailLoader,
  mergeSeededMetadata
} from './tag-review-detail-loader.svelte.ts';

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
  it('retries once on explicit retry, deduplicates concurrent calls, and clears error on success', async () => {
    const retryDeferred = Promise.withResolvers<EnrichmentDetail>();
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
});
