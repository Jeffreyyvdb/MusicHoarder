import { describe, expect, it, vi } from 'vitest';
import { canBrowserDownload, triggerBrowserDownload } from './browser-download.ts';
import {
  getAlbumDownloadUrl,
  getPlaylistDownloadUrl,
  getPlaylistExportUrl,
  getSongDownloadUrl
} from './media-urls.ts';

describe('browser download URLs', () => {
  it('builds song download URLs with optional format and bitrate', () => {
    expect(getSongDownloadUrl(42)).toBe('/api/mh/songs/42/download');
    expect(getSongDownloadUrl(42, { format: 'mp3' })).toBe('/api/mh/songs/42/download?format=mp3');
    expect(getSongDownloadUrl(42, { format: 'opus', bitrate: 192 })).toBe(
      '/api/mh/songs/42/download?format=opus&bitrate=192'
    );
  });

  it('builds album ZIP and playlist ZIP/M3U8/CSV export URLs', () => {
    expect(getAlbumDownloadUrl('radiohead::in rainbows')).toBe(
      '/api/mh/api/albums/download?key=radiohead%3A%3Ain%20rainbows'
    );
    expect(getPlaylistDownloadUrl(17)).toBe('/api/mh/api/playlists/17/download');
    expect(getPlaylistExportUrl(17, 'm3u8')).toBe('/api/mh/api/playlists/17/export?format=m3u8');
    expect(getPlaylistExportUrl(17, 'csv')).toBe('/api/mh/api/playlists/17/export?format=csv');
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

    try {
      triggerBrowserDownload('/api/mh/songs/7/download');
      expect(createElement).toHaveBeenCalledExactlyOnceWith('a');
      expect(anchor.href).toBe('/api/mh/songs/7/download');
      expect(anchor.rel).toBe('noopener');
      expect(appendChild).toHaveBeenCalledExactlyOnceWith(anchor);
      expect(click).toHaveBeenCalledOnce();
      expect(remove).toHaveBeenCalledOnce();
    } finally {
      vi.unstubAllGlobals();
    }
  });
});
