import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { createRawSnippet } from 'svelte';

const state = vi.hoisted(() => ({
  mobile: false,
  hasOtherDevices: false,
  entries: [
    {
      deviceId: 'this-device',
      label: 'This device',
      detail: 'MacBook Pro',
      kind: 'computer' as const,
      isThis: true,
      current: true,
      status: 'playing' as const
    }
  ],
  castAvailable: false,
  castConnected: false,
  castConnecting: false,
  castDeviceName: null as string | null,
  castReceivers: [] as Array<{ id: string; name: string; subtitle: string; connected: boolean }>,
  airPlayAvailable: false
}));

vi.mock('#lib/hardware/hardware-mode.svelte.ts', () => ({
  mediaAppearance: () => 'dark'
}));

vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    get current() {
      return state.mobile;
    }
  }
}));

vi.mock('#lib/stores/playback-sync.svelte.ts', () => ({
  playbackSync: {
    get entries() {
      return state.entries;
    },
    get hasOtherDevices() {
      return state.hasOtherDevices;
    },
    choose: vi.fn()
  }
}));

vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: {
    get castAvailable() {
      return state.castAvailable;
    },
    get castConnected() {
      return state.castConnected;
    },
    get castConnecting() {
      return state.castConnecting;
    },
    get castDeviceName() {
      return state.castDeviceName;
    },
    get castReceivers() {
      return state.castReceivers;
    },
    get airPlayAvailable() {
      return state.airPlayAvailable;
    },
    startCasting: vi.fn(),
    stopCasting: vi.fn(),
    showAirPlayPicker: vi.fn()
  }
}));

import DevicePicker from './DevicePicker.svelte';

const trigger = createRawSnippet(() => ({
  render: () => '<button type="button">Play on</button>'
}));

describe('DevicePicker unified sections', () => {
  it('renders cleanly with only MusicHoarder devices when no Cast or AirPlay is available', () => {
    state.mobile = true;
    state.castAvailable = false;
    state.castConnected = false;
    state.airPlayAvailable = false;
    state.castReceivers = [];

    const { body } = render(DevicePicker, { props: { trigger } });
    expect(body).toContain('Play on');
  });

  it('mounts cleanly when Cast is active with a receiver name', () => {
    state.mobile = false;
    state.castAvailable = true;
    state.castConnected = true;
    state.castDeviceName = 'Living Room Speaker';
    state.castReceivers = [
      {
        id: 'cast:living room speaker',
        name: 'Living Room Speaker',
        subtitle: 'Chromecast',
        connected: true
      }
    ];

    const { body } = render(DevicePicker, { props: { trigger } });
    expect(body).toContain('Play on');
  });
});
