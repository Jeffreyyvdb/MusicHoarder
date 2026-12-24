/**
 * Shared quality-grading progress store (`/api/quality/progress`).
 *
 * `QualityGradingErrorBanner`, `PipelineHomeV2`, and `/quality` all read the same reactive
 * snapshot through one visibility-aware `poll()` loop instead of running competing timers:
 * - Consumer-driven cadence negotiation picks the shortest interval among active subscribers
 *   (2s for active `/quality` runs, 8s for `/pipeline`, 30s for the shell error banner).
 * - The shell banner slows to one check every 5 minutes while grading is off, which is how it
 *   notices that another device switched grading on.
 * - Visibility-return catch-ups respect the active interval as a minimum cooldown so rapid tab
 *   switches never fire back-to-back requests.
 */
import { fetchQualityProgress, type QualityProgress } from '#lib/api/overview.ts';
import { poll } from '#lib/poll.ts';

/** How often a `slowWhenDisabled` subscriber asks while AI grading is off. */
export const DISABLED_INTERVAL_MS = 5 * 60_000;

export interface QualityProgressSubscribeOptions {
  /** Requested polling cadence in milliseconds. */
  intervalMs: number;
  /**
   * Slow down to {@link DISABLED_INTERVAL_MS} while AI grading is unconfigured or disabled (used
   * by shell banners; route-level subscribers like `/pipeline` and active `/quality` runs stay on
   * their requested cadence).
   */
  slowWhenDisabled?: boolean;
  /**
   * Trigger an immediate fetch on subscribe when no snapshot has been loaded yet or when the
   * cached snapshot is at least `intervalMs` old. Defaults to `true`.
   */
  immediate?: boolean;
  /** Called whenever a fresh `QualityProgress` snapshot is fetched. */
  onUpdate?: (progress: QualityProgress) => void;
  /** Called when a fetch fails. */
  onError?: (error: unknown) => void;
}

export interface QualityProgressStore {
  readonly data: QualityProgress | null;
  readonly loaded: boolean;
  readonly lastError: QualityProgress['lastError'];
  readonly aiGradingConfigured: boolean;
  readonly aiGradingEnabled: boolean;
  readonly lastFetchAt: number | null;
  readonly activeIntervalMs: number | null;
  subscribe(options: QualityProgressSubscribeOptions): () => void;
  refresh(): Promise<QualityProgress | null>;
}

interface Subscriber {
  intervalMs: number;
  slowWhenDisabled: boolean;
  onUpdate?: (progress: QualityProgress) => void;
  onError?: (error: unknown) => void;
}

export function createQualityProgressStore(
  fetcher: () => Promise<QualityProgress> = () => fetchQualityProgress()
): QualityProgressStore {
  let data = $state<QualityProgress | null>(null);
  let loaded = $state(false);

  // Non-reactive scheduling fields so `subscribe()` and `syncPoll()` never create accidental
  // Svelte `$effect` dependencies on the snapshot they write.
  let hasLoaded = false;
  let aiGradingDisabled = false;
  let lastFetchAt: number | null = null;
  let inFlight: Promise<QualityProgress | null> | null = null;
  let stopPoll: (() => void) | null = null;
  let activeIntervalMs: number | null = null;

  const subscribers = new Set<Subscriber>();

  function computeTargetInterval(): number | null {
    let shortest: number | null = null;
    for (const sub of subscribers) {
      const intervalMs =
        sub.slowWhenDisabled && hasLoaded && aiGradingDisabled
          ? Math.max(sub.intervalMs, DISABLED_INTERVAL_MS)
          : sub.intervalMs;
      if (shortest === null || intervalMs < shortest) shortest = intervalMs;
    }
    return shortest;
  }

  function stopPolling(): void {
    stopPoll?.();
    stopPoll = null;
    activeIntervalMs = null;
  }

  function syncPoll(): void {
    const target = computeTargetInterval();
    if (target === null) {
      stopPolling();
      return;
    }
    if (activeIntervalMs === target && stopPoll !== null) return;
    stopPolling();
    activeIntervalMs = target;
    stopPoll = poll(() => refresh(), target, {
      immediate: false,
      visibilityCooldownMs: target,
      lastRunAt: lastFetchAt
    });
  }

  function refresh(): Promise<QualityProgress | null> {
    if (inFlight) return inFlight;

    lastFetchAt = Date.now();
    const request = (async (): Promise<QualityProgress | null> => {
      try {
        const next = await fetcher();
        data = next;
        loaded = true;
        hasLoaded = true;
        aiGradingDisabled = next.aiGradingConfigured === false || next.aiGradingEnabled === false;
        // Snapshot subscribers before invoking callbacks so unsubscribes inside `onUpdate` are safe.
        for (const sub of Array.from(subscribers)) {
          if (subscribers.has(sub)) sub.onUpdate?.(next);
        }
        return next;
      } catch (err) {
        data = null;
        aiGradingDisabled = false;
        for (const sub of Array.from(subscribers)) {
          if (subscribers.has(sub)) sub.onError?.(err);
        }
        return null;
      } finally {
        inFlight = null;
        syncPoll();
      }
    })();

    inFlight = request;
    return request;
  }

  function subscribe(options: QualityProgressSubscribeOptions): () => void {
    const sub: Subscriber = {
      intervalMs: options.intervalMs,
      slowWhenDisabled: options.slowWhenDisabled ?? false,
      onUpdate: options.onUpdate,
      onError: options.onError
    };
    subscribers.add(sub);

    const immediate = options.immediate ?? true;
    const isStale =
      !hasLoaded || lastFetchAt === null || Date.now() - lastFetchAt >= sub.intervalMs;
    if (immediate && isStale) {
      void refresh();
    }
    syncPoll();

    return () => {
      if (!subscribers.delete(sub)) return;
      syncPoll();
    };
  }

  return {
    get data() {
      return data;
    },
    get loaded() {
      return loaded;
    },
    get lastError() {
      return data?.lastError ?? null;
    },
    get aiGradingConfigured() {
      return data?.aiGradingConfigured ?? true;
    },
    get aiGradingEnabled() {
      return data?.aiGradingEnabled ?? true;
    },
    get lastFetchAt() {
      return lastFetchAt;
    },
    get activeIntervalMs() {
      return activeIntervalMs;
    },
    subscribe,
    refresh
  };
}

export const qualityProgressStore = createQualityProgressStore();
