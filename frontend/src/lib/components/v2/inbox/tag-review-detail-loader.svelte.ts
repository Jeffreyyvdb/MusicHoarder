import type { EnrichmentDetail } from '#lib/api-client.ts';
import { createKeyedAsyncCache, formatAsyncError } from '#lib/async-resource.svelte.ts';
import { EDITABLE_FIELDS, type EditableFieldKey } from '#lib/review-helpers.ts';

const DEFAULT_DETAIL_ERROR = "MusicHoarder couldn't load enrichment details for this track.";

export type MetadataEdits = Partial<Record<EditableFieldKey, string>>;
export type DirtyFields = Partial<Record<EditableFieldKey, true>>;

export function formatTagReviewDetailError(reason: unknown): string {
  return formatAsyncError(reason, DEFAULT_DETAIL_ERROR);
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
  const cache = createKeyedAsyncCache<number, EnrichmentDetail>({
    fetcher: options.fetchEnrichmentDetail,
    fallbackError: DEFAULT_DETAIL_ERROR,
    onSuccess: options.onSuccess,
    onError: options.onError
  });

  return {
    detailOf: (id) => cache.valueOf(id),
    errorOf: (id) => cache.errorOf(id),
    isLoading: (id) => cache.isLoading(id),
    ensureLoaded: (id) => cache.ensureLoaded(id),
    retry: (id) => cache.retry(id),
    reset: () => cache.reset()
  };
}
