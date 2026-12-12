import type { QualityProgress } from '#lib/api-client.ts';
import { isAdmin } from '#lib/auth/capabilities.ts';
import type { SessionUser } from '#lib/auth/session-types.ts';
import { poll } from '#lib/poll.ts';
import type { QualityProgressStore } from '#lib/stores/quality-progress.svelte.ts';

export type GradingStartMode = 'all' | 'outdated';

export type GradingProgressCount = {
  processed: number;
  total: number;
};

export type GradingStartResult =
  | { status: 'started'; enqueued: number }
  | { status: 'empty'; enqueued: 0 }
  | { status: 'duplicate' }
  | { status: 'forbidden' }
  | { status: 'unavailable' }
  | { status: 'cancelled' }
  | { status: 'error'; error: unknown };

export type GradingUser = Pick<SessionUser, 'role' | 'isAdmin'> | null | undefined;

export interface GradingRunOptions {
  /** Getter for the current session user; keeps capability checks reactive. */
  user: () => GradingUser;
  /**
   * Direct progress fetcher (used by `/album-quality`, which polls `/api/albums/quality/progress`).
   * Optional when `progressStore` is provided.
   */
  fetchProgress?: () => Promise<QualityProgress>;
  /**
   * Shared quality progress store (used by `/quality` so active 2s polling shares one timer with
   * the shell error banner instead of starting a duplicate `/api/quality/progress` loop).
   */
  progressStore?: QualityProgressStore;
  gradeAll: () => Promise<{ enqueued: number }>;
  gradeOutdated: () => Promise<{ enqueued: number }>;
  /** Called once when a polled grading run transitions from active to inactive. */
  onComplete: () => Promise<void> | void;
  /** Visibility-aware poll interval in milliseconds (defaults to 2000ms). */
  pollIntervalMs?: number;
}

export interface GradingRunController {
  /** Whether the current user is an admin allowed to inspect progress and trigger grading. */
  readonly canGrade: boolean;
  /** Whether a server-side grading run is currently active. */
  readonly active: boolean;
  /** Whether a grade-all / grade-outdated request is currently in flight. */
  readonly busy: boolean;
  /** True while a run is either queuing (`busy`) or draining (`active`). */
  readonly running: boolean;
  readonly processed: number;
  readonly total: number;
  /** Non-null when the run has a positive total to drive a determinate progress bar. */
  readonly progress: GradingProgressCount | null;
  /** Rounded completion percentage (0–100) when `total > 0`, otherwise `null`. */
  readonly percent: number | null;
  readonly aiGradingConfigured: boolean;
  readonly aiGradingEnabled: boolean;
  readonly lastError: QualityProgress['lastError'];
  /** True when the user can trigger a new grading run right now. */
  readonly canTrigger: boolean;
  /** Hydrate controller state from a progress payload; starts polling if `active` is true. */
  hydrate(progress: QualityProgress | null | undefined): void;
  /**
   * Fetch and hydrate progress for admins. Returns `null` without calling the network for
   * non-admin/demo sessions or after teardown.
   */
  loadProgress(): Promise<QualityProgress | null>;
  /** Start a full or outdated grading pass with admin, duplicate, and availability guards. */
  start(mode: GradingStartMode): Promise<GradingStartResult>;
  /** Cancel polling and ignore all in-flight responses. Return from `onMount` or `$effect`. */
  destroy(): void;
}

const DEFAULT_POLL_INTERVAL_MS = 2000;

/**
 * Shared Svelte 5 reactive controller for song (`/quality`) and album (`/album-quality`) AI
 * grading runs. Unifies initial progress hydration, visibility-aware polling via `#lib/poll.ts`,
 * teardown cancellation, duplicate-trigger prevention, and admin capability gating.
 */
export function createGradingRunController(options: GradingRunOptions): GradingRunController {
  const pollIntervalMs = options.pollIntervalMs ?? DEFAULT_POLL_INTERVAL_MS;

  let active = $state(false);
  let busy = $state(false);
  let processed = $state(0);
  let total = $state(0);
  // Assume configured & enabled until the API reports otherwise, so admin buttons do not flash disabled.
  let aiGradingConfigured = $state(true);
  let aiGradingEnabled = $state(true);
  let lastError = $state<QualityProgress['lastError']>(null);

  let stopPoll: (() => void) | null = null;
  let destroyed = false;

  function clearPolling() {
    stopPoll?.();
    stopPoll = null;
  }

  function applyCommonFields(p: QualityProgress) {
    aiGradingConfigured = p.aiGradingConfigured ?? true;
    aiGradingEnabled = p.aiGradingEnabled ?? true;
    lastError = p.lastError ?? null;
  }

  function clearActiveRun() {
    clearPolling();
    active = false;
    processed = 0;
    total = 0;
  }

  function handlePolledProgress(p: QualityProgress) {
    if (destroyed) return;
    applyCommonFields(p);
    if (p.active) {
      active = true;
      processed = p.processed ?? 0;
      total = p.total ?? total;
    } else {
      clearActiveRun();
      void options.onComplete();
    }
  }

  async function pollTick() {
    if (destroyed || !options.fetchProgress) return;
    try {
      const p = await options.fetchProgress();
      handlePolledProgress(p);
    } catch {
      if (destroyed) return;
      clearActiveRun();
    }
  }

  function ensurePolling() {
    if (destroyed || stopPoll !== null) return;
    if (options.progressStore) {
      stopPoll = options.progressStore.subscribe({
        intervalMs: pollIntervalMs,
        immediate: false,
        onUpdate: handlePolledProgress,
        onError: () => {
          if (destroyed) return;
          clearActiveRun();
        }
      });
      return;
    }
    stopPoll = poll(pollTick, pollIntervalMs);
  }

  function hydrate(p: QualityProgress | null | undefined) {
    if (destroyed || !p) return;
    applyCommonFields(p);
    if (p.active) {
      active = true;
      processed = p.processed ?? 0;
      total = p.total ?? 0;
      ensurePolling();
    } else {
      clearActiveRun();
    }
  }

  async function loadProgress(): Promise<QualityProgress | null> {
    if (destroyed || !isAdmin(options.user())) return null;
    try {
      const p = options.progressStore
        ? await options.progressStore.refresh()
        : options.fetchProgress
          ? await options.fetchProgress()
          : null;
      if (destroyed || !p) return null;
      hydrate(p);
      return p;
    } catch {
      return null;
    }
  }

  async function start(mode: GradingStartMode): Promise<GradingStartResult> {
    if (destroyed) return { status: 'cancelled' };
    if (!isAdmin(options.user())) return { status: 'forbidden' };
    if (busy || active) return { status: 'duplicate' };
    if (!aiGradingConfigured || !aiGradingEnabled) return { status: 'unavailable' };

    busy = true;
    try {
      const { enqueued } =
        mode === 'outdated' ? await options.gradeOutdated() : await options.gradeAll();
      if (destroyed) return { status: 'cancelled' };
      if (enqueued <= 0) {
        return { status: 'empty', enqueued: 0 };
      }
      active = true;
      processed = 0;
      total = enqueued;
      ensurePolling();
      return { status: 'started', enqueued };
    } catch (error) {
      if (destroyed) return { status: 'cancelled' };
      return { status: 'error', error };
    } finally {
      if (!destroyed) busy = false;
    }
  }

  function destroy() {
    destroyed = true;
    clearPolling();
  }

  return {
    get canGrade() {
      return isAdmin(options.user());
    },
    get active() {
      return active;
    },
    get busy() {
      return busy;
    },
    get running() {
      return busy || active;
    },
    get processed() {
      return processed;
    },
    get total() {
      return total;
    },
    get progress() {
      return total > 0 ? { processed, total } : null;
    },
    get percent() {
      return total > 0 ? Math.min(100, Math.round((processed / total) * 100)) : null;
    },
    get aiGradingConfigured() {
      return aiGradingConfigured;
    },
    get aiGradingEnabled() {
      return aiGradingEnabled;
    },
    get lastError() {
      return lastError;
    },
    get canTrigger() {
      return isAdmin(options.user()) && !busy && !active && aiGradingConfigured && aiGradingEnabled;
    },
    hydrate,
    loadProgress,
    start,
    destroy
  };
}
