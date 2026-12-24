import type { PlaylistCollection } from '#lib/api-client.ts';
import { baseCollator, defaultCollator } from '#lib/collation.ts';
import { formatRelativeTime } from '#lib/formatters.ts';
import { poll } from '#lib/poll.ts';

export const PLAYLIST_SYNC_POLL_INTERVAL_MS = 5_000;
export const PLAYLIST_SYNC_POLL_TIMEOUT_MS = 120_000;

export type PlaylistPollMode = 'subscribe' | 'regenerate';

export interface PlaylistSyncBanner {
  type: 'success' | 'error';
  message: string;
  retryable?: boolean;
}

export function collectionKey(c: Pick<PlaylistCollection, 'kind' | 'spotifyPlaylistId'>): string {
  return `${c.kind}\u0000${c.spotifyPlaylistId ?? ''}`;
}

export function dedupeCollections(items: readonly PlaylistCollection[]): PlaylistCollection[] {
  const seen = new Set<string>();
  return items.filter((c) => {
    const k = collectionKey(c);
    if (seen.has(k)) return false;
    seen.add(k);
    return true;
  });
}

function kindRank(kind: PlaylistCollection['kind']): number {
  return kind === 'LikedSongs' ? 0 : 1;
}

export function compareCollections(a: PlaylistCollection, b: PlaylistCollection): number {
  const rankDiff = kindRank(a.kind) - kindRank(b.kind);
  if (rankDiff !== 0) return rankDiff;
  const nameDiff = baseCollator.compare(a.name, b.name);
  if (nameDiff !== 0) return nameDiff;
  return defaultCollator.compare(collectionKey(a), collectionKey(b));
}

/**
 * Updates an existing collection row by key, or inserts it in sorted order (`LikedSongs` first,
 * then alphabetical by name) when missing — e.g. restoring an unsubscribed row via Undo while
 * Spotify is disconnected. Never introduces duplicate keys.
 */
export function upsertCollectionSorted(
  collections: readonly PlaylistCollection[],
  item: PlaylistCollection
): PlaylistCollection[] {
  const key = collectionKey(item);
  const existingIdx = collections.findIndex((c) => collectionKey(c) === key);
  if (existingIdx !== -1) {
    const next = [...collections];
    next[existingIdx] = item;
    return next;
  }
  const next = [...collections, item];
  next.sort(compareCollections);
  return next;
}

export function collectionSubtitle(c: PlaylistCollection, spotifyConnected: boolean): string {
  if (!c.subscribed) {
    return `${c.spotifyTrackTotal.toLocaleString()} track${c.spotifyTrackTotal === 1 ? '' : 's'}${
      c.ownerName ? ` · ${c.ownerName}` : ''
    }`;
  }
  if (!c.lastGeneratedAtUtc) {
    return spotifyConnected ? 'Generating…' : 'Will export when Spotify reconnects';
  }
  return `${c.matchedTrackCount.toLocaleString()} of ${c.spotifyTrackTotal.toLocaleString()} matched · ${formatRelativeTime(c.lastGeneratedAtUtc)}`;
}

export function parseTimestampMs(iso: string | null | undefined): number | null {
  if (!iso) return null;
  const ms = Date.parse(iso);
  return Number.isFinite(ms) ? ms : null;
}

export interface PlaylistExportPollerOptions {
  /** Performs a background reload and returns true on success, false on failure. */
  tick: () => Promise<boolean>;
  /** Reads the latest loaded collections after a tick. */
  getCollections: () => readonly PlaylistCollection[];
  /** Reads the latest Spotify connection state after a tick. */
  isSpotifyConnected: () => boolean;
  /** Called when all targeted subscribed collections report a fresh `lastGeneratedAtUtc`. */
  onComplete: (mode: PlaylistPollMode) => void;
  /** Called when the polling cap elapses before all targets report a fresh timestamp. */
  onTimeout: () => void;
  /** Called if Spotify disconnects while polling is active. */
  onDisconnected?: () => void;
  intervalMs?: number;
  timeoutMs?: number;
  now?: () => number;
}

export interface StartPollInput {
  targetKeys: readonly string[];
  /** When the server took the request, by its own clock: the browser's may be minutes off. */
  requestedAtUtc: string;
  mode: PlaylistPollMode;
  existingCollections?: readonly PlaylistCollection[];
}

export interface PlaylistExportPoller {
  start: (input: StartPollInput) => void;
  evaluate: (collections: readonly PlaylistCollection[], spotifyConnected: boolean) => void;
  removeTarget: (key: string) => void;
  stop: () => void;
  destroy: () => void;
  isPolling: () => boolean;
}

/**
 * Bounded, visibility-aware polling controller for background playlist exports.
 *
 * Uses `poll()` from `#lib/poll.ts` so ticks pause while the tab is hidden, catch up when shown,
 * and never stack overlapping requests. Stops early once every targeted subscribed collection
 * reports a `lastGeneratedAtUtc` newer than its trigger baseline, or at `timeoutMs` (120s).
 */
export function createPlaylistExportPoller(
  options: PlaylistExportPollerOptions
): PlaylistExportPoller {
  const intervalMs = options.intervalMs ?? PLAYLIST_SYNC_POLL_INTERVAL_MS;
  const timeoutMs = options.timeoutMs ?? PLAYLIST_SYNC_POLL_TIMEOUT_MS;
  const now = options.now ?? (() => Date.now());

  let destroyed = false;
  let polling = false;
  let stopPoll: (() => void) | null = null;
  let startedAtMs = 0;
  let mode: PlaylistPollMode = 'subscribe';
  const targets = new Map<string, number>();

  function clearPolling() {
    stopPoll?.();
    stopPoll = null;
    polling = false;
    targets.clear();
  }

  function evaluate(collections: readonly PlaylistCollection[], spotifyConnected: boolean) {
    if (destroyed || !polling) return;

    if (!spotifyConnected) {
      clearPolling();
      options.onDisconnected?.();
      return;
    }

    const byKey = new Map<string, PlaylistCollection>();
    for (const c of collections) {
      byKey.set(collectionKey(c), c);
    }

    let remainingSubscribedTargets = 0;
    let allUpdated = true;

    for (const [key, baselineMs] of targets) {
      const row = byKey.get(key);
      if (!row || !row.subscribed) continue;
      remainingSubscribedTargets += 1;
      const generatedMs = parseTimestampMs(row.lastGeneratedAtUtc);
      if (generatedMs === null || generatedMs <= baselineMs) {
        allUpdated = false;
      }
    }

    if (remainingSubscribedTargets === 0 || allUpdated) {
      const completedMode = mode;
      clearPolling();
      options.onComplete(completedMode);
      return;
    }

    if (now() - startedAtMs >= timeoutMs) {
      clearPolling();
      options.onTimeout();
    }
  }

  function start(input: StartPollInput) {
    if (destroyed || input.targetKeys.length === 0) return;

    const existingByKey = new Map<string, PlaylistCollection>();
    if (input.existingCollections) {
      for (const c of input.existingCollections) {
        existingByKey.set(collectionKey(c), c);
      }
    }

    const requestedMs = parseTimestampMs(input.requestedAtUtc) ?? 0;
    for (const key of input.targetKeys) {
      const prevGeneratedMs = parseTimestampMs(existingByKey.get(key)?.lastGeneratedAtUtc);
      const prevTargetMs = targets.get(key);
      const baseline = Math.max(requestedMs, prevGeneratedMs ?? 0, prevTargetMs ?? 0);
      targets.set(key, baseline);
    }

    mode = input.mode;
    startedAtMs = now();

    if (polling) return;
    polling = true;

    const stop = poll(async () => {
      if (destroyed || !polling) {
        clearPolling();
        return;
      }
      const ok = await options.tick();
      if (destroyed || !polling || !ok) return;
      evaluate(options.getCollections(), options.isSpotifyConnected());
    }, intervalMs);

    if (destroyed || !polling) {
      stop();
      return;
    }
    stopPoll = stop;
  }

  function removeTarget(key: string) {
    targets.delete(key);
    if (polling && targets.size === 0) {
      clearPolling();
    }
  }

  function stop() {
    clearPolling();
  }

  function destroy() {
    destroyed = true;
    clearPolling();
  }

  return {
    start,
    evaluate,
    removeTarget,
    stop,
    destroy,
    isPolling: () => polling
  };
}
