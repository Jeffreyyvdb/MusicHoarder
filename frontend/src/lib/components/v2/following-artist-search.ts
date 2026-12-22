import { ApiError, type CatalogArtist } from '#lib/api-client.ts';
import { messageOf } from '#lib/artist-discography.ts';
import type { LivePoliteness } from '#lib/stores/live-announcer.svelte.ts';

export const FOLLOWING_SEARCH_DEBOUNCE_MS = 300;
export const FOLLOWING_SEARCH_FALLBACK_ERROR = 'Search is unavailable right now.';
export const PROVIDER_DISABLED_FALLBACK_ERROR =
  'Deezer artist discography provider is switched off in Settings.';

export type FollowingArtistSearchError = {
  message: string;
  retryable: boolean;
};

export function isAbortError(err: unknown): boolean {
  return (err instanceof DOMException || err instanceof Error) && err.name === 'AbortError';
}

export function classifyFollowingSearchError(err: unknown): FollowingArtistSearchError {
  if (err instanceof ApiError && err.code === 'provider_disabled') {
    return {
      message: messageOf(err, PROVIDER_DISABLED_FALLBACK_ERROR),
      retryable: false
    };
  }
  return {
    message: messageOf(err, FOLLOWING_SEARCH_FALLBACK_ERROR),
    retryable: true
  };
}

export interface FollowingArtistSearchRunnerDeps {
  search: (q: string, signal: AbortSignal) => Promise<CatalogArtist[]>;
  onSearchingChange: (searching: boolean) => void;
  onResultsChange: (results: CatalogArtist[]) => void;
  onErrorChange: (error: FollowingArtistSearchError | null) => void;
  onAnnounce: (message: string, politeness: LivePoliteness) => void;
  debounceMs?: number;
}

/**
 * Coordinates debounced, abortable catalog artist searches for FollowingV2.
 * Guards against stale responses, aborted cancellations, and overlapping retries.
 */
export function createFollowingArtistSearchRunner(deps: FollowingArtistSearchRunnerDeps) {
  const debounceMs = deps.debounceMs ?? FOLLOWING_SEARCH_DEBOUNCE_MS;
  let activeToken = 0;

  function schedule(rawQuery: string): () => void {
    const q = rawQuery.trim();
    const token = ++activeToken;

    if (q.length < 2) {
      deps.onResultsChange([]);
      deps.onErrorChange(null);
      deps.onSearchingChange(false);
      return () => {};
    }

    const controller = new AbortController();
    deps.onSearchingChange(true);
    deps.onErrorChange(null);

    async function execute() {
      try {
        const found = await deps.search(q, controller.signal);
        if (controller.signal.aborted || token !== activeToken) return;
        deps.onResultsChange(found);
        deps.onErrorChange(null);
        if (found.length === 0) {
          deps.onAnnounce(`No artist called “${q}”.`, 'polite');
        }
      } catch (err) {
        if (controller.signal.aborted || isAbortError(err) || token !== activeToken) return;
        const classified = classifyFollowingSearchError(err);
        deps.onResultsChange([]);
        deps.onErrorChange(classified);
        deps.onAnnounce(classified.message, 'assertive');
      } finally {
        if (!controller.signal.aborted && token === activeToken) {
          deps.onSearchingChange(false);
        }
      }
    }

    const timer = setTimeout(() => {
      void execute();
    }, debounceMs);

    return () => {
      clearTimeout(timer);
      controller.abort();
    };
  }

  return { schedule };
}
