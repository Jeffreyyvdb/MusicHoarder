import { tick } from 'svelte';
import {
  JOB_CONFIRM_COPY,
  pipelineOverlay,
  type JobConfirm,
  type StageKey
} from '#lib/stores/pipeline-overlay.svelte.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import { pipelineStateAnnouncement, type PipelineCoarseState } from '#lib/announcements.ts';
import { captureFocusHandoff, isFocusableTarget, resolveFocusTarget } from '#lib/focus-handoff.ts';

const STAGE_KEYS: readonly StageKey[] = ['scan', 'fingerprint', 'enrich', 'build'];

export type JobConfirmCopy = (typeof JOB_CONFIRM_COPY)[JobConfirm];

export type PipelineConfirmController = {
  open: boolean;
  readonly kind: JobConfirm;
  readonly copy: JobConfirmCopy;
  requestStop: () => void;
  togglePause: (key: StageKey) => void;
  confirmAction: () => void;
};

/**
 * Per-instance confirmation controller for pipeline stop / pause-build actions.
 * Keeping `open` and `kind` local to each mounted surface ensures opening a dialog
 * in the bottom drawer never opens a second modal on the underlying pipeline page.
 */
export function createPipelineConfirm(): PipelineConfirmController {
  let open = $state(false);
  let kind = $state<JobConfirm>('stop');
  const copy = $derived(JOB_CONFIRM_COPY[kind]);

  function ask(nextKind: JobConfirm): void {
    kind = nextKind;
    open = true;
  }

  function requestStop(): void {
    if (pipelineOverlay.needsConfirm('stop')) ask('stop');
    else void pipelineOverlay.cancelRunning();
  }

  function togglePause(key: StageKey): void {
    const paused = pipelineOverlay.isStagePaused(key);
    if (!paused && key === 'build' && pipelineOverlay.needsConfirm('pause-build')) {
      ask('pause-build');
    } else {
      void pipelineOverlay.setStagePaused(key, !paused);
    }
  }

  function confirmAction(): void {
    // Closed before the request starts rather than after the Action's own close.
    open = false;
    if (kind === 'stop') void pipelineOverlay.cancelRunning();
    else void pipelineOverlay.setStagePaused('build', true);
  }

  return {
    get open() {
      return open;
    },
    set open(value: boolean) {
      open = value;
    },
    get kind() {
      return kind;
    },
    get copy() {
      return copy;
    },
    requestStop,
    togglePause,
    confirmAction
  };
}

/**
 * Announces coarse pipeline state transitions (`running`, `paused`, `idle`) through
 * `liveAnnouncer`. The drawer and the pipeline page can both be mounted, so the same message
 * within a second is spoken once; a different one always is, or the last state heard is wrong.
 */
const REPEAT_WINDOW_MS = 1000;
let lastStateSpoken: { message: string; at: number } | null = null;

export function usePipelineStateAnnouncements(): void {
  const coarseState = $derived<PipelineCoarseState>(
    STAGE_KEYS.some((k) => pipelineOverlay.isStageRunning(k) && !pipelineOverlay.isStagePaused(k))
      ? 'running'
      : STAGE_KEYS.some((k) => pipelineOverlay.isStagePaused(k))
        ? 'paused'
        : 'idle'
  );

  let previousCoarseState: PipelineCoarseState | null = null;
  $effect(() => {
    const next = coarseState;
    const message = pipelineStateAnnouncement(previousCoarseState, next);
    previousCoarseState = next;
    if (!message) return;
    const now = Date.now();
    if (lastStateSpoken?.message === message && now - lastStateSpoken.at < REPEAT_WINDOW_MS) return;
    lastStateSpoken = { message, at: now };
    liveAnnouncer.announce(message, { politeness: 'polite', channel: 'pipeline-status' });
  });
}

const MODAL_DIALOG_SELECTOR =
  '[aria-modal="true"], [role="dialog"], [role="alertdialog"], dialog[open]';

/**
 * Returns `true` when another visible modal dialog is open in the document so non-modal overlays
 * (like the bottom import pipeline drawer) do not preempt its Escape handling.
 */
export function hasOpenModalDialog(): boolean {
  if (typeof document === 'undefined' || typeof document.querySelectorAll !== 'function') {
    return false;
  }
  const dialogs = document.querySelectorAll<HTMLElement>(MODAL_DIALOG_SELECTOR);
  for (const dialog of dialogs) {
    if (dialog.getAttribute?.('data-state') === 'closed') continue;
    if (isFocusableTarget(dialog)) return true;
  }
  return false;
}

export type PipelineDrawerFocusOptions = {
  getDrawerEl: () => HTMLElement | null;
  isConfirmOpen: () => boolean;
};

export type PipelineDrawerFocusController = {
  closeDrawer: () => void;
  handleKeydown: (
    event: Pick<
      KeyboardEvent,
      'key' | 'defaultPrevented' | 'altKey' | 'ctrlKey' | 'metaKey' | 'preventDefault'
    >
  ) => void;
};

/**
 * Manages focus entry, Escape dismissal, and focus return for `ImportPipelineDrawer`:
 * - Moves focus to the drawer after `tick()` on user-driven opens (never on persisted reload or
 *   when the drawer is hidden on `< md` viewports).
 * - Dismisses on Escape unless already prevented, `PipelineConfirmDialog` is open, another modal
 *   dialog is open, or the drawer is hidden.
 * - Restores focus to the recorded opener or `#mh-content` via `captureFocusHandoff`.
 */
export function createPipelineDrawerFocus(
  options: PipelineDrawerFocusOptions
): PipelineDrawerFocusController {
  $effect(() => {
    const el = options.getDrawerEl();
    void pipelineOverlay.focusRequest;
    if (!el || !pipelineOverlay.consumeFocusOnOpen()) return;
    let cancelled = false;
    void tick().then(() => {
      if (cancelled) return;
      const target = resolveFocusTarget([el]);
      target?.focus({ preventScroll: true });
    });
    return () => {
      cancelled = true;
    };
  });

  function closeDrawer(): void {
    const handoff = captureFocusHandoff(options.getDrawerEl());
    const opener = pipelineOverlay.consumeOpener();
    pipelineOverlay.setOpen(false);
    void handoff.moveAfterTick([
      opener,
      () =>
        typeof document !== 'undefined' ? document.querySelector<HTMLElement>('#mh-content') : null
    ]);
  }

  function handleKeydown(
    event: Pick<
      KeyboardEvent,
      'key' | 'defaultPrevented' | 'altKey' | 'ctrlKey' | 'metaKey' | 'preventDefault'
    >
  ): void {
    if (event.key !== 'Escape' || event.defaultPrevented) return;
    if (event.altKey || event.ctrlKey || event.metaKey) return;
    if (options.isConfirmOpen()) return;
    if (!isFocusableTarget(options.getDrawerEl())) return;
    if (hasOpenModalDialog()) return;
    event.preventDefault();
    closeDrawer();
  }

  return { closeDrawer, handleKeydown };
}
