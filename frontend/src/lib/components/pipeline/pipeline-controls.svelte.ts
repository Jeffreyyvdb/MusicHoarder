import {
  JOB_CONFIRM_COPY,
  pipelineOverlay,
  type JobConfirm,
  type StageKey
} from '#lib/stores/pipeline-overlay.svelte.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import { pipelineStateAnnouncement, type PipelineCoarseState } from '#lib/announcements.ts';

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
 * `liveAnnouncer` on channel `pipeline-status` with a 1000ms throttle so simultaneous
 * mounted surfaces (drawer + pipeline page) coalesce duplicate announcements.
 */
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
    if (message) {
      liveAnnouncer.announce(message, {
        politeness: 'polite',
        channel: 'pipeline-status',
        throttleMs: 1000
      });
    }
  });
}
