import type { EnrichmentDetail } from '#lib/api-client.ts';
import { EDITABLE_FIELDS, type EditableFieldKey } from '#lib/review-helpers.ts';
import { untrack } from 'svelte';
import { SvelteSet } from 'svelte/reactivity';

const DEFAULT_DETAIL_ERROR = "MusicHoarder couldn't load enrichment details for this track.";

export type MetadataEdits = Partial<Record<EditableFieldKey, string>>;
export type DirtyFields = Partial<Record<EditableFieldKey, true>>;

export function formatTagReviewDetailError(reason: unknown): string {
  if (reason instanceof Error && reason.message.trim().length > 0) {
    return reason.message.trim();
  }
  if (typeof reason === 'string' && reason.trim().length > 0) {
    return reason.trim();
  }
  return DEFAULT_DETAIL_ERROR;
}

/**
 * Merge newly seeded metadata into a track's edits without overwriting fields the reviewer
 * already modified manually.
 */
export function mergeSeededMetadata(
  existing: MetadataEdits | undefined,
  dirty: DirtyFields | undefined,
  seeded: MetadataEdits
): MetadataEdits {
  const merged: MetadataEdits = {};
  for (const field of EDITABLE_FIELDS) {
    const key = field.key;
    merged[key] = dirty?.[key] ? (existing?.[key] ?? '') : (seeded[key] ?? '');
  }
  return merged;
}

export interface TagReviewDetailLoaderOptions {
  fetchEnrichmentDetail: (id: number) => Promise<EnrichmentDetail>;
  onSuccess?: (id: number, detail: EnrichmentDetail) => void;
  onError?: (id: number, message: string) => void;
}

export interface TagReviewDetailLoader {
  detailOf(id: number | null | undefined): EnrichmentDetail | null;
  errorOf(id: number | null | undefined): string | null;
  isLoading(id: number | null | undefined): boolean;
  /**
   * Lazily trigger a single fetch for `id` when neither cached detail, a recorded error,
   * nor an in-flight request exists. Uses `untrack` so callers can invoke it inside `$effect`
   * without re-running when `loadingIds` or `detailErrors` update.
   */
  ensureLoaded(id: number | null | undefined): void;
  /** Explicitly retry loading enrichment detail for `id`. */
  retry(id: number): Promise<void>;
  /** Clear all cached details, errors, and in-flight state (e.g. on queue reload). */
  reset(): void;
}

/**
 * Per-track reactive cache for Tag Review enrichment details.
 * Keeps results and errors keyed by song ID so out-of-order responses from rapid track
 * switching update only their matching song, and failed fetches stop until explicitly retried.
 */
export function createTagReviewDetailLoader(
  options: TagReviewDetailLoaderOptions
): TagReviewDetailLoader {
  let details = $state<Record<number, EnrichmentDetail>>({});
  let detailErrors = $state<Record<number, string>>({});
  const loadingIds = new SvelteSet<number>();
  let generation = 0;

  async function loadDetail(id: number): Promise<void> {
    if (loadingIds.has(id)) return;
    const reqGen = generation;
    loadingIds.add(id);
    try {
      const detail = await options.fetchEnrichmentDetail(id);
      if (generation !== reqGen) return;
      details = { ...details, [id]: detail };
      if (id in detailErrors) {
        const { [id]: _cleared, ...rest } = detailErrors;
        detailErrors = rest;
      }
      options.onSuccess?.(id, detail);
    } catch (reason) {
      if (generation !== reqGen) return;
      const message = formatTagReviewDetailError(reason);
      detailErrors = { ...detailErrors, [id]: message };
      options.onError?.(id, message);
    } finally {
      if (generation === reqGen) {
        loadingIds.delete(id);
      }
    }
  }

  return {
    detailOf(id) {
      return id != null ? (details[id] ?? null) : null;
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
    reset() {
      generation += 1;
      details = {};
      detailErrors = {};
      loadingIds.clear();
    }
  };
}
