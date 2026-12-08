import { beforeEach, describe, expect, it, vi } from 'vitest';

const toastError = vi.fn();

vi.mock('svelte-sonner', () => ({
  toast: {
    error: (...args: unknown[]) => toastError(...args)
  }
}));

import { runMutation } from './ui-feedback.ts';

describe('runMutation', () => {
  beforeEach(() => {
    toastError.mockReset();
  });

  it('calls onSuccess and returns ok: true when the action resolves normally', async () => {
    const onSuccess = vi.fn();
    const outcome = await runMutation(async () => ({ ok: true as const, jobId: 'job-1' }), {
      fallbackError: 'Fallback',
      onSuccess
    });

    expect(outcome).toEqual({ ok: true, value: { ok: true, jobId: 'job-1' } });
    expect(onSuccess).toHaveBeenCalledWith({ ok: true, jobId: 'job-1' });
    expect(toastError).not.toHaveBeenCalled();
  });

  it('toasts the message and skips onSuccess on { ok: false, message } results', async () => {
    const onSuccess = vi.fn();
    const onError = vi.fn();
    const outcome = await runMutation(
      async () => ({ ok: false as const, status: 503, message: 'Enrichment service unavailable' }),
      {
        fallbackError: 'Could not start rescan.',
        onSuccess,
        onError
      }
    );

    expect(outcome).toEqual({ ok: false, message: 'Enrichment service unavailable' });
    expect(onSuccess).not.toHaveBeenCalled();
    expect(onError).toHaveBeenCalledWith('Enrichment service unavailable', {
      ok: false,
      status: 503,
      message: 'Enrichment service unavailable'
    });
    expect(toastError).toHaveBeenCalledWith('Enrichment service unavailable', undefined);
  });

  it('uses fallbackError when { ok: false } has an empty or missing message', async () => {
    const outcome = await runMutation(async () => ({ ok: false as const, message: '   ' }), {
      fallbackError: 'Could not start rescan.'
    });

    expect(outcome).toEqual({ ok: false, message: 'Could not start rescan.' });
    expect(toastError).toHaveBeenCalledWith('Could not start rescan.', undefined);
  });

  it('catches thrown Error instances and surfaces err.message', async () => {
    const onSuccess = vi.fn();
    const outcome = await runMutation(
      async () => {
        throw new Error('Network unreachable');
      },
      {
        fallbackError: 'Fallback error',
        onSuccess
      }
    );

    expect(outcome).toEqual({ ok: false, message: 'Network unreachable' });
    expect(onSuccess).not.toHaveBeenCalled();
    expect(toastError).toHaveBeenCalledWith('Network unreachable', undefined);
  });

  it('uses fallbackError when a non-Error value is thrown', async () => {
    const action = vi.fn().mockRejectedValue('boom');
    const outcome = await runMutation(action, {
      fallbackError: 'Something went wrong.'
    });

    expect(outcome).toEqual({ ok: false, message: 'Something went wrong.' });
    expect(toastError).toHaveBeenCalledWith('Something went wrong.', undefined);
  });

  it('attaches a Retry toast action when retry is provided', async () => {
    const retry = vi.fn();
    await runMutation(async () => ({ ok: false as const, message: 'Service down' }), {
      fallbackError: 'Fallback',
      retry
    });

    expect(toastError).toHaveBeenCalledWith('Service down', {
      action: { label: 'Retry', onClick: retry }
    });
  });
});
