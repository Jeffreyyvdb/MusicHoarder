import { flushSync } from 'svelte';
import { describe, expect, it, vi } from 'vitest';
import type { EnrichmentDetail, SongQualityGradeView } from '#lib/api-client.ts';
import { createQualityDetailLoader } from './quality-detail-loader.svelte.ts';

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
    enrichmentStatus: 'Matched',
    matchConfidence: 0.94,
    originalMetadataCaptured: true,
    source: {
      title: `Track ${songId}`,
      artist: `Artist ${songId}`,
      album: `Album ${songId}`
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

function makeGrade(songId: number): SongQualityGradeView {
  return {
    songId,
    graded: true,
    score: 88,
    verdict: 'Good',
    summary: 'Updated AI grader verdict',
    issues: [],
    model: 'gpt-5-mini',
    promptVersion: 3,
    enrichmentStatusAtGrade: 'Matched',
    destinationPathPreview: `/library/Artist ${songId}/Updated/01 - Track ${songId}.flac`,
    durationMs: 410,
    gradedAtUtc: '2026-12-11T00:00:00Z'
  };
}

describe('createQualityDetailLoader', () => {
  it('calls fetchEnrichmentDetail only once when it rejects and does not re-trigger $effect', async () => {
    const fetchEnrichmentDetail = vi
      .fn<(id: number) => Promise<EnrichmentDetail>>()
      .mockRejectedValue(new Error('503 Service Unavailable'));
    const fetchSongQualityGrade = vi
      .fn<(id: number) => Promise<SongQualityGradeView>>()
      .mockResolvedValue(makeGrade(101));

    const loader = createQualityDetailLoader({ fetchEnrichmentDetail, fetchSongQualityGrade });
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
    // Grade still updates even when the dossier fetch failed.
    expect(loader.gradeOf(101)?.verdict).toBe('Good');
    expect(loader.gradeOf(101)?.score).toBe(88);

    cleanup();
  });

  it('retries once on explicit retry, tracks retrying state while in flight, and clears error on success', async () => {
    const retryDeferred = Promise.withResolvers<EnrichmentDetail>();
    let callCount = 0;

    const fetchEnrichmentDetail = vi
      .fn<(id: number) => Promise<EnrichmentDetail>>()
      .mockImplementation(() => {
        callCount += 1;
        if (callCount === 1) return Promise.reject(new Error('502 Bad Gateway'));
        return retryDeferred.promise;
      });
    const fetchSongQualityGrade = vi
      .fn<(id: number) => Promise<SongQualityGradeView>>()
      .mockImplementation((id) => Promise.resolve(makeGrade(id)));

    const loader = createQualityDetailLoader({ fetchEnrichmentDetail, fetchSongQualityGrade });
    loader.ensureLoaded(42);
    await flushMicrotasks();

    expect(loader.errorOf(42)).toBe('502 Bad Gateway');
    expect(loader.isLoading(42)).toBe(false);

    // Trigger retry and verify concurrent duplicate clicks do not fire a second request.
    const retryPromise = loader.retry(42);
    void loader.retry(42);
    expect(fetchEnrichmentDetail).toHaveBeenCalledTimes(2);
    expect(loader.isLoading(42)).toBe(true);
    expect(loader.errorOf(42)).toBe('502 Bad Gateway');

    retryDeferred.resolve(makeDetail(42));
    await retryPromise;
    flushSync();

    expect(loader.isLoading(42)).toBe(false);
    expect(loader.errorOf(42)).toBeNull();
    expect(loader.detailOf(42)?.id).toBe(42);
  });
});
