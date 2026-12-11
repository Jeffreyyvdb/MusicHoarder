/**
 * Svelte 5 runes helper for async data loads. Models a fetch lifecycle as a discriminated union
 * (`idle` | `loading` | `ready` | `error`) with request sequence cancellation and `retry()`,
 * so failed requests never collapse into empty arrays or false booleans.
 */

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
