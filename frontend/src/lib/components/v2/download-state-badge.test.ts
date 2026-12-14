import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { DownloadLibrary, DownloadState } from '#lib/native/downloads.ts';

const mockState = {
  available: true,
  state: 'ready' as DownloadState | null,
  waitsForWifi: false
};

vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    get available() {
      return mockState.available;
    },
    get library(): DownloadLibrary {
      return {
        songs: new Map(),
        collections: [],
        bytes: 0,
        waitsForWifi: mockState.waitsForWifi
      };
    },
    get downloadedCollectionIds(): ReadonlySet<string> {
      return new Set();
    },
    get downloadedSongIds(): ReadonlySet<number> {
      return new Set();
    },
    get readyPickedSongIds(): readonly number[] {
      return [];
    },
    get hasReady(): boolean {
      return mockState.state === 'ready';
    },
    get waitsForWifi(): boolean {
      return mockState.waitsForWifi;
    },
    stateOf: () => mockState.state
  }
}));

import DownloadStateBadge from '#lib/components/v2/DownloadStateBadge.svelte';

describe('DownloadStateBadge', () => {
  beforeEach(() => {
    mockState.available = true;
    mockState.state = 'ready';
    mockState.waitsForWifi = false;
  });

  it('renders nothing when downloads are unavailable', () => {
    mockState.available = false;
    const { body } = render(DownloadStateBadge, { props: { songId: 1 } });
    expect(body).not.toContain('aria-label');
  });

  it('renders nothing when the song is not downloaded', () => {
    mockState.state = null;
    const { body } = render(DownloadStateBadge, { props: { songId: 1 } });
    expect(body).not.toContain('aria-label');
  });

  it('renders an accessible label for ready, waiting, Wi-Fi waiting, and failed states', () => {
    expect(render(DownloadStateBadge, { props: { songId: 1 } }).body).toContain(
      'aria-label="Downloaded"'
    );

    mockState.state = 'waiting';
    expect(render(DownloadStateBadge, { props: { songId: 1 } }).body).toContain(
      'aria-label="Downloading"'
    );

    mockState.waitsForWifi = true;
    expect(render(DownloadStateBadge, { props: { songId: 1 } }).body).toContain(
      'aria-label="Waiting for Wi-Fi to download"'
    );

    mockState.state = 'failed';
    expect(render(DownloadStateBadge, { props: { songId: 1 } }).body).toContain(
      'aria-label="Download failed"'
    );
  });
});
