/**
 * Adaptive visibility-aware poller for `LibraryOfflineBanner`:
 * - Starts at 30 seconds to match `DirectoryProbeIntervalSeconds = 30` on the backend.
 * - Backs off to 60 seconds after consecutive healthy checks while directories stay online.
 * - Resets to 15 seconds while a directory is offline so reconnection is noticed promptly.
 * - Applies the active interval as a visibility-return cooldown so rapid tab switches do not
 *   fire back-to-back requests.
 */
import { fetchLibraryAvailability, type LibraryAvailability } from '#lib/api/overview.ts';
import { poll } from '#lib/poll.ts';

export const LIBRARY_AVAILABILITY_DEFAULT_MS = 30_000;
export const LIBRARY_AVAILABILITY_BACKOFF_MS = 60_000;
export const LIBRARY_AVAILABILITY_OFFLINE_MS = 15_000;
const HEALTHY_BACKOFF_THRESHOLD = 2;

export interface LibraryOfflinePoller {
  readonly availability: LibraryAvailability | null;
  readonly intervalMs: number;
  start(): () => void;
}

export function createLibraryOfflinePoller(
  fetcher: () => Promise<LibraryAvailability> = fetchLibraryAvailability
): LibraryOfflinePoller {
  let availability = $state<LibraryAvailability | null>(null);
  let intervalMs = $state(LIBRARY_AVAILABILITY_DEFAULT_MS);

  let consecutiveHealthy = 0;
  let lastFetchAt: number | null = null;
  let stopPoll: (() => void) | null = null;
  let stopped = false;

  function schedule(nextIntervalMs: number, immediate: boolean): void {
    if (stopped) return;
    if (!immediate && stopPoll !== null && intervalMs === nextIntervalMs) return;
    stopPoll?.();
    intervalMs = nextIntervalMs;
    stopPoll = poll(() => refresh(), nextIntervalMs, {
      immediate,
      visibilityCooldownMs: nextIntervalMs,
      lastRunAt: lastFetchAt
    });
  }

  async function refresh(): Promise<void> {
    if (stopped) return;
    lastFetchAt = Date.now();
    try {
      const next = await fetcher();
      if (stopped) return;
      availability = next;
      const isOffline = !next.sourceAvailable || !next.destinationAvailable;
      if (isOffline) {
        consecutiveHealthy = 0;
        schedule(LIBRARY_AVAILABILITY_OFFLINE_MS, false);
      } else {
        consecutiveHealthy += 1;
        const target =
          consecutiveHealthy >= HEALTHY_BACKOFF_THRESHOLD
            ? LIBRARY_AVAILABILITY_BACKOFF_MS
            : LIBRARY_AVAILABILITY_DEFAULT_MS;
        schedule(target, false);
      }
    } catch {
      if (stopped) return;
      availability = null;
      consecutiveHealthy = 0;
      schedule(LIBRARY_AVAILABILITY_DEFAULT_MS, false);
    }
  }

  function start(): () => void {
    stopped = false;
    consecutiveHealthy = 0;
    lastFetchAt = null;
    schedule(LIBRARY_AVAILABILITY_DEFAULT_MS, true);
    return () => {
      stopped = true;
      stopPoll?.();
      stopPoll = null;
    };
  }

  return {
    get availability() {
      return availability;
    },
    get intervalMs() {
      return intervalMs;
    },
    start
  };
}
