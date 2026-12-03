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

export function loadCatalog<T>(read: (signal: AbortSignal) => Promise<T>): {
  readonly state: CatalogLoad<T>;
  retry: () => void;
} {
  let state = $state.raw<CatalogLoad<T>>({ status: 'loading' });
  let attempt = $state(0);

  $effect(() => {
    void attempt;
    const controller = new AbortController();
    state = { status: 'loading' };
    read(controller.signal).then(
      (data) => {
        if (!controller.signal.aborted) state = { status: 'ready', data };
      },
      (err: unknown) => {
        if (!controller.signal.aborted) state = catalogFailure(err);
      }
    );
    return () => controller.abort();
  });

  return {
    get state() {
      return state;
    },
    retry: () => {
      attempt += 1;
    }
  };
}
