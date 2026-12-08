import { toast } from 'svelte-sonner';

export interface RunMutationOptions<T> {
  /** Fallback copy when an error or `{ ok: false }` result has no usable message. */
  fallbackError: string;
  /** Runs only when the mutation resolves without `{ ok: false }`. */
  onSuccess?: (result: T) => void | Promise<void>;
  /** Optional hook called after `toast.error` on failure. */
  onError?: (message: string, error: unknown) => void;
  /** Optional retry callback attached to the error toast. */
  retry?: () => void;
}

export type RunMutationOutcome<T> = { ok: true; value: T } | { ok: false; message: string };

function isFailureResult(value: unknown): value is { ok: false; message?: string | null } {
  return (
    typeof value === 'object' &&
    value !== null &&
    'ok' in value &&
    (value as { ok: unknown }).ok === false
  );
}

/**
 * Runs an async UI mutation, surfacing thrown errors and `{ ok: false, message }` results as a
 * Sonner error toast while keeping `onSuccess` strictly gated on success.
 */
export async function runMutation<T>(
  action: () => Promise<T>,
  options: RunMutationOptions<T>
): Promise<RunMutationOutcome<T>> {
  const toastOptions = options.retry
    ? { action: { label: 'Retry', onClick: options.retry } }
    : undefined;

  try {
    const result = await action();
    if (isFailureResult(result)) {
      const message = result.message?.trim() || options.fallbackError;
      toast.error(message, toastOptions);
      options.onError?.(message, result);
      return { ok: false, message };
    }
    await options.onSuccess?.(result);
    return { ok: true, value: result };
  } catch (err) {
    const message =
      err instanceof Error && err.message.trim() ? err.message : options.fallbackError;
    toast.error(message, toastOptions);
    options.onError?.(message, err);
    return { ok: false, message };
  }
}
