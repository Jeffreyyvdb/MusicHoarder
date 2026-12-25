import type { SessionUser } from '#lib/auth/session-types.ts';

/**
 * Whether browser file/ZIP/playlist downloads should be offered to the current user.
 * Requires an active connection and the server's `MusicEnricher:EnableDownloads` flag.
 */
export function canBrowserDownload(
  user: Pick<SessionUser, 'downloadsEnabled'> | null | undefined,
  online: boolean
): boolean {
  return online && user?.downloadsEnabled === true;
}

/**
 * Starts a native browser download so audio files and streaming ZIP archives stream directly to
 * disk through the browser's download manager without buffering in JavaScript memory.
 */
export function triggerBrowserDownload(url: string): void {
  if (typeof document === 'undefined') return;
  const link = document.createElement('a');
  link.href = url;
  link.download = '';
  link.rel = 'noopener';
  link.style.display = 'none';
  document.body.appendChild(link);
  link.click();
  link.remove();
}
