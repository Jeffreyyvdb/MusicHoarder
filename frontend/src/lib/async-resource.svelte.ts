import { untrack } from 'svelte';
import { SvelteSet } from 'svelte/reactivity';

/**
 * Svelte 5 runes helpers for async data loads:
 * - `createAsyncResource`: single-value fetch lifecycle as a discriminated union
 *   (`idle` | `loading` | `ready` | `error`) with request sequence cancellation and `retry()`.
 * - `createKeyedAsyncCache`: per-key reactive cache with `untrack`-guarded lazy loading,
 *   deduplicated `retry()`, and generation-guarded `reset()`.
 */

export function formatAsyncError(reason: unknown, fallback: string): string {
  if (reason instanceof Error && reason.message.trim().length > 0) {
    return reason.message.trim();
  }
  if (typeof reason === 'string' && reason.trim().length > 0) {
    return reason.trim();
  }
  return fallback;
}

export type AsyncResourceState<T> =
  | { status: 'idle' }
  | { status: 'loading' }
  | { status: 'ready'; data: T }
  | { status: 'error'; error: string };

export type AsyncResourceOptions = {
  /** Message used when the rejected value is not an `Error` with a non-empty message. */
  fallbackError?: string;
};

export interface AsyncResource<T, Args extends unknown[] = []> {
  readonly state: AsyncResourceState<T>;
  readonly status: AsyncResourceState<T>['status'];
  readonly data: T | undefined;
  readonly error: string | null;
  readonly isIdle: boolean;
  readonly isLoading: boolean;
  readonly isRetrying: boolean;
  readonly isReady: boolean;
  readonly isError: boolean;
  load(...args: Args): Promise<T | undefined>;
  retry(): Promise<T | undefined>;
  /** Ignore any in-flight request without resetting the settled state. */
  cancel(): void;
  /** Cancel any in-flight request and return to `idle`. */
  reset(): void;
  /** Replace the current payload with a locally updated value and cancel any in-flight request. */
  setData(data: T): void;
}

export function createAsyncResource<T, Args extends unknown[] = []>(
  fetcher: (...args: Args) => Promise<T>,
  options: AsyncResourceOptions = {}
): AsyncResource<T, Args> {
  const fallbackError = options.fallbackError ?? 'Something went wrong.';

  let state = $state.raw<AsyncResourceState<T>>({ status: 'idle' });
  let retrying = $state(false);
  let seq = 0;
  let lastArgs: Args | null = null;

  async function run(args: Args, isRetry: boolean): Promise<T | undefined> {
    lastArgs = args;
    const current = ++seq;
    retrying = isRetry;
    state = { status: 'loading' };
    try {
      const data = await fetcher(...args);
      if (current !== seq) return undefined;
      retrying = false;
      state = { status: 'ready', data };
      return data;
    } catch (err) {
      if (current !== seq) return undefined;
      retrying = false;
      const message = err instanceof Error && err.message ? err.message : fallbackError;
      state = { status: 'error', error: message };
      return undefined;
    }
  }

  return {
    get state() {
      return state;
    },
    get status() {
      return state.status;
    },
    get data() {
      return state.status === 'ready' ? state.data : undefined;
    },
    get error() {
      return state.status === 'error' ? state.error : null;
    },
    get isIdle() {
      return state.status === 'idle';
    },
    get isLoading() {
      return state.status === 'loading';
    },
    get isRetrying() {
      return state.status === 'loading' && retrying;
    },
    get isReady() {
      return state.status === 'ready';
    },
    get isError() {
      return state.status === 'error';
    },
    load(...args: Args) {
      return run(args, false);
    },
    retry() {
      if (lastArgs === null) return Promise.resolve(undefined);
      return run(lastArgs, true);
    },
    cancel() {
      seq += 1;
    },
    reset() {
      seq += 1;
      lastArgs = null;
      retrying = false;
      state = { status: 'idle' };
    },
    setData(data: T) {
      seq += 1;
      retrying = false;
      state = { status: 'ready', data };
    }
  };
}

export interface KeyedAsyncCacheOptions<K extends string | number, T> {
  fetcher: (key: K) => Promise<T>;
  /** Message used when the rejected value is not an `Error` or non-empty string. */
  fallbackError?: string;
  onSuccess?: (key: K, value: T) => void;
  onError?: (key: K, message: string) => void;
}

export interface KeyedAsyncCache<K extends string | number, T> {
  valueOf(key: K | null | undefined): T | null;
  errorOf(key: K | null | undefined): string | null;
  isLoading(key: K | null | undefined): boolean;
  /**
   * Lazily trigger a single fetch for `key` when neither a cached value, a recorded error,
   * nor an in-flight request exists. Uses `untrack` so callers can invoke it inside `$effect`
   * without re-running when in-flight or error state updates.
   */
  ensureLoaded(key: K | null | undefined): void;
  /** Explicitly retry loading the value for `key` (deduplicated while in flight). */
  retry(key: K): Promise<void>;
  /** Clear all cached values, errors, and in-flight state, ignoring stale in-flight responses. */
  reset(): void;
}

/**
 * Per-key reactive cache for async detail loads.
 * Keeps results and errors isolated by key so out-of-order responses from rapid selection
 * switching update only their matching key, failed fetches stop until explicitly retried,
 * and `reset()` invalidates any stale in-flight completions.
 */
export function createKeyedAsyncCache<K extends string | number, T>(
  options: KeyedAsyncCacheOptions<K, T>
): KeyedAsyncCache<K, T> {
  const fallbackError = options.fallbackError ?? 'Something went wrong.';

  let values = $state<Partial<Record<K, T>>>({});
  let errors = $state<Partial<Record<K, string>>>({});
  const loadingKeys = new SvelteSet<K>();
  let generation = 0;

  async function loadKey(key: K): Promise<void> {
    if (loadingKeys.has(key)) return;
    const reqGen = generation;
    loadingKeys.add(key);
    try {
      const value = await options.fetcher(key);
      if (generation !== reqGen) return;
      values = { ...values, [key]: value };
      if (Object.hasOwn(errors, key)) {
        const next = { ...errors };
        delete next[key];
        errors = next;
      }
      options.onSuccess?.(key, value);
    } catch (reason) {
      if (generation !== reqGen) return;
      const message = formatAsyncError(reason, fallbackError);
      errors = { ...errors, [key]: message };
      options.onError?.(key, message);
    } finally {
      if (generation === reqGen) {
        loadingKeys.delete(key);
      }
    }
  }

  return {
    valueOf(key) {
      return key != null && Object.hasOwn(values, key) ? (values[key] ?? null) : null;
    },
    errorOf(key) {
      return key != null && Object.hasOwn(errors, key) ? (errors[key] ?? null) : null;
    },
    isLoading(key) {
      return key != null ? loadingKeys.has(key) && !Object.hasOwn(values, key) : false;
    },
    ensureLoaded(key) {
      if (key == null) return;
      untrack(() => {
        if (Object.hasOwn(values, key) || Object.hasOwn(errors, key) || loadingKeys.has(key)) {
          return;
        }
        void loadKey(key);
      });
    },
    retry(key) {
      return loadKey(key);
    },
    reset() {
      generation += 1;
      values = {};
      errors = {};
      loadingKeys.clear();
    }
  };
}
