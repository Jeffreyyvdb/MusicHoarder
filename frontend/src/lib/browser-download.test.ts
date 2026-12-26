import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const { toastLoadingMock, toastSuccessMock, toastErrorMock } = vi.hoisted(() => ({
  toastLoadingMock: vi.fn(() => 'toast-1'),
  toastSuccessMock: vi.fn(),
  toastErrorMock: vi.fn()
}));

vi.mock('svelte-sonner', () => ({
  toast: {
    loading: toastLoadingMock,
    success: toastSuccessMock,
    error: toastErrorMock
  }
}));

import {
  appendPreflightParam,
  canBrowserDownload,
  downloadWithPreflight,
  triggerBrowserDownload
} from './browser-download.ts';
import {
  getAlbumDownloadUrl,
  getPlaylistDownloadUrl,
  getPlaylistExportUrl,
  getSongDownloadUrl
} from './media-urls.ts';

function stubDownloadAnchor() {
  const click = vi.fn();
  const remove = vi.fn();
  const anchor = {
    href: '',
    download: '',
    rel: '',
    style: { display: '' },
    click,
    remove
  };
  const appendChild = vi.fn();
  const createElement = vi.fn(() => anchor);
  vi.stubGlobal('document', {
    createElement,
    body: { appendChild }
  });
  return { anchor, click, remove, appendChild, createElement };
}

beforeEach(() => {
  toastLoadingMock.mockClear();
  toastSuccessMock.mockClear();
  toastErrorMock.mockClear();
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('browser download URLs', () => {
  it('builds song download URLs', () => {
    expect(getSongDownloadUrl(42)).toBe('/api/mh/songs/42/download');
  });

  it('builds album ZIP and playlist ZIP/M3U8/CSV export URLs', () => {
    expect(getAlbumDownloadUrl('radiohead::in rainbows')).toBe(
      '/api/mh/api/albums/download?key=radiohead%3A%3Ain%20rainbows'
    );
    expect(getPlaylistDownloadUrl(17)).toBe('/api/mh/api/playlists/17/download');
    expect(getPlaylistExportUrl(17, 'm3u8')).toBe('/api/mh/api/playlists/17/export?format=m3u8');
    expect(getPlaylistExportUrl(17, 'csv')).toBe('/api/mh/api/playlists/17/export?format=csv');
  });

  it('appends preflight=true cleanly to URLs with or without query strings', () => {
    expect(appendPreflightParam('/api/mh/api/playlists/17/download')).toBe(
      '/api/mh/api/playlists/17/download?preflight=true'
    );
    expect(appendPreflightParam('/api/mh/api/albums/download?key=abc')).toBe(
      '/api/mh/api/albums/download?key=abc&preflight=true'
    );
  });
});

describe('canBrowserDownload', () => {
  it('requires both online state and downloadsEnabled === true', () => {
    expect(canBrowserDownload({ downloadsEnabled: true }, true)).toBe(true);
    expect(canBrowserDownload({ downloadsEnabled: true }, false)).toBe(false);
    expect(canBrowserDownload({ downloadsEnabled: false }, true)).toBe(false);
    expect(canBrowserDownload({}, true)).toBe(false);
    expect(canBrowserDownload(null, true)).toBe(false);
  });
});

describe('triggerBrowserDownload', () => {
  it('creates an anchor, clicks it, and removes it', () => {
    const { anchor, click, remove, appendChild, createElement } = stubDownloadAnchor();

    triggerBrowserDownload('/api/mh/songs/7/download');
    expect(createElement).toHaveBeenCalledExactlyOnceWith('a');
    expect(anchor.href).toBe('/api/mh/songs/7/download');
    expect(anchor.rel).toBe('noopener');
    expect(appendChild).toHaveBeenCalledExactlyOnceWith(anchor);
    expect(click).toHaveBeenCalledOnce();
    expect(remove).toHaveBeenCalledOnce();
  });
});

describe('downloadWithPreflight', () => {
  it('checks pre-flight metadata, shows loading and success toasts, and triggers native anchor download', async () => {
    const { anchor, click } = stubDownloadAnchor();
    const fetchMock = vi.fn(
      async () =>
        new Response(
          JSON.stringify({
            fileName: 'Radiohead - In Rainbows.zip',
            trackCount: 10,
            byteSize: 420 * 1024 * 1024
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } }
        )
    );
    vi.stubGlobal('fetch', fetchMock);

    const result = await downloadWithPreflight('/api/mh/api/albums/download?key=abc', {
      kind: 'album-zip',
      label: 'In Rainbows'
    });

    expect(result).toEqual({
      ok: true,
      metadata: {
        fileName: 'Radiohead - In Rainbows.zip',
        trackCount: 10,
        byteSize: 420 * 1024 * 1024
      }
    });
    expect(fetchMock).toHaveBeenCalledWith(
      '/api/mh/api/albums/download?key=abc&preflight=true',
      expect.objectContaining({ credentials: 'same-origin', cache: 'no-store' })
    );
    expect(toastLoadingMock).toHaveBeenCalledWith('Checking ZIP limits…', {
      description: 'In Rainbows'
    });
    expect(toastSuccessMock).toHaveBeenCalledWith('Download started', {
      id: 'toast-1',
      description: '10 tracks · 420.0 MB'
    });
    expect(anchor.href).toBe('/api/mh/api/albums/download?key=abc');
    expect(click).toHaveBeenCalledOnce();
  });

  it('surfaces 413 track limit errors with exact server limits and optional fallback action without triggering download', async () => {
    const { click } = stubDownloadAnchor();
    vi.stubGlobal(
      'fetch',
      vi.fn(
        async () =>
          new Response(
            JSON.stringify({
              error: 'zip_track_limit_exceeded',
              message: 'ZIP download exceeds the maximum of 250 tracks (340 requested).',
              maxTracks: 250,
              trackCount: 340
            }),
            { status: 413, headers: { 'Content-Type': 'application/json' } }
          )
      )
    );
    const fallbackClick = vi.fn();

    const result = await downloadWithPreflight('/api/mh/api/playlists/9/download', {
      kind: 'playlist-zip',
      label: 'Late Night FLAC Archive',
      fallbackAction: { label: 'Export M3U8', onClick: fallbackClick }
    });

    expect(result).toEqual({
      ok: false,
      status: 413,
      errorCode: 'zip_track_limit_exceeded'
    });
    expect(click).not.toHaveBeenCalled();
    expect(toastErrorMock).toHaveBeenCalledWith(
      "Couldn't download ZIP",
      expect.objectContaining({
        id: 'toast-1',
        description:
          'This playlist has 340 tracks, which exceeds the 250-track ZIP limit. Export an M3U8 playlist or split into smaller playlists.',
        action: { label: 'Export M3U8', onClick: fallbackClick }
      })
    );
  });

  it('surfaces 413 size limit errors with formatted byte limits', async () => {
    const { click } = stubDownloadAnchor();
    vi.stubGlobal(
      'fetch',
      vi.fn(
        async () =>
          new Response(
            JSON.stringify({
              error: 'zip_size_limit_exceeded',
              message: 'ZIP download exceeds the maximum size of 2048 MB (2560 MB requested).',
              maxBytes: 2 * 1024 * 1024 * 1024,
              totalBytes: 2.5 * 1024 * 1024 * 1024
            }),
            { status: 413, headers: { 'Content-Type': 'application/json' } }
          )
      )
    );

    const result = await downloadWithPreflight('/api/mh/api/albums/download?key=big', {
      kind: 'album-zip'
    });

    expect(result).toEqual({
      ok: false,
      status: 413,
      errorCode: 'zip_size_limit_exceeded'
    });
    expect(click).not.toHaveBeenCalled();
    expect(toastErrorMock).toHaveBeenCalledWith(
      "Couldn't download ZIP",
      expect.objectContaining({
        id: 'toast-1',
        description:
          'This album is 2.50 GB, which exceeds the 2.00 GB ZIP limit. Download individual tracks instead.'
      })
    );
  });

  it('surfaces 503 concurrency errors with a working Retry button', async () => {
    const { click } = stubDownloadAnchor();
    vi.stubGlobal(
      'fetch',
      vi.fn(
        async () =>
          new Response(
            JSON.stringify({
              detail: 'Too many ZIP downloads are currently in progress. Please try again shortly.'
            }),
            {
              status: 503,
              headers: { 'Content-Type': 'application/problem+json', 'Retry-After': '5' }
            }
          )
      )
    );
    const onRetry = vi.fn();

    const result = await downloadWithPreflight('/api/mh/api/playlists/9/download', {
      kind: 'playlist-zip',
      onRetry
    });

    expect(result).toEqual({
      ok: false,
      status: 503,
      errorCode: 'server_busy',
      retryAfterSeconds: 5
    });
    expect(click).not.toHaveBeenCalled();
    expect(toastErrorMock).toHaveBeenCalledWith(
      'Download server busy',
      expect.objectContaining({
        id: 'toast-1',
        description: 'Too many ZIP downloads are currently in progress. Try again in 5s.',
        action: expect.objectContaining({ label: 'Retry' })
      })
    );

    const callOptions = toastErrorMock.mock.calls[0]?.[1] as {
      action?: { onClick: () => void };
    };
    callOptions.action?.onClick();
    expect(onRetry).toHaveBeenCalledOnce();
  });

  it('surfaces 403 and 404 responses with clear error messages', async () => {
    stubDownloadAnchor();
    vi.stubGlobal(
      'fetch',
      vi
        .fn()
        .mockResolvedValueOnce(
          new Response(
            JSON.stringify({
              error: 'downloads_disabled',
              message: 'Browser downloads are disabled on this server.'
            }),
            { status: 403, headers: { 'Content-Type': 'application/json' } }
          )
        )
        .mockResolvedValueOnce(
          new Response(
            JSON.stringify({
              message: 'No downloadable audio files found for this playlist.'
            }),
            { status: 404, headers: { 'Content-Type': 'application/json' } }
          )
        )
    );

    const forbidden = await downloadWithPreflight('/api/mh/songs/7/download', { kind: 'song' });
    expect(forbidden).toEqual({ ok: false, status: 403, errorCode: 'downloads_disabled' });
    expect(toastErrorMock).toHaveBeenLastCalledWith('Downloads disabled', {
      id: 'toast-1',
      description: 'Browser downloads are disabled on this server.'
    });

    const missing = await downloadWithPreflight('/api/mh/api/playlists/9/download', {
      kind: 'playlist-zip'
    });
    expect(missing).toEqual({ ok: false, status: 404, errorCode: 'not_found' });
    expect(toastErrorMock).toHaveBeenLastCalledWith('Files unavailable', {
      id: 'toast-1',
      description: 'No downloadable audio files found for this playlist.'
    });
  });

  it('surfaces network failures with a Retry action', async () => {
    stubDownloadAnchor();
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => {
        throw new TypeError('Failed to fetch');
      })
    );
    const onRetry = vi.fn();

    const result = await downloadWithPreflight('/api/mh/songs/7/download', {
      kind: 'song',
      onRetry
    });

    expect(result).toEqual({ ok: false, status: null, errorCode: 'network_error' });
    expect(toastErrorMock).toHaveBeenCalledWith(
      'Download failed',
      expect.objectContaining({
        id: 'toast-1',
        action: expect.objectContaining({ label: 'Retry' })
      })
    );
  });
});
