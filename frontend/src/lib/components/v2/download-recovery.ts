import type { ApiSong } from '#lib/api-client.ts';
import {
  formatSongCount,
  needsSizeCheck,
  planDownload,
  type DownloadPlan,
  type LibraryFailureSummary
} from '#lib/download-status.ts';
import { formatBytesShort } from '#lib/formatters.ts';
import type { DownloadLibrary } from '#lib/native/downloads.ts';
import type { DownloadStatus } from '#lib/stores/downloads.svelte.ts';

export interface CollectionRemovalCopy {
  title: string;
  description: string;
  confirmLabel: string;
}

/**
 * Whether removing a collection download should ask for confirmation first.
 * Keeps `Stop download` immediate when `status.ready === 0` because no files exist on disk yet.
 */
export function shouldConfirmCollectionRemoval(status: DownloadStatus): boolean {
  if (status.kind === 'ready') return true;
  if (status.kind === 'working' || status.kind === 'partial') return status.ready > 0;
  return false;
}

export function collectionRemovalCopy(input: {
  title: string;
  statusKind: DownloadStatus['kind'];
  readyCount: number;
  readyBytes: number;
}): CollectionRemovalCopy {
  const { title, statusKind, readyCount, readyBytes } = input;
  const countText = formatSongCount(readyCount);
  const sizeText = readyBytes > 0 ? `${countText} (${formatBytesShort(readyBytes)})` : countText;
  const isWorking = statusKind === 'working';
  return {
    title: isWorking ? `Stop download and remove ${countText}?` : `Remove ${countText}?`,
    description: `This removes ${sizeText} from this iPhone. “${title}” stays in your library and plays with a connection.`,
    confirmLabel: isWorking ? 'Stop & remove' : 'Remove'
  };
}

/** Excludes tracks marked `gone` so a collection retry or update does not requeue deleted songs. */
export function filterRetryableSongs(
  songs: readonly ApiSong[],
  goneSongIds: readonly number[]
): ApiSong[] {
  if (goneSongIds.length === 0) return [...songs];
  const gone = new Set(goneSongIds);
  return songs.filter((song) => !gone.has(song.id));
}

/** Removes each unavailable (`gone`) song entry sequentially while keeping all ready songs. */
export async function clearUnavailableSongs(
  goneSongIds: readonly number[],
  removeSong: (songId: number) => Promise<void>
): Promise<void> {
  for (const id of goneSongIds) {
    await removeSong(id);
  }
}

export function formatClearUnavailableLabel(goneCount: number): string {
  return goneCount === 1
    ? 'Clear 1 unavailable song'
    : `Clear ${goneCount.toLocaleString()} unavailable songs`;
}

export interface LibraryRetryInput {
  failureSummary: LibraryFailureSummary;
  library: DownloadLibrary;
  songsById: ReadonlyMap<number, ApiSong>;
  freeBytes: () => Promise<number | null>;
  sizeOf: (songs: readonly ApiSong[]) => number;
  removeSong: (songId: number) => Promise<void>;
  retryFailed: (known: ReadonlyMap<number, ApiSong>) => Promise<void>;
  openSizeSheet: (check: {
    plan: DownloadPlan;
    freeBytes: number | null;
    goneSongIds: readonly number[];
  }) => void;
}

/** Removes any `gone` tracks first so native `retryFailed` does not requeue deleted songs. */
export async function executeLibraryRetry(input: {
  goneSongIds: readonly number[];
  songsById: ReadonlyMap<number, ApiSong>;
  removeSong: (songId: number) => Promise<void>;
  retryFailed: (known: ReadonlyMap<number, ApiSong>) => Promise<void>;
}): Promise<void> {
  await clearUnavailableSongs(input.goneSongIds, input.removeSong);
  await input.retryFailed(input.songsById);
}

/**
 * Checks device free space before retrying failed library downloads.
 * Opens `DownloadSizeSheet` when a `space` failure is present or the retry plan exceeds free space.
 */
export async function retryLibraryFailures(input: LibraryRetryInput): Promise<void> {
  const {
    failureSummary,
    library,
    songsById,
    freeBytes: fetchFreeBytes,
    sizeOf,
    removeSong,
    retryFailed,
    openSizeSheet
  } = input;

  const freeBytes = await fetchFreeBytes();
  const retryableSongs = failureSummary.retryableSongIds
    .map((id) => songsById.get(id))
    .filter((song): song is ApiSong => song !== undefined);
  const plan = planDownload(retryableSongs, library, sizeOf);
  const goneSongIds = [...failureSummary.goneSongIds];

  if (failureSummary.hasSpaceFailure || needsSizeCheck(plan.bytes, freeBytes)) {
    openSizeSheet({ plan, freeBytes, goneSongIds });
    return;
  }

  await executeLibraryRetry({ goneSongIds, songsById, removeSong, retryFailed });
}
