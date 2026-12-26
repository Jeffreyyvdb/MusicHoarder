import { sendWithKeepalive } from '#lib/api/core.ts';
import { toast } from 'svelte-sonner';

/** Ten seconds: long enough to notice a mistake, read the toast and reach Undo. */
export const UNDO_TOAST_DURATION_MS = 10_000;

export interface UndoableToastOptions {
  /** Primary toast message. */
  message: string;
  /** Optional secondary line (e.g. item title or preserved settings summary). */
  description?: string;
  /** Runs at most once if the user chooses Undo before the toast settles. */
  onUndo: () => void | Promise<void>;
  /**
   * Runs at most once when the toast auto-closes or is dismissed without Undo.
   * Omit for actions that already applied locally and only need restoration on Undo.
   */
  onCommit?: () => void | Promise<void>;
}

export interface UndoableToastHandle {
  /** Programmatically trigger Undo, dismiss the toast, and prevent commit from running. */
  undo: () => void;
  /** Commit now and dismiss the toast; Undo can no longer run. */
  commit: () => void;
}

/** Commits not run yet, in the order they were announced. */
const waiting = new Set<() => void>();

// The toast says the removal is done. Leaving the page takes the Undo away, so it is done then.
if (typeof window !== 'undefined') {
  window.addEventListener('pagehide', () => {
    sendWithKeepalive(() => {
      for (const commit of waiting) commit();
    });
  });
}

/**
 * Show a 10-second Undo toast with a single-settlement guard: whichever exit fires first
 * (Undo click, auto-close, manual dismiss, or programmatic settlement) runs once, and `onUndo`
 * and `onCommit` never both execute.
 */
export function scheduleUndoableToast(options: UndoableToastOptions): UndoableToastHandle {
  const { message, description, onUndo, onCommit } = options;

  let settled = false;

  const settleCommit = () => {
    if (settled) return;
    settled = true;
    waiting.delete(settleCommit);
    void onCommit?.();
  };
  if (onCommit) waiting.add(settleCommit);

  const settleUndo = () => {
    if (settled) return;
    settled = true;
    waiting.delete(settleCommit);
    void onUndo();
  };

  const id = toast(message, {
    description,
    duration: UNDO_TOAST_DURATION_MS,
    action: {
      label: 'Undo',
      onClick: settleUndo
    },
    onAutoClose: settleCommit,
    onDismiss: settleCommit
  });

  return {
    undo() {
      if (settled) return;
      settleUndo();
      toast.dismiss(id);
    },
    commit() {
      if (settled) return;
      settleCommit();
      toast.dismiss(id);
    }
  };
}
