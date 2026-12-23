import { untrack } from 'svelte';

export type InboxQueueLoaderOptions<T = void> = {
  /** Fetches the latest queue payload. */
  fetch: () => Promise<T>;
  /**
   * Applied only when the completed fetch is still the latest request (prevents stale
   * out-of-order responses from overwriting newer queue data).
   */
  onSuccess?: (data: T) => void;
  /** Fallback error message when the initial load fails with a non-Error or empty message. */
  loadErrorMessage?: string;
  /** Fallback error message when a refresh fails with a non-Error or empty message. */
  reloadErrorMessage?: string;
  /**
   * Whether `loading` starts `true` before the first `load()` call (default `true`, matching
   * SSR and initial-mount queue shells that fetch inside `$effect`).
   */
  initialLoading?: boolean;
};

export interface InboxQueueLoader<T = void> {
  /** True once at least one fetch has succeeded. */
  readonly hasLoaded: boolean;
  /** True only during the initial load before any data has loaded. */
  readonly loading: boolean;
  /** True while a refresh/reload is in flight after initial data has loaded. */
  readonly refreshing: boolean;
  /** Error message from a failed initial load (before any data has loaded). */
  readonly error: string | null;
  /** Error message from a failed refresh after data has already loaded. */
  readonly refreshError: string | null;
  /** Runs an initial load (or a refresh if initial data has already loaded). */
  load(): Promise<T | undefined>;
  /** Runs a refresh that preserves loaded data; falls back to an initial load if not yet loaded. */
  refresh(): Promise<T | undefined>;
  /** Retries either the failed initial load or the failed refresh. */
  retry(): Promise<T | undefined>;
  /** Clears the inline refresh error banner without discarding loaded data. */
  dismissRefreshError(): void;
}

function extractErrorMessage(err: unknown, fallback: string): string {
  if (err instanceof Error && err.message.trim().length > 0) {
    return err.message.trim();
  }
  return fallback;
}

/**
 * Svelte 5 runes helper for Review Inbox queue loading and refreshing.
 *
 * Separates initial-load state (`loading`, `error`) from post-load refresh state (`refreshing`,
 * `refreshError`) so manual refreshes and post-decision reloads keep loaded items visible, and
 * guards every request with a monotonic sequence counter so stale out-of-order responses are
 * ignored.
 */
export function createInboxQueueLoader<T = void>(
  options: InboxQueueLoaderOptions<T>
): InboxQueueLoader<T> {
  const loadErrorMessage = options.loadErrorMessage ?? 'Something went wrong.';
  const reloadErrorMessage = options.reloadErrorMessage ?? loadErrorMessage;

  let hasLoaded = $state(false);
  let loading = $state(options.initialLoading ?? true);
  let refreshing = $state(false);
  let error = $state<string | null>(null);
  let refreshError = $state<string | null>(null);
  let seq = 0;

  async function run(): Promise<T | undefined> {
    const current = ++seq;
    const isRefresh = untrack(() => hasLoaded);

    if (isRefresh) {
      refreshing = true;
      loading = false;
    } else {
      loading = true;
      refreshing = false;
      error = null;
      refreshError = null;
    }

    try {
      const data = await options.fetch();
      if (current !== seq) return undefined;
      options.onSuccess?.(data);
      hasLoaded = true;
      loading = false;
      refreshing = false;
      error = null;
      refreshError = null;
      return data;
    } catch (err) {
      if (current !== seq) return undefined;
      if (isRefresh) {
        refreshing = false;
        refreshError = extractErrorMessage(err, reloadErrorMessage);
      } else {
        loading = false;
        error = extractErrorMessage(err, loadErrorMessage);
      }
      return undefined;
    }
  }

  return {
    get hasLoaded() {
      return hasLoaded;
    },
    get loading() {
      return loading;
    },
    get refreshing() {
      return refreshing;
    },
    get error() {
      return error;
    },
    get refreshError() {
      return refreshError;
    },
    load() {
      return run();
    },
    refresh() {
      return run();
    },
    retry() {
      return run();
    },
    dismissRefreshError() {
      refreshError = null;
    }
  };
}
