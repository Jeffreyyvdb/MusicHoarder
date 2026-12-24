import type { UnusedFile, UnusedFileDeletion } from '#lib/api-client.ts';
import { formatFileSize, formatRelativeTime } from '#lib/formatters.ts';

/** The most files one deletion takes; the API refuses more. */
export const MAX_SELECTION = 500;

/** With the name, as a video's row can hold another clip after a reload. */
export function unusedFileKey(file: Pick<UnusedFile, 'kind' | 'id' | 'fileName'>): string {
  return `${file.kind}:${file.id}:${file.fileName}`;
}

/** The last song that had the file, else the file's own name. */
export function unusedFileName(file: UnusedFile): string {
  const title = file.title?.trim();
  const artist = file.artist?.trim();
  if (title && artist) return `${title} — ${artist}`;
  return title || file.fileName;
}

export function unusedFileDetails(file: UnusedFile): string {
  return [
    file.kind === 'video' ? 'Music video' : 'Audio',
    formatFileSize(file.sizeBytes),
    `last used ${formatRelativeTime(file.lastUsedAtUtc)}`,
    file.lastOwner
  ]
    .filter(Boolean)
    .join(' · ');
}

export function fileCount(count: number): string {
  return `${count.toLocaleString()} ${count === 1 ? 'file' : 'files'}`;
}

export function deletionWarning(bytes: number): string {
  const what = bytes > 0 ? formatFileSize(bytes) : 'The selection';
  return `${what} will be deleted from this server. This can't be undone.`;
}

export function deletionSummary({
  deleted,
  deletedBytes,
  inUse,
  failed
}: UnusedFileDeletion): string {
  return [
    deletedBytes > 0
      ? `Deleted ${fileCount(deleted)}, ${formatFileSize(deletedBytes)}.`
      : `Deleted ${fileCount(deleted)}.`,
    inUse > 0 ? `Kept ${fileCount(inUse)} now in use again.` : null,
    failed > 0 ? `Couldn't delete ${fileCount(failed)}.` : null
  ]
    .filter(Boolean)
    .join(' ');
}
