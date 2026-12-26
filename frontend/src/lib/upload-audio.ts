import { ApiError } from '#lib/api/core.ts';
import { API_PREFIX } from '#lib/library-requests.ts';

/**
 * Supported audio file extensions — mirrors `IndexService.SupportedExtensions` in
 * `MusicHoarder.Api/Scanner/IndexService.cs`.
 */
export const SUPPORTED_AUDIO_EXTENSIONS = [
  '.mp3',
  '.flac',
  '.wav',
  '.m4a',
  '.ogg',
  '.wma',
  '.aac',
  '.opus',
  '.aiff'
] as const;

const SUPPORTED_EXTENSION_SET: ReadonlySet<string> = new Set(SUPPORTED_AUDIO_EXTENSIONS);

/** Value for `<input type="file" accept=...>`. */
export const AUDIO_ACCEPT_ATTR = [...SUPPORTED_AUDIO_EXTENSIONS, 'audio/*'].join(',');

export interface UploadAudioResult {
  fileName: string;
  storedFileName: string;
  sizeBytes: number;
  scanTriggered: boolean;
  scanJobId: string | null;
}

export interface UploadAudioOptions {
  onProgress?: (fraction: number, loaded: number, total: number) => void;
  signal?: AbortSignal;
}

/** Returns the normalized lowercase extension (including the dot), or empty string if none. */
export function audioFileExtension(fileName: string): string {
  const normalized = fileName.replaceAll('\\', '/');
  const base = normalized.slice(normalized.lastIndexOf('/') + 1);
  const dot = base.lastIndexOf('.');
  if (dot <= 0 || dot === base.length - 1) return '';
  return base.slice(dot).toLowerCase();
}

/** True when `fileName` has one of the nine audio extensions supported by the scanner. */
export function isSupportedAudioFile(fileName: string): boolean {
  return SUPPORTED_EXTENSION_SET.has(audioFileExtension(fileName));
}

/** Human-readable byte size (e.g. `38.4 MB`, `512 KB`). */
export function formatUploadBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes < 0) return '0 B';
  if (bytes < 1024) return `${Math.round(bytes)} B`;
  const kb = bytes / 1024;
  if (kb < 1024) return `${kb >= 100 ? Math.round(kb) : kb.toFixed(1)} KB`;
  const mb = kb / 1024;
  if (mb < 1024) return `${mb.toFixed(1)} MB`;
  const gb = mb / 1024;
  return `${gb.toFixed(2)} GB`;
}

/** Parses an error response body from `/api/import/upload` into an `ApiError`. */
export function parseUploadError(status: number, responseText: string): ApiError {
  let message: string | null = null;
  let code: string | null = null;
  if (responseText) {
    try {
      const parsed = JSON.parse(responseText) as {
        message?: string;
        detail?: string;
        error?: string;
        errorCode?: string;
      };
      message = parsed.message ?? parsed.detail ?? null;
      code = parsed.error ?? parsed.errorCode ?? null;
    } catch {
      // Non-JSON error body (e.g. reverse proxy 413 HTML page).
    }
  }

  if (!message) {
    if (status === 413) message = 'File exceeds the maximum upload size.';
    else if (status === 415 || status === 422) message = 'Unsupported format';
    else if (status === 401) message = 'Sign in to upload audio files.';
    else if (status === 403) message = 'You do not have permission to upload audio files.';
    else message = `Upload failed (HTTP ${status}).`;
  }

  return new ApiError(message, code, status, { path: '/api/import/upload' });
}

/**
 * Streams a single audio file to `POST /api/import/upload` using `XMLHttpRequest` so the UI
 * receives live upload progress events.
 */
export function uploadAudioFile(
  file: File,
  options: UploadAudioOptions = {}
): Promise<UploadAudioResult> {
  return new Promise<UploadAudioResult>((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    const form = new FormData();
    form.append('file', file, file.name);

    const onAbort = () => {
      xhr.abort();
      reject(new DOMException('Upload cancelled', 'AbortError'));
    };

    if (options.signal) {
      if (options.signal.aborted) {
        reject(new DOMException('Upload cancelled', 'AbortError'));
        return;
      }
      options.signal.addEventListener('abort', onAbort, { once: true });
    }

    const cleanup = () => {
      options.signal?.removeEventListener('abort', onAbort);
    };

    xhr.upload.addEventListener('progress', (event) => {
      if (!event.lengthComputable || event.total <= 0) return;
      const fraction = Math.max(0, Math.min(1, event.loaded / event.total));
      options.onProgress?.(fraction, event.loaded, event.total);
    });

    xhr.addEventListener('load', () => {
      cleanup();
      if (xhr.status >= 200 && xhr.status < 300) {
        try {
          const parsed = JSON.parse(xhr.responseText) as UploadAudioResult;
          resolve(parsed);
        } catch {
          reject(new ApiError('Unexpected response from server.', null, xhr.status));
        }
        return;
      }
      reject(parseUploadError(xhr.status, xhr.responseText));
    });

    xhr.addEventListener('error', () => {
      cleanup();
      reject(new ApiError('Network error while uploading.', 'network_error', 0));
    });

    xhr.addEventListener('abort', () => {
      cleanup();
      reject(new DOMException('Upload cancelled', 'AbortError'));
    });

    xhr.open('POST', `${API_PREFIX}/api/import/upload`);
    xhr.withCredentials = true;
    xhr.send(form);
  });
}
