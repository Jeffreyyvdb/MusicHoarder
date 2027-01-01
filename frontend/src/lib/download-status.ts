import type { ApiSong } from '#lib/api-client.ts';
import type { DownloadFailure, DownloadLibrary } from '#lib/native/downloads.ts';

export type DownloadFailureKey = DownloadFailure | 'unknown';

export interface DownloadFailureCopy {
  title: string;
  severity: 'warning' | 'error';
  detail: (count: number) => string;
}

export interface DownloadFailureGroup {
  reason: DownloadFailureKey;
  count: number;
  title: string;
  severity: 'warning' | 'error';
  detail: string;
}

export interface CollectionFailureSummary {
  failedCount: number;
  retryableCount: number;
  goneCount: number;
  goneSongIds: readonly number[];
  unfetchedCount: number;
  groups: DownloadFailureGroup[];
  hasSpaceFailure: boolean;
  hasAuthFailure: boolean;
}

export interface LibraryFailureSummary {
  failedCount: number;
  retryableCount: number;
  goneCount: number;
  goneSongIds: readonly number[];
  retryableSongIds: readonly number[];
  groups: DownloadFailureGroup[];
  hasSpaceFailure: boolean;
  hasAuthFailure: boolean;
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
        title: 'Not enough space on this phone',
        severity: 'warning',
        detail: (count) =>
          `${formatSongCount(count)} could not be downloaded. Free up space on your phone or remove old downloads, then try again.`
      };
    case 'device':
      return {
        title: 'Couldn’t save on this phone',
        severity: 'error',
        detail: (count) =>
          `${formatSongCount(count)} could not be saved, though your phone has space left. Try again.`
      };
    case 'auth':
      return {
        title: 'Sign in again to continue',
        severity: 'warning',
        detail: (count) =>
          `${formatSongCount(count)} could not be downloaded because your session expired. Sign in again to resume.`
      };
    case 'gone':
      return {
        title: 'No longer available',
        severity: 'error',
        detail: (count) =>
          count === 1
            ? '1 song could not be downloaded because it is no longer in this library.'
            : `${formatSongCount(count)} could not be downloaded because they are no longer in this library.`
      };
    case 'server':
      return {
        title: 'Server couldn’t send these songs',
        severity: 'error',
        detail: (count) =>
          `${formatSongCount(count)} could not be downloaded because your server ran into a problem. Try again in a moment.`
      };
    case 'network':
      return {
        title: 'Connection interrupted',
        severity: 'error',
        detail: (count) =>
          `${formatSongCount(count)} could not be downloaded because the connection dropped. Check your Wi-Fi and try again.`
      };
    case 'unknown':
      return {
        title: 'Couldn’t finish downloading',
        severity: 'error',
        detail: (count) => `${formatSongCount(count)} could not be downloaded. Try again.`
      };
  }
}

type FailureCounts = Map<DownloadFailureKey, number>;

function failureGroups(counts: FailureCounts): DownloadFailureGroup[] {
  return FAILURE_ORDER.flatMap((reason) => {
    const count = counts.get(reason) ?? 0;
    if (count === 0) return [];
    const { title, severity, detail } = downloadFailureCopy(reason);
    return [{ reason, count, title, severity, detail: detail(count) }];
  });
}

/** Every failed song on the phone, grouped by reason and separated into retryable vs unavailable. */
export function summarizeLibraryFailures(library: DownloadLibrary): LibraryFailureSummary {
  const counts: FailureCounts = new Map();
  const goneSongIds: number[] = [];
  const retryableSongIds: number[] = [];
  let failedCount = 0;

  for (const [id, { state, failure }] of library.songs) {
    if (state !== 'failed') continue;
    const key: DownloadFailureKey = failure ?? 'unknown';
    counts.set(key, (counts.get(key) ?? 0) + 1);
    failedCount += 1;
    if (key === 'gone') {
      goneSongIds.push(id);
    } else {
      retryableSongIds.push(id);
    }
  }

  const groups = failureGroups(counts);
  const goneCount = goneSongIds.length;
  const retryableCount = retryableSongIds.length;
  const hasSpaceFailure = (counts.get('space') ?? 0) > 0;
  const hasAuthFailure = (counts.get('auth') ?? 0) > 0;

  return {
    failedCount,
    retryableCount,
    goneCount,
    goneSongIds,
    retryableSongIds,
    groups,
    hasSpaceFailure,
    hasAuthFailure
  };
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
  const counts: FailureCounts = new Map();
  const goneSongIds: number[] = [];
  let failedCount = 0;
  let retryableCount = 0;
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
      if (key === 'gone') {
        goneSongIds.push(song.id);
      } else {
        retryableCount += 1;
      }
    }
  }

  const groups = failureGroups(counts);
  const goneCount = goneSongIds.length;
  const hasSpaceFailure = (counts.get('space') ?? 0) > 0;
  const hasAuthFailure = (counts.get('auth') ?? 0) > 0;

  return {
    failedCount,
    retryableCount,
    goneCount,
    goneSongIds,
    unfetchedCount,
    groups,
    hasSpaceFailure,
    hasAuthFailure
  };
}

/** How a track or a collection is marked. `ready` alone plays without a connection. */
export type DownloadMarkState = 'ready' | 'waiting' | 'waiting-wifi' | 'failed';

/** Spoken labels for a collection's download status icon. */
export const COLLECTION_DOWNLOAD_LABELS: Record<DownloadMarkState, string> = {
  ready: 'Downloaded',
  waiting: 'Downloading',
  'waiting-wifi': 'Waiting for Wi-Fi to download',
  failed: 'Not fully downloaded'
};

/**
 * The mark of every collection on the phone. One that only got some of its songs is `failed`: it
 * needs a look before it can be counted on without a connection.
 */
export function collectionMarks(library: DownloadLibrary): Map<string, DownloadMarkState> {
  const marks = new Map<string, DownloadMarkState>();
  for (const { id, songIds } of library.collections) {
    let mark: DownloadMarkState = 'ready';
    for (const songId of songIds) {
      const state = library.songs.get(songId)?.state;
      if (state === 'waiting') {
        mark = library.waitsForWifi ? 'waiting-wifi' : 'waiting';
        break;
      }
      if (state !== 'ready') mark = 'failed';
    }
    marks.set(id, mark);
  }
  return marks;
}

export interface DownloadsSummary {
  ready: number;
  waiting: number;
  failed: number;
  total: number;
}

/** Where everything on the phone stands, each song once however many collections it is in. */
export function summarizeDownloads(library: DownloadLibrary): DownloadsSummary {
  const summary = { ready: 0, waiting: 0, failed: 0, total: library.songs.size };
  for (const { state } of library.songs.values()) summary[state] += 1;
  return summary;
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

export type DownloadStatus =
  | { kind: 'none' }
  /** Some songs are on their way. */
  | { kind: 'working'; ready: number; total: number }
  /** Nothing is on its way, and some songs are not here: failed, or added to the list since. */
  | { kind: 'partial'; ready: number; total: number }
  | { kind: 'ready' };

/** How much of the list behind `collectionId`, as it is now, is on the phone. */
export function collectionStatus(
  library: Pick<DownloadLibrary, 'collections' | 'songs'>,
  collectionId: string,
  songs: readonly { id: number }[]
): DownloadStatus {
  const kept = library.collections.find((collection) => collection.id === collectionId);
  if (!kept) return { kind: 'none' };
  const named = new Set(kept.songIds);
  let ready = 0;
  let waiting = 0;
  for (const { id } of songs) {
    const state = named.has(id) ? library.songs.get(id)?.state : undefined;
    if (state === 'ready') ready += 1;
    else if (state === 'waiting') waiting += 1;
  }
  const total = songs.length;
  if (waiting > 0) return { kind: 'working', ready, total };
  return ready === total ? { kind: 'ready' } : { kind: 'partial', ready, total };
}
