import { throwIfFailed } from '#lib/api/core.ts';
import { API_PREFIX } from '#lib/library-requests.ts';
import { isNativeShell } from '#lib/native/shell.ts';

const EXPORT_PATH = '/api/auth/export';

/** The app's web view saves no files itself, so there the file goes through the system's share sheet. */
export type DataExport = { kind: 'saved' } | { kind: 'ready'; share: () => Promise<void> };

/**
 * Starts the export of the signed-in account's data. A browser saves the file as it arrives. In the
 * app it is fetched first, and `share` must then be called from a tap of its own: opening the share
 * sheet needs a live one, and a large export outlasts the tap that started it.
 */
export async function exportMyData(): Promise<DataExport> {
  if (!isNativeShell()) {
    const link = document.createElement('a');
    link.href = `${API_PREFIX}${EXPORT_PATH}`;
    link.download = '';
    link.click();
    return { kind: 'saved' };
  }

  const response = await fetch(`${API_PREFIX}${EXPORT_PATH}`, { cache: 'no-store' });
  await throwIfFailed(EXPORT_PATH, response);
  const day = new Date().toISOString().slice(0, 10);
  const file = new File([await response.blob()], `musichoarder-${day}.json`, {
    type: 'application/json'
  });
  if (typeof navigator.share !== 'function' || navigator.canShare?.({ files: [file] }) !== true) {
    throw new Error('This app can’t save the file. Open MusicHoarder in a browser to export it.');
  }
  return {
    kind: 'ready',
    share: async () => {
      try {
        await navigator.share({ files: [file] });
      } catch (err) {
        // Closing the sheet without picking anything is not a failure.
        if (!(err instanceof DOMException && err.name === 'AbortError')) throw err;
      }
    }
  };
}
