import type { EnrichmentDetail, SongQualityGradeView } from '#lib/api-client.ts';
import { createKeyedAsyncCache, formatAsyncError } from '#lib/async-resource.svelte.ts';

const DEFAULT_DOSSIER_ERROR = "MusicHoarder couldn't load the provenance dossier for this track.";

export function formatDossierError(reason: unknown): string {
  return formatAsyncError(reason, DEFAULT_DOSSIER_ERROR);
}

export interface QualityDetailLoaderOptions {
  fetchEnrichmentDetail: (id: number) => Promise<EnrichmentDetail>;
  fetchSongQualityGrade: (id: number) => Promise<SongQualityGradeView>;
}

export interface QualityDetailLoader {
  detailOf(id: number | null | undefined): EnrichmentDetail | null;
  gradeOf(id: number | null | undefined): SongQualityGradeView | null;
  errorOf(id: number | null | undefined): string | null;
  isLoading(id: number | null | undefined): boolean;
  /**
   * Lazily trigger a single fetch for `id` when neither a cached dossier, a recorded error,
   * nor an in-flight request exists. Uses `untrack` so callers can invoke it inside `$effect`
   * without re-running when `loadingIds` or `detailErrors` update.
   */
  ensureLoaded(id: number | null | undefined): void;
  /** Explicitly retry loading the dossier and grade for `id`. */
  retry(id: number): Promise<void>;
  /** Update the cached grade for `id` (e.g. after a manual re-grade). */
  setGrade(id: number, grade: SongQualityGradeView): void;
}

/**
 * Per-song reactive cache for QualityDetail's provenance dossier and latest AI grade.
 * Keeps results and errors keyed by song ID so out-of-order responses from rapid track
 * switching update only their matching song, and failed dossier fetches stop until retried.
 */
export function createQualityDetailLoader(
  options: QualityDetailLoaderOptions
): QualityDetailLoader {
  let grades = $state<Record<number, SongQualityGradeView>>({});

  const cache = createKeyedAsyncCache<number, EnrichmentDetail>({
    fetcher: async (id) => {
      const [detailResult, gradeResult] = await Promise.allSettled([
        options.fetchEnrichmentDetail(id),
        options.fetchSongQualityGrade(id)
      ]);
      if (gradeResult.status === 'fulfilled') {
        grades = { ...grades, [id]: gradeResult.value };
      }
      if (detailResult.status === 'fulfilled') {
        return detailResult.value;
      }
      throw detailResult.reason;
    },
    fallbackError: DEFAULT_DOSSIER_ERROR
  });

  return {
    detailOf: (id) => cache.valueOf(id),
    gradeOf(id) {
      return id != null ? (grades[id] ?? null) : null;
    },
    errorOf: (id) => cache.errorOf(id),
    isLoading: (id) => cache.isLoading(id),
    ensureLoaded: (id) => cache.ensureLoaded(id),
    retry: (id) => cache.retry(id),
    setGrade(id, grade) {
      grades = { ...grades, [id]: grade };
    }
  };
}
