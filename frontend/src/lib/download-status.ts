import type { ApiSong } from '#lib/api-client.ts';
import type { DownloadFailure, DownloadLibrary } from '#lib/native/downloads.ts';

export type DownloadFailureKey = DownloadFailure | 'unknown';

export interface DownloadFailureCopy {
  title: string;
  shortReason: string;
  severity: 'warning' | 'error';
  detail: (count: number) => string;
}

export interface DownloadFailureGroup {
  reason: DownloadFailureKey;
  count: number;
  title: string;
  shortReason: string;
  severity: 'warning' | 'error';
  detail: string;
}

export interface CollectionFailureSummary {
  failedCount: number;
  unfetchedCount: number;
  groups: DownloadFailureGroup[];
  hasSpaceFailure: boolean;
  hasAuthFailure: boolean;
  authOnly: boolean;
}

export interface DominantFailureSummary {
  reason: DownloadFailureKey;
  count: number;
  totalFailed: number;
  shortReason: string;
}

/** Priority order when surfacing multiple failure reasons so actionable blockers come first. */
const FAILURE_ORDER: readonly DownloadFailureKey[] = [
  'space',
  'device',
  'auth',
  'network',
  'server',
  'gone',
  'unknown'
];

export const DOWNLOAD_RING_RADIUS = 18;
export const DOWNLOAD_RING_CIRCUMFERENCE = 2 * Math.PI * DOWNLOAD_RING_RADIUS;

export function formatSongCount(count: number): string {
  return count === 1 ? '1 song' : `${count.toLocaleString()} songs`;
}

export function downloadFailureCopy(reason: DownloadFailureKey): DownloadFailureCopy {
  switch (reason) {
    case 'space':
      return {
        title: 'Not enough space on iPhone',
        shortReason: 'Not enough space on iPhone',
        severity: 'warning',
        detail: (count) =>
          `${formatSongCount(count)} could not be downloaded. Free up space on your iPhone or remove old downloads, then try again.`
      };
    case 'device':
      return {
        title: 'Couldn’t save on this iPhone',
        shortReason: 'Couldn’t save on this iPhone',
        severity: 'error',
        detail: (count) =>
          `${formatSongCount(count)} could not be saved, though your iPhone has space left. Try again.`
      };
    case 'auth':
      return {
        title: 'Sign in again to continue',
        shortReason: 'Session expired — sign in again',
        severity: 'warning',
        detail: (count) =>
          `${formatSongCount(count)} could not be downloaded because your session expired. Sign in again to resume.`
      };
    case 'gone':
      return {
        title: 'No longer available',
        shortReason: 'No longer available in library',
        severity: 'error',
        detail: (count) =>
          count === 1
            ? '1 song could not be downloaded because it is no longer in this library.'
            : `${formatSongCount(count)} could not be downloaded because they are no longer in this library.`
      };
    case 'server':
      return {
        title: 'Server couldn’t send these songs',
        shortReason: 'Server couldn’t send the files',
        severity: 'error',
        detail: (count) =>
          `${formatSongCount(count)} could not be downloaded because your server ran into a problem. Try again in a moment.`
      };
    case 'network':
      return {
        title: 'Connection interrupted',
        shortReason: 'Connection interrupted',
        severity: 'error',
        detail: (count) =>
          `${formatSongCount(count)} could not be downloaded because the connection dropped. Check your Wi-Fi and try again.`
      };
    case 'unknown':
      return {
        title: 'Couldn’t finish downloading',
        shortReason: 'Some songs couldn’t be downloaded',
        severity: 'error',
        detail: (count) => `${formatSongCount(count)} could not be downloaded. Try again.`
      };
  }
}

/**
 * Groups failed songs in `collectionId` by plain-language reason and counts newly added songs
 * that are not yet in the kept collection.
 */
export function summarizeCollectionFailures(
  collectionId: string,
  songs: readonly ApiSong[],
  library: DownloadLibrary
): CollectionFailureSummary {
  const kept = library.collections.find((collection) => collection.id === collectionId);
  const named = new Set(kept?.songIds);
  const counts = new Map<DownloadFailureKey, number>();
  let failedCount = 0;
  let unfetchedCount = 0;

  for (const song of songs) {
    if (!named.has(song.id)) {
      unfetchedCount += 1;
      continue;
    }
    const entry = library.songs.get(song.id);
    if (!entry) {
      unfetchedCount += 1;
      continue;
    }
    if (entry.state === 'failed') {
      const key: DownloadFailureKey = entry.failure ?? 'unknown';
      counts.set(key, (counts.get(key) ?? 0) + 1);
      failedCount += 1;
    }
  }

  const groups: DownloadFailureGroup[] = [];
  for (const reason of FAILURE_ORDER) {
    const count = counts.get(reason) ?? 0;
    if (count === 0) continue;
    const copy = downloadFailureCopy(reason);
    groups.push({
      reason,
      count,
      title: copy.title,
      shortReason: copy.shortReason,
      severity: copy.severity,
      detail: copy.detail(count)
    });
  }

  const hasSpaceFailure = (counts.get('space') ?? 0) > 0;
  const hasAuthFailure = (counts.get('auth') ?? 0) > 0;
  const authOnly = hasAuthFailure && groups.length === 1 && unfetchedCount === 0;

  return {
    failedCount,
    unfetchedCount,
    groups,
    hasSpaceFailure,
    hasAuthFailure,
    authOnly
  };
}

/** Summarizes the dominant failure reason across all failed songs in the device library. */
export function dominantLibraryFailure(library: DownloadLibrary): DominantFailureSummary | null {
  const counts = new Map<DownloadFailureKey, number>();
  let totalFailed = 0;

  for (const entry of library.songs.values()) {
    if (entry.state !== 'failed') continue;
    const key: DownloadFailureKey = entry.failure ?? 'unknown';
    counts.set(key, (counts.get(key) ?? 0) + 1);
    totalFailed += 1;
  }

  if (totalFailed === 0) return null;

  let bestReason: DownloadFailureKey = 'unknown';
  let bestCount = -1;
  for (const reason of FAILURE_ORDER) {
    const count = counts.get(reason) ?? 0;
    if (count > bestCount) {
      bestCount = count;
      bestReason = reason;
    }
  }

  return {
    reason: bestReason,
    count: bestCount,
    totalFailed,
    shortReason: downloadFailureCopy(bestReason).shortReason
  };
}

/** A download at least this big is confirmed first. */
export const LARGE_DOWNLOAD_BYTES = 2 * 1024 ** 3;

export interface DownloadPlan {
  /** What is not on the phone yet, and so what this download adds. */
  songs: readonly ApiSong[];
  bytes: number;
}

/** What downloading `songs` would add to the phone. */
export function planDownload(
  songs: readonly ApiSong[],
  library: DownloadLibrary,
  sizeOf: (songs: readonly ApiSong[]) => number
): DownloadPlan {
  const missing = songs.filter((song) => library.songs.get(song.id)?.state !== 'ready');
  return { songs: missing, bytes: sizeOf(missing) };
}

/** Whether a download needs a look at its size before it starts. */
export function needsSizeCheck(bytes: number, freeBytes: number | null): boolean {
  return bytes >= LARGE_DOWNLOAD_BYTES || (freeBytes !== null && bytes > freeBytes);
}

/** The bytes `songs` take on the phone now. */
export function readyBytesOf(songs: readonly ApiSong[], library: DownloadLibrary): number {
  let bytes = 0;
  for (const { id } of songs) {
    const kept = library.songs.get(id);
    if (kept?.state === 'ready') bytes += kept.bytes ?? 0;
  }
  return bytes;
}

/** Computes clamped progress ratio [0, 1] and SVG dashoffset for the circular progress ring. */
export function downloadRingMetrics(
  ready: number,
  total: number
): {
  progress: number;
  dashOffset: number;
} {
  const progress = total > 0 ? Math.max(0, Math.min(1, ready / total)) : 0;
  return {
    progress,
    dashOffset: DOWNLOAD_RING_CIRCUMFERENCE * (1 - progress)
  };
}
