import { beforeEach, describe, expect, it, vi } from 'vitest';

type ToastOptionsArg = {
  description?: string;
  duration?: number;
  action?: { label: string; onClick: () => void };
  onAutoClose?: () => void;
  onDismiss?: () => void;
};

const { toastMock, dismissMock } = vi.hoisted(() => {
  const dismiss = vi.fn();
  const fn = Object.assign(
    vi.fn((_message: string, _options?: ToastOptionsArg) => 'toast-1'),
    { dismiss }
  );
  return { toastMock: fn, dismissMock: dismiss };
});

vi.mock('svelte-sonner', () => ({ toast: toastMock }));

import { scheduleUndoableToast } from './undo-toast.ts';

function lastToastOptions(): ToastOptionsArg {
  const call = toastMock.mock.calls.at(-1);
  if (!call?.[1]) throw new Error('Expected toast to be called with options');
  return call[1];
}

describe('scheduleUndoableToast', () => {
  beforeEach(() => {
    toastMock.mockClear();
    dismissMock.mockClear();
  });

  it('runs only onUndo when Undo is clicked and ignores subsequent dismiss/auto-close', () => {
    const onUndo = vi.fn();
    const onCommit = vi.fn();

    const handle = scheduleUndoableToast({
      message: 'Removed from Favorites',
      onUndo,
      onCommit
    });

    const opts = lastToastOptions();
    opts.action?.onClick();
    opts.onDismiss?.();
    opts.onAutoClose?.();
    opts.action?.onClick();

    expect(handle.settled).toBe(true);
    expect(onUndo).toHaveBeenCalledTimes(1);
    expect(onCommit).not.toHaveBeenCalled();
  });

  it('runs onCommit once when auto-close fires before dismiss', () => {
    const onUndo = vi.fn();
    const onCommit = vi.fn();

    const handle = scheduleUndoableToast({
      message: 'Removed from wishlist',
      onUndo,
      onCommit
    });

    const opts = lastToastOptions();
    opts.onAutoClose?.();
    opts.onDismiss?.();
    opts.action?.onClick();

    expect(handle.settled).toBe(true);
    expect(onCommit).toHaveBeenCalledTimes(1);
    expect(onUndo).not.toHaveBeenCalled();
  });

  it('runs onCommit once when manually dismissed before auto-close', () => {
    const onUndo = vi.fn();
    const onCommit = vi.fn();

    scheduleUndoableToast({
      message: 'Unfollowed Portishead',
      onUndo,
      onCommit
    });

    const opts = lastToastOptions();
    opts.onDismiss?.();
    opts.onAutoClose?.();

    expect(onCommit).toHaveBeenCalledTimes(1);
    expect(onUndo).not.toHaveBeenCalled();
  });

  it('dismisses the toast and prevents commit when handle.undo() is called programmatically', () => {
    const onUndo = vi.fn();
    const onCommit = vi.fn();

    const handle = scheduleUndoableToast({
      message: 'Unfollowed Four Tet',
      onUndo,
      onCommit
    });

    handle.undo();
    // Simulate Sonner invoking onDismiss as a consequence of toast.dismiss(id).
    lastToastOptions().onDismiss?.();
    handle.undo();

    expect(handle.settled).toBe(true);
    expect(dismissMock).toHaveBeenCalledTimes(1);
    expect(dismissMock).toHaveBeenCalledWith('toast-1');
    expect(onUndo).toHaveBeenCalledTimes(1);
    expect(onCommit).not.toHaveBeenCalled();
  });
});
