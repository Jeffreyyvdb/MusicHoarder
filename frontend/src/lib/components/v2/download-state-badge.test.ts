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
    const downloading = render(DownloadStateBadge, { props: { songId: 1 } }).body;
    expect(downloading).toContain('role="img"');
    expect(downloading).toContain('aria-label="Downloading"');
    expect(downloading).toContain('text-muted-foreground');
    expect(downloading).not.toContain('text-warning-text');
    expect(downloading).not.toContain('animate-spin');

    mockState.waitsForWifi = true;
    const waitingWifi = render(DownloadStateBadge, { props: { songId: 1 } }).body;
    expect(waitingWifi).toContain('role="img"');
    expect(waitingWifi).toContain('aria-label="Waiting for Wi-Fi to download"');
    expect(waitingWifi).toContain('text-warning-text');
    expect(waitingWifi).not.toContain('text-muted-foreground');
    expect(waitingWifi).not.toContain('animate-spin');
    expect(waitingWifi).not.toBe(downloading);

    mockState.state = 'failed';
    expect(render(DownloadStateBadge, { props: { songId: 1 } }).body).toContain(
      'aria-label="Download failed"'
    );
  });

  it('applies custom class overrides to both waiting states', () => {
    mockState.state = 'waiting';
    const downloading = render(DownloadStateBadge, {
      props: { songId: 1, class: 'size-3' }
    }).body;
    expect(downloading).toContain('size-3');
    expect(downloading).not.toContain('size-3.5');

    mockState.waitsForWifi = true;
    const waitingWifi = render(DownloadStateBadge, {
      props: { songId: 1, class: 'size-3' }
    }).body;
    expect(waitingWifi).toContain('size-3');
    expect(waitingWifi).not.toContain('size-3.5');
  });
});
