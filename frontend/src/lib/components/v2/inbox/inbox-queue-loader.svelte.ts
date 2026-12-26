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
  /** Loads the queue, or refreshes it while keeping what is shown once a load has succeeded. */
  load(): Promise<T | undefined>;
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
  let loading = $state(true);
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
    load: run,
    dismissRefreshError() {
      refreshError = null;
    }
  };
}
