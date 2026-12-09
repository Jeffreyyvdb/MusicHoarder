import { toast } from 'svelte-sonner';

/** Ten seconds: long enough to notice a mistake, read the toast and reach Undo. */
export const UNDO_TOAST_DURATION_MS = 10_000;

export interface UndoableToastOptions {
  /** Primary toast message. */
  message: string;
  /** Optional secondary line (e.g. item title or preserved settings summary). */
  description?: string;
  /** Label for the undo action button. Defaults to `"Undo"`. */
  undoLabel?: string;
  /** Auto-dismiss timeout in milliseconds. Defaults to {@link UNDO_TOAST_DURATION_MS}. */
  duration?: number;
  /** Runs at most once if the user chooses Undo before the toast settles. */
  onUndo: () => void | Promise<void>;
  /**
   * Runs at most once when the toast auto-closes or is dismissed without Undo.
   * Omit for actions that already applied locally and only need restoration on Undo.
   */
  onCommit?: () => void | Promise<void>;
}

export interface UndoableToastHandle {
  /** The svelte-sonner toast id. */
  readonly id: string | number;
  /** Whether either Undo or commit has already run. */
  readonly settled: boolean;
  /** Programmatically trigger Undo, dismiss the toast, and prevent commit from running. */
  undo: () => void;
  /** Programmatically commit, dismiss the toast, and prevent Undo from running. */
  commit: () => void;
}

/**
 * Show a 10-second Undo toast with a single-settlement guard: whichever exit fires first
 * (Undo click, auto-close, manual dismiss, or programmatic settlement) runs once, and `onUndo`
 * and `onCommit` never both execute.
 */
export function scheduleUndoableToast(options: UndoableToastOptions): UndoableToastHandle {
  const {
    message,
    description,
    undoLabel = 'Undo',
    duration = UNDO_TOAST_DURATION_MS,
    onUndo,
    onCommit
  } = options;

  let settled = false;

  const settleCommit = () => {
    if (settled) return;
    settled = true;
    void onCommit?.();
  };

  const settleUndo = () => {
    if (settled) return;
    settled = true;
    void onUndo();
  };

  const id = toast(message, {
    description,
    duration,
    action: {
      label: undoLabel,
      onClick: settleUndo
    },
    onAutoClose: settleCommit,
    onDismiss: settleCommit
  });

  return {
    id,
    get settled() {
      return settled;
    },
    undo() {
      if (settled) return;
      settled = true;
      toast.dismiss(id);
      void onUndo();
    },
    commit() {
      if (settled) return;
      settled = true;
      toast.dismiss(id);
      void onCommit?.();
    }
  };
}
