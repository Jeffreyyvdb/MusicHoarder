import { toast } from 'svelte-sonner';
import type { SessionUser } from '#lib/auth/session-types.ts';
import { formatCount, formatFileSize } from '#lib/formatters.ts';

export type BrowserDownloadKind = 'album-zip' | 'playlist-zip' | 'playlist-export' | 'song';

export type BrowserDownloadAction = {
  label: string;
  onClick: () => void;
};

export type BrowserDownloadOptions = {
  kind?: BrowserDownloadKind;
  /** Optional display name shown while checking the download. */
  label?: string;
  /** Optional recovery action shown on 413 limit errors (e.g., Export M3U8). */
  fallbackAction?: BrowserDownloadAction;
  /** Invoked when the user clicks Retry on a 503 or network error toast. */
  onRetry?: () => void;
};

export type BrowserDownloadMetadata = {
  fileName: string;
  trackCount: number;
  byteSize: number | null;
};

export type BrowserDownloadResult =
  | { ok: true; metadata: BrowserDownloadMetadata }
  | {
      ok: false;
      status: number | null;
      errorCode?: string;
      retryAfterSeconds?: number;
    };

type PreflightErrorPayload = {
  error?: string;
  message?: string;
  detail?: string;
  maxTracks?: number;
  trackCount?: number;
  maxBytes?: number;
  totalBytes?: number;
};

type PreflightSuccessPayload = {
  fileName?: string;
  trackCount?: number;
  byteSize?: number | null;
};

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
 * Appends `preflight=true` to a download URL while preserving any existing query string.
 */
export function appendPreflightParam(url: string): string {
  const sep = url.includes('?') ? '&' : '?';
  return `${url}${sep}preflight=true`;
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

function parseRetryAfterSeconds(header: string | null): number | undefined {
  if (!header) return undefined;
  const parsed = Number.parseInt(header.trim(), 10);
  return Number.isFinite(parsed) && parsed > 0 ? parsed : undefined;
}

function formatLimitDescription(
  kind: BrowserDownloadKind,
  payload: PreflightErrorPayload | null
): string {
  const collection = kind === 'album-zip' ? 'album' : 'playlist';
  const advice =
    kind === 'playlist-zip'
      ? 'Export an M3U8 playlist or split into smaller playlists.'
      : 'Download individual tracks instead.';

  if (
    payload?.error === 'zip_track_limit_exceeded' &&
    typeof payload.trackCount === 'number' &&
    typeof payload.maxTracks === 'number'
  ) {
    return `This ${collection} has ${payload.trackCount} tracks, which exceeds the ${payload.maxTracks}-track ZIP limit. ${advice}`;
  }

  if (
    payload?.error === 'zip_size_limit_exceeded' &&
    typeof payload.totalBytes === 'number' &&
    typeof payload.maxBytes === 'number'
  ) {
    return `This ${collection} is ${formatFileSize(payload.totalBytes)}, which exceeds the ${formatFileSize(payload.maxBytes)} ZIP limit. ${advice}`;
  }

  return payload?.message ?? 'This archive exceeds the server ZIP download limit.';
}

function formatSuccessDescription(
  kind: BrowserDownloadKind,
  metadata: BrowserDownloadMetadata
): string {
  const sizeText =
    typeof metadata.byteSize === 'number' && metadata.byteSize > 0
      ? formatFileSize(metadata.byteSize)
      : null;

  if (kind === 'album-zip' || kind === 'playlist-zip') {
    const parts = [formatCount(metadata.trackCount, 'track'), sizeText].filter(
      (part): part is string => Boolean(part)
    );
    return parts.length > 0 ? parts.join(' · ') : metadata.fileName;
  }

  return sizeText ? `${metadata.fileName} (${sizeText})` : metadata.fileName;
}

/**
 * Runs a lightweight pre-flight validation check before triggering a native browser download.
 * Surfaces loading, confirmation, and actionable error toasts while keeping approved archives
 * streaming natively to disk without JavaScript memory buffering.
 */
export async function downloadWithPreflight(
  url: string,
  options: BrowserDownloadOptions = {}
): Promise<BrowserDownloadResult> {
  const kind = options.kind ?? 'song';
  const isZip = kind === 'album-zip' || kind === 'playlist-zip';
  const toastId = toast.loading(
    isZip ? 'Checking ZIP limits…' : 'Preparing download…',
    options.label ? { description: options.label } : undefined
  );

  const retryAction: BrowserDownloadAction = {
    label: 'Retry',
    onClick: () => {
      if (options.onRetry) {
        options.onRetry();
      } else {
        void downloadWithPreflight(url, options);
      }
    }
  };

  let response: Response;
  try {
    response = await fetch(appendPreflightParam(url), {
      credentials: 'same-origin',
      cache: 'no-store',
      headers: { Accept: 'application/json' }
    });
  } catch {
    toast.error('Download failed', {
      id: toastId,
      description: 'Could not reach the server to check the download. Please try again.',
      duration: 8000,
      action: retryAction
    });
    return { ok: false, status: null, errorCode: 'network_error' };
  }

  const rawPayload: unknown = await response.json().catch(() => null);

  if (response.ok) {
    const payload = (rawPayload ?? {}) as PreflightSuccessPayload;
    const metadata: BrowserDownloadMetadata = {
      fileName:
        typeof payload.fileName === 'string' && payload.fileName.length > 0
          ? payload.fileName
          : (options.label ?? 'download'),
      trackCount: typeof payload.trackCount === 'number' ? payload.trackCount : 1,
      byteSize: typeof payload.byteSize === 'number' ? payload.byteSize : null
    };
    toast.success('Download started', {
      id: toastId,
      description: formatSuccessDescription(kind, metadata)
    });
    triggerBrowserDownload(url);
    return { ok: true, metadata };
  }

  const payload =
    rawPayload && typeof rawPayload === 'object' ? (rawPayload as PreflightErrorPayload) : null;

  if (response.status === 413) {
    toast.error("Couldn't download ZIP", {
      id: toastId,
      description: formatLimitDescription(kind, payload),
      duration: 8000,
      ...(options.fallbackAction ? { action: options.fallbackAction } : {})
    });
    return { ok: false, status: 413, errorCode: payload?.error };
  }

  if (response.status === 503) {
    const retryAfterSeconds = parseRetryAfterSeconds(response.headers.get('retry-after'));
    const baseDetail =
      payload?.detail ?? payload?.message ?? 'Too many ZIP downloads are currently in progress.';
    const description = retryAfterSeconds
      ? `${baseDetail.replace(/\s*Please try again shortly\.?$/i, '')} Try again in ${retryAfterSeconds}s.`
      : baseDetail;
    toast.error('Download server busy', {
      id: toastId,
      description,
      duration: 8000,
      action: retryAction
    });
    return {
      ok: false,
      status: 503,
      errorCode: 'server_busy',
      retryAfterSeconds
    };
  }

  if (response.status === 403) {
    toast.error('Downloads disabled', {
      id: toastId,
      description: payload?.message ?? 'Browser downloads are disabled on this server.'
    });
    return { ok: false, status: 403, errorCode: payload?.error ?? 'downloads_disabled' };
  }

  if (response.status === 404) {
    toast.error('Files unavailable', {
      id: toastId,
      description: payload?.message ?? 'No downloadable audio files were found.'
    });
    return { ok: false, status: 404, errorCode: payload?.error ?? 'not_found' };
  }

  const retryable = response.status >= 500;
  toast.error('Download failed', {
    id: toastId,
    description:
      payload?.detail ?? payload?.message ?? `Could not start download (HTTP ${response.status}).`,
    ...(retryable ? { duration: 8000, action: retryAction } : {})
  });
  return { ok: false, status: response.status, errorCode: payload?.error };
}
