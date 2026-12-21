import { ApiError } from '#lib/api-client.ts';

export type CatalogLoad<T> =
  | { status: 'loading' }
  | { status: 'ready'; data: T }
  | { status: 'missing' }
  | { status: 'error'; message: string };

export function catalogFailure(err: unknown): CatalogLoad<never> {
  if (err instanceof ApiError) {
    if (err.status === 404) return { status: 'missing' };
    if (err.code === 'provider_disabled') {
      return { status: 'error', message: 'The catalog is switched off on this server.' };
    }
  }
  return { status: 'error', message: 'The catalog is not answering right now.' };
}

function catalogRefreshError(err: unknown): string {
  const failure = catalogFailure(err);
  if (failure.status === 'error') return failure.message;
  return 'This catalog item is no longer available.';
}

export function loadCatalog<T>(read: (signal: AbortSignal) => Promise<T>): {
  readonly state: CatalogLoad<T>;
  readonly refreshing: boolean;
  readonly refreshError: string | null;
  retry: () => void;
  refresh: () => Promise<void>;
} {
  let state = $state.raw<CatalogLoad<T>>({ status: 'loading' });
  let refreshing = $state(false);
  let refreshError = $state<string | null>(null);
  let attempt = $state(0);

  let activeController: AbortController | null = null;
  let refreshController: AbortController | null = null;
  let disposed = false;

  function abortRefresh() {
    if (refreshController) {
      refreshController.abort();
      refreshController = null;
    }
    refreshing = false;
    refreshError = null;
  }

  $effect(() => () => {
    disposed = true;
    abortRefresh();
    activeController = null;
  });

  $effect(() => {
    void attempt;
    abortRefresh();
    const controller = new AbortController();
    activeController = controller;
    state = { status: 'loading' };
    read(controller.signal).then(
      (data) => {
        if (!controller.signal.aborted && activeController === controller && !disposed) {
          state = { status: 'ready', data };
        }
      },
      (err: unknown) => {
        if (!controller.signal.aborted && activeController === controller && !disposed) {
          state = catalogFailure(err);
        }
      }
    );
    return () => {
      controller.abort();
      abortRefresh();
      if (activeController === controller) activeController = null;
    };
  });

  async function refresh(): Promise<void> {
    if (disposed) return;
    if (state.status !== 'ready') {
      attempt += 1;
      return;
    }

    if (refreshController) {
      refreshController.abort();
    }
    const controller = new AbortController();
    refreshController = controller;
    activeController = controller;
    refreshing = true;
    refreshError = null;

    try {
      const data = await read(controller.signal);
      if (controller.signal.aborted || activeController !== controller || disposed) return;
      state = { status: 'ready', data };
      refreshError = null;
    } catch (err: unknown) {
      if (controller.signal.aborted || activeController !== controller || disposed) return;
      refreshError = catalogRefreshError(err);
    } finally {
      if (refreshController === controller) refreshController = null;
      if (activeController === controller) refreshing = false;
    }
  }

  return {
    get state() {
      return state;
    },
    get refreshing() {
      return refreshing;
    },
    get refreshError() {
      return refreshError;
    },
    retry: () => {
      attempt += 1;
    },
    refresh
  };
}
