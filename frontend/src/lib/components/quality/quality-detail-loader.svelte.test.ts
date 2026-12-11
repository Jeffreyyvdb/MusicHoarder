import { flushSync } from 'svelte';
import { describe, expect, it, vi } from 'vitest';
import type { EnrichmentDetail, SongQualityGradeView } from '#lib/api-client.ts';
import { createQualityDetailLoader, formatDossierError } from './quality-detail-loader.svelte.ts';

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

function makeGrade(
  songId: number,
  overrides: Partial<SongQualityGradeView> = {}
): SongQualityGradeView {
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
    gradedAtUtc: '2026-12-11T00:00:00Z',
    ...overrides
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

  it('isolates errors per song across track switches and retains the error until retried', async () => {
    const fetchEnrichmentDetail = vi
      .fn<(id: number) => Promise<EnrichmentDetail>>()
      .mockImplementation((id) =>
        id === 1 ? Promise.reject(new Error('Dossier timeout')) : Promise.resolve(makeDetail(id))
      );
    const fetchSongQualityGrade = vi
      .fn<(id: number) => Promise<SongQualityGradeView>>()
      .mockImplementation((id) => Promise.resolve(makeGrade(id)));

    const loader = createQualityDetailLoader({ fetchEnrichmentDetail, fetchSongQualityGrade });
    let selectedId = $state<number | null>(1);

    const cleanup = $effect.root(() => {
      $effect(() => {
        loader.ensureLoaded(selectedId);
      });
    });

    flushSync();
    await flushMicrotasks();

    expect(loader.errorOf(1)).toBe('Dossier timeout');
    expect(fetchEnrichmentDetail).toHaveBeenCalledTimes(1);

    // Switch to song 2 — loads cleanly with no carried-over error.
    selectedId = 2;
    flushSync();
    await flushMicrotasks();

    expect(loader.errorOf(2)).toBeNull();
    expect(loader.detailOf(2)?.id).toBe(2);
    expect(fetchEnrichmentDetail).toHaveBeenCalledTimes(2);

    // Return to song 1 — keeps its error state without triggering an automatic re-fetch.
    selectedId = 1;
    flushSync();
    await flushMicrotasks();

    expect(loader.errorOf(1)).toBe('Dossier timeout');
    expect(loader.detailOf(1)).toBeNull();
    expect(fetchEnrichmentDetail).toHaveBeenCalledTimes(2);

    cleanup();
  });

  it('applies out-of-order responses from rapid track switching only to their matching song ID', async () => {
    const d1 = deferred<EnrichmentDetail>();
    const d2 = deferred<EnrichmentDetail>();
    const g1 = deferred<SongQualityGradeView>();
    const g2 = deferred<SongQualityGradeView>();

    const fetchEnrichmentDetail = vi
      .fn<(id: number) => Promise<EnrichmentDetail>>()
      .mockImplementation((id) => (id === 1 ? d1.promise : d2.promise));
    const fetchSongQualityGrade = vi
      .fn<(id: number) => Promise<SongQualityGradeView>>()
      .mockImplementation((id) => (id === 1 ? g1.promise : g2.promise));

    const loader = createQualityDetailLoader({ fetchEnrichmentDetail, fetchSongQualityGrade });
    let selectedId = $state<number | null>(1);

    const cleanup = $effect.root(() => {
      $effect(() => {
        loader.ensureLoaded(selectedId);
      });
    });

    flushSync();
    selectedId = 2;
    flushSync();

    // Song 2 resolves before song 1 settles.
    d2.resolve(makeDetail(2));
    g2.resolve(makeGrade(2, { score: 95 }));
    await flushMicrotasks();

    expect(loader.detailOf(2)?.id).toBe(2);
    expect(loader.errorOf(2)).toBeNull();
    expect(loader.isLoading(1)).toBe(true);

    // Song 1 rejects later — must only affect song 1, leaving song 2 intact.
    d1.reject(new Error('Upstream failure'));
    g1.resolve(makeGrade(1, { score: 51 }));
    await flushMicrotasks();

    expect(loader.errorOf(1)).toBe('Upstream failure');
    expect(loader.gradeOf(1)?.score).toBe(51);
    expect(loader.detailOf(2)?.id).toBe(2);
    expect(loader.errorOf(2)).toBeNull();

    cleanup();
  });

  it('retries once on explicit retry, tracks retrying state while in flight, and clears error on success', async () => {
    const retryDeferred = deferred<EnrichmentDetail>();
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

  it('formats fallback messages for non-Error rejection reasons', () => {
    expect(formatDossierError(new Error('  Network error  '))).toBe('Network error');
    expect(formatDossierError('Gateway timeout')).toBe('Gateway timeout');
    expect(formatDossierError(null)).toContain("couldn't load the provenance dossier");
  });
});
