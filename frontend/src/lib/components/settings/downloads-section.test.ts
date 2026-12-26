import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { DownloadPolicy } from '#lib/native/downloads.ts';

const GIB = 1024 ** 3;

const mockState = vi.hoisted(() => ({
  bytes: Math.round(4.2 * 1024 ** 3),
  policy: {
    allowCellular: true,
    storageCapBytes: 5 * 1024 ** 3
  } as DownloadPolicy,
  canSetPolicy: true,
  policySaving: false,
  picksQuality: true,
  quality: 320 as 'original' | 320 | 192 | 128,
  offlineSupported: true,
  offlineActive: false,
  autoSync: true,
  preferences: { lyrics: false, videos: false }
}));

vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    get library() {
      return { bytes: mockState.bytes };
    },
    get policy() {
      return mockState.policy;
    },
    get canSetPolicy() {
      return mockState.canSetPolicy;
    },
    get policySaving() {
      return mockState.policySaving;
    },
    get picksQuality() {
      return mockState.picksQuality;
    },
    get quality() {
      return mockState.quality;
    },
    setQuality: vi.fn(),
    setPolicy: vi.fn()
  }
}));

vi.mock('#lib/stores/offline.svelte.ts', () => ({
  offlineStore: {
    get supported() {
      return mockState.offlineSupported;
    },
    get active() {
      return mockState.offlineActive;
    },
    get preferences() {
      return mockState.preferences;
    }
  }
}));

vi.mock('#lib/stores/offline-sync.svelte.ts', () => ({
  offlineSync: {
    get autoSync() {
      return mockState.autoSync;
    },
    get switching() {
      return false;
    },
    get syncError() {
      return false;
    },
    setAutoSync: vi.fn(),
    setPreference: vi.fn(),
    switchMode: vi.fn()
  }
}));

import DownloadsSection from './DownloadsSection.svelte';

beforeEach(() => {
  mockState.bytes = Math.round(4.2 * GIB);
  mockState.policy = { allowCellular: true, storageCapBytes: 5 * GIB };
  mockState.canSetPolicy = true;
  mockState.policySaving = false;
  mockState.picksQuality = true;
  mockState.quality = 320;
  mockState.offlineSupported = true;
  mockState.offlineActive = false;
  mockState.autoSync = true;
  mockState.preferences = { lyrics: false, videos: false };
});

describe('DownloadsSection', () => {
  it('renders Sync & network toggles, Storage limit meter, 4 cap segments, and cellular footer', () => {
    const html = render(DownloadsSection).body;

    expect(html).toContain('Sync &amp; network');
    expect(html).toContain('Auto-sync playlists');
    expect(html).toContain('Download over cellular');
    expect(html).toContain('Storage limit');
    expect(html).toContain('4 GB');
    expect(html).toContain('of 5 GB used');
    expect(html).toContain('84%');
    expect(html).toContain('role="progressbar"');
    expect(html).toContain('role="radiogroup"');
    expect(html).toContain('data-storage-cap="2 GB"');
    expect(html).toContain('data-storage-cap="5 GB"');
    expect(html).toContain('data-storage-cap="10 GB"');
    expect(html).toContain('data-storage-cap="Unlimited"');
    expect(html).toContain(
      'Oldest unplayed downloads are removed automatically when space is needed.'
    );
    expect(html).toContain(
      'Downloads can use Wi-Fi or mobile data. Videos can use a lot of space.'
    );
  });

  it('shows Wi-Fi-only footer and Unlimited readout when cellular is off and cap is null', () => {
    mockState.policy = { allowCellular: false, storageCapBytes: null };
    mockState.bytes = Math.round(1.5 * GIB);

    const html = render(DownloadsSection).body;

    expect(html).toContain('2 GB');
    expect(html).toContain('Unlimited');
    expect(html).not.toContain('of 5 GB used');
    expect(html).toContain('Everything downloads over Wi-Fi only. Videos can use a lot of space.');
  });

  it('hides native policy controls on older builds where canSetPolicy is false', () => {
    mockState.canSetPolicy = false;

    const html = render(DownloadsSection).body;

    expect(html).toContain('Sync &amp; network');
    expect(html).toContain('Auto-sync playlists');
    expect(html).not.toContain('Download over cellular');
    expect(html).not.toContain('Storage limit');
  });
});
