import type { QualityProgress } from '#lib/api-client.ts';
import { poll } from '#lib/poll.ts';

export const QUALITY_POLL_INTERVAL_MS = 2000;
export const QUALITY_POLL_MAX_TICKS = 600;

export function isAbortError(err: unknown): boolean {
  return (err instanceof DOMException || err instanceof Error) && err.name === 'AbortError';
}

export interface QualityPollOptions {
  fetchProgress: (signal: AbortSignal) => Promise<QualityProgress>;
  onProgress: (progress: QualityProgress) => void;
  onComplete: () => Promise<void> | void;
  onPollingChange: (polling: boolean) => void;
  onClearProgress: () => void;
  intervalMs?: number;
  maxTicks?: number;
}

export interface QualityPollController {
  start: () => void;
  stop: () => void;
  destroy: () => void;
  isPolling: () => boolean;
  isDestroyed: () => boolean;
}

/**
 * Lifecycle-managed polling controller for AI quality grading runs.
 *
 * Uses the shared `poll()` helper so background tabs pause and catch up on return,
 * caps polling at `maxTicks`, aborts any in-flight request on teardown, and guards
 * against state mutations after unmount.
 */
export function createQualityPollController(options: QualityPollOptions): QualityPollController {
  const intervalMs = options.intervalMs ?? QUALITY_POLL_INTERVAL_MS;
  const maxTicks = options.maxTicks ?? QUALITY_POLL_MAX_TICKS;

  let destroyed = false;
  let polling = false;
  let stopRunPoll: (() => void) | null = null;
  let controller: AbortController | null = null;

  function stopPolling() {
    stopRunPoll?.();
    stopRunPoll = null;
    controller?.abort();
    controller = null;
  }

  function finishPolling() {
    stopPolling();
    if (destroyed) return;
    if (polling) {
      polling = false;
      options.onPollingChange(false);
    }
    options.onClearProgress();
  }

  function start() {
    if (destroyed || polling) return;
    polling = true;
    options.onPollingChange(true);

    let ticks = 0;
    const stop = poll(
      async () => {
        if (destroyed) {
          stopPolling();
          return;
        }
        controller?.abort();
        const mine = new AbortController();
        controller = mine;
        try {
          const p = await options.fetchProgress(mine.signal);
          if (destroyed || mine.signal.aborted) return;
          ticks += 1;
          options.onProgress(p);
          if (!p.active || ticks >= maxTicks) {
            stopPolling();
            try {
              await options.onComplete();
            } finally {
              if (!destroyed) {
                polling = false;
                options.onPollingChange(false);
                options.onClearProgress();
              }
            }
          }
        } catch (err) {
          if (destroyed || mine.signal.aborted || isAbortError(err)) return;
          finishPolling();
        } finally {
          if (controller === mine) controller = null;
        }
      },
      intervalMs,
      { immediate: true }
    );

    if (destroyed || !polling) {
      stop();
      return;
    }
    stopRunPoll = stop;
  }

  function stop() {
    finishPolling();
  }

  function destroy() {
    destroyed = true;
    polling = false;
    stopPolling();
  }

  return {
    start,
    stop,
    destroy,
    isPolling: () => polling,
    isDestroyed: () => destroyed
  };
}
