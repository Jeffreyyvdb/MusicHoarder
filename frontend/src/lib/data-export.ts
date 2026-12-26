import { throwIfFailed } from '#lib/api/core.ts';
import { API_PREFIX } from '#lib/library-requests.ts';
import { isNativeShell } from '#lib/native/shell.ts';

const EXPORT_PATH = '/api/auth/export';

/** Outcome of invoking the system share sheet for a prepared export file. */
export type DataExportShareOutcome = 'shared' | 'cancelled';

/** The app's web view saves no files itself, so there the file goes through the system's share sheet. */
export type DataExport =
  | { kind: 'saved'; filename: string }
  | { kind: 'ready'; filename: string; share: () => Promise<DataExportShareOutcome> };

function defaultExportFilename(now = new Date()): string {
  return `musichoarder-${now.toISOString().slice(0, 10)}.json`;
}

/** Extracts a safe filename from a Content-Disposition header, if present. */
export function parseContentDispositionFilename(header: string | null): string | null {
  if (!header) return null;

  let raw: string | null = null;
  const extendedMatch = /filename\*\s*=\s*utf-8''([^;\r\n]+)/i.exec(header);
  if (extendedMatch?.[1]) {
    const encoded = extendedMatch[1].trim().replace(/^["']|["']$/g, '');
    try {
      raw = decodeURIComponent(encoded);
    } catch {
      raw = encoded;
    }
  } else {
    const basicMatch = /filename\s*=\s*(?:"([^"]+)"|'([^']+)'|([^;\s]+))/i.exec(header);
    raw = basicMatch?.[1] ?? basicMatch?.[2] ?? basicMatch?.[3] ?? null;
  }

  const cleaned = raw?.split(/[\\/]/).pop()?.trim();
  return cleaned ? cleaned : null;
}

/**
 * Starts the export of the signed-in account's data. On the web it fetches the JSON payload first
 * so HTTP errors surface cleanly, then triggers a browser download via a temporary object URL. In
 * the app it is fetched first, and `share` must then be called from a tap of its own: opening the
 * share sheet needs a live one, and a large export outlasts the tap that started it.
 */
export async function exportMyData(): Promise<DataExport> {
  const response = await fetch(`${API_PREFIX}${EXPORT_PATH}`, { cache: 'no-store' });
  await throwIfFailed(EXPORT_PATH, response);

  const filename =
    parseContentDispositionFilename(response.headers.get('content-disposition')) ??
    defaultExportFilename();
  const blob = await response.blob();

  if (!isNativeShell()) {
    const url = URL.createObjectURL(blob);
    try {
      const link = document.createElement('a');
      link.href = url;
      link.download = filename;
      link.click();
    } finally {
      URL.revokeObjectURL(url);
    }
    return { kind: 'saved', filename };
  }

  const file = new File([blob], filename, { type: 'application/json' });
  if (typeof navigator.share !== 'function' || navigator.canShare?.({ files: [file] }) !== true) {
    throw new Error('This app can’t save the file. Open MusicHoarder in a browser to export it.');
  }
  return {
    kind: 'ready',
    filename,
    share: async (): Promise<DataExportShareOutcome> => {
      try {
        await navigator.share({ files: [file] });
        return 'shared';
      } catch (err) {
        // Closing the sheet without picking anything is not a failure.
        if (err instanceof DOMException && err.name === 'AbortError') return 'cancelled';
        throw err;
      }
    }
  };
}
