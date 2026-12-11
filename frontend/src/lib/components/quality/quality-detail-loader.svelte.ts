import type { EnrichmentDetail, SongQualityGradeView } from '#lib/api-client.ts';
import { untrack } from 'svelte';
import { SvelteSet } from 'svelte/reactivity';

const DEFAULT_DOSSIER_ERROR = "MusicHoarder couldn't load the provenance dossier for this track.";

export function formatDossierError(reason: unknown): string {
  if (reason instanceof Error && reason.message.trim().length > 0) {
    return reason.message.trim();
  }
  if (typeof reason === 'string' && reason.trim().length > 0) {
    return reason.trim();
  }
  return DEFAULT_DOSSIER_ERROR;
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
  let details = $state<Record<number, EnrichmentDetail>>({});
  let grades = $state<Record<number, SongQualityGradeView>>({});
  let detailErrors = $state<Record<number, string>>({});
  const loadingIds = new SvelteSet<number>();

  async function loadDetail(id: number): Promise<void> {
    if (loadingIds.has(id)) return;
    loadingIds.add(id);
    try {
      const [d, g] = await Promise.allSettled([
        options.fetchEnrichmentDetail(id),
        options.fetchSongQualityGrade(id)
      ]);
      if (d.status === 'fulfilled') {
        details = { ...details, [id]: d.value };
        if (id in detailErrors) {
          const { [id]: _cleared, ...rest } = detailErrors;
          detailErrors = rest;
        }
      } else {
        detailErrors = { ...detailErrors, [id]: formatDossierError(d.reason) };
      }
      if (g.status === 'fulfilled') {
        grades = { ...grades, [id]: g.value };
      }
    } finally {
      loadingIds.delete(id);
    }
  }

  return {
    detailOf(id) {
      return id != null ? (details[id] ?? null) : null;
    },
    gradeOf(id) {
      return id != null ? (grades[id] ?? null) : null;
    },
    errorOf(id) {
      return id != null ? (detailErrors[id] ?? null) : null;
    },
    isLoading(id) {
      return id != null ? loadingIds.has(id) && !details[id] : false;
    },
    ensureLoaded(id) {
      if (id == null) return;
      untrack(() => {
        if (details[id] || detailErrors[id] || loadingIds.has(id)) return;
        void loadDetail(id);
      });
    },
    retry(id) {
      return loadDetail(id);
    },
    setGrade(id, grade) {
      grades = { ...grades, [id]: grade };
    }
  };
}
