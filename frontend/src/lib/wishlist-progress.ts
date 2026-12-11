import type { WishlistItem, WishlistSource } from '#lib/api-client.ts';
import { poll } from '#lib/poll.ts';

/** How often a list with downloads on the way is read again. */
export const REQUESTS_POLL_MS = 5000;

/** True while any of these requests is waiting for, or in, the downloader. */
export function hasRequestsInFlight(
  items: readonly Pick<WishlistItem, 'status' | 'nextAttemptAtUtc'>[]
): boolean {
  return items.some(
    (item) =>
      item.status === 'Pending' ||
      item.status === 'Downloading' ||
      (item.status === 'Failed' && item.nextAttemptAtUtc != null)
  );
}

/**
 * How long a new source's first read is waited for. Its rows appear as soon as the read saves its
 * first page, so this only needs to outlast a slow start, not a whole playlist; a read that failed
 * leaves the source unsynced for good, and the list should not poll for that forever.
 */
export const FIRST_SYNC_WAIT_MS = 10 * 60_000;

/**
 * True while a source added in the last few minutes has not finished its first read: adding one
 * answers before its tracks are on the wishlist, so an empty list then is not a settled one.
 */
export function hasSourcesSyncing(
  sources: readonly Pick<WishlistSource, 'lastSyncedAtUtc' | 'createdAtUtc'>[],
  now = Date.now()
): boolean {
  return sources.some(
    (source) =>
      source.lastSyncedAtUtc == null && now - Date.parse(source.createdAtUtc) < FIRST_SYNC_WAIT_MS
  );
}

/**
 * Keeps a wishlist current for an account that is not told when a download run starts or ends.
 * The run's progress stream describes the library owner's queue and stays idle for everyone else,
 * so their own rows are the only sign that something is on its way: while one is, `reload` runs
 * on a timer. Returns what stops it, or nothing when there is nothing to wait for.
 */
export function watchRequestsInFlight(
  inFlight: boolean,
  reload: () => unknown
): (() => void) | void {
  if (!inFlight) return;
  return poll(reload, REQUESTS_POLL_MS);
}

const activityListeners = new Set<() => void>();

/** Notify mounted Wishlist views that a track or source was just added (e.g. from the top bar). */
export function notifyWishlistActivity(): void {
  for (const listener of activityListeners) listener();
}

/** Subscribe to additions made outside the Wishlist view; returns an unsubscribe function. */
export function onWishlistActivity(listener: () => void): () => void {
  activityListeners.add(listener);
  return () => {
    activityListeners.delete(listener);
  };
}
