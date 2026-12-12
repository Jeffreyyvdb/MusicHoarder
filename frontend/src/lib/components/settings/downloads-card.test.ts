import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { DownloadLibrary } from '#lib/native/downloads.ts';

let mockLibrary: DownloadLibrary = {
  songs: new Map(),
  collections: [],
  bytes: 0,
  waitsForWifi: false
};

let canRetryFailed = true;

vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    get available() {
      return true;
    },
    get library() {
      return mockLibrary;
    },
    get canRetryFailed() {
      return canRetryFailed;
    },
    retryFailed: vi.fn(),
    removeAll: vi.fn()
  }
}));

import DownloadsCard from '#lib/components/settings/DownloadsCard.svelte';

beforeEach(() => {
  canRetryFailed = true;
  mockLibrary = { songs: new Map(), collections: [], bytes: 0, waitsForWifi: false };
});

describe('DownloadsCard', () => {
  it('shows failure summary and interactive Retry failed downloads row when failed > 0', () => {
    mockLibrary = {
      songs: new Map([
        [1, { state: 'ready', failure: null }],
        [2, { state: 'failed', failure: 'auth' }],
        [3, { state: 'failed', failure: 'auth' }]
      ]),
      collections: [{ id: 'album:1', title: 'In Rainbows', songIds: [1, 2, 3] }],
      bytes: 42_000_000,
      waitsForWifi: false
    };

    const { body } = render(DownloadsCard);
    expect(body).toContain('2 songs could not be downloaded');
    expect(body).toContain('Session expired — sign in again');
    expect(body).toContain('Retry failed downloads');
    expect(body).toContain('<button');
  });

  it('omits Retry failed downloads row when no songs have failed', () => {
    mockLibrary = {
      songs: new Map([[1, { state: 'ready', failure: null }]]),
      collections: [{ id: 'album:1', title: 'In Rainbows', songIds: [1] }],
      bytes: 42_000_000,
      waitsForWifi: false
    };

    const { body } = render(DownloadsCard);
    expect(body).toContain('1 song');
    expect(body).not.toContain('Retry failed downloads');
  });

  it('offers no retry on an app build whose plugin cannot do it', () => {
    canRetryFailed = false;
    mockLibrary = {
      songs: new Map([[2, { state: 'failed', failure: 'space' }]]),
      collections: [],
      bytes: 0,
      waitsForWifi: false
    };

    const { body } = render(DownloadsCard);
    expect(body).toContain('could not be downloaded');
    expect(body).not.toContain('Retry failed downloads');
  });
});
