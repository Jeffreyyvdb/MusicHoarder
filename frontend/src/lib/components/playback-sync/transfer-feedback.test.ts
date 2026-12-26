import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';

const state = vi.hoisted(() => ({
  mobile: false,
  playbackSync: {
    enabled: true,
    mode: 'local' as 'local' | 'remote' | 'remembered',
    showsSession: false,
    line: null as string | null,
    place: null as string | null,
    isRemote: false,
    activeKind: 'unknown' as 'phone' | 'tablet' | 'computer' | 'unknown',
    transferringTo: null as string | null,
    transferringLine: null as string | null,
    transferringPlace: null as string | null,
    transferringKind: 'unknown' as 'phone' | 'tablet' | 'computer' | 'unknown',
    hasOtherDevices: true,
    entries: [] as {
      deviceId: string;
      label: string;
      detail: string | null;
      kind: 'phone' | 'tablet' | 'computer' | 'unknown';
      isThis: boolean;
      current: boolean;
      status: 'playing' | 'paused' | 'transferring' | null;
    }[],
    choose: vi.fn()
  }
}));

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/state', () => ({ page: { data: { user: null } } }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    get current() {
      return state.mobile;
    }
  }
}));
vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: {
    currentSong: {
      id: 42,
      title: 'Midnight City',
      artist: 'M83',
      album: "Hurry Up, We're Dreaming",
      coverUrl: null
    },
    isPanelMounted: false,
    isMiniPlayerDismissed: false,
    duration: 243,
    currentTime: 84,
    playbackStatus: 'playing',
    isPlaying: true,
    hasNext: true,
    hasPrevious: true,
    trackStep: 0,
    volume: 1,
    togglePlay: vi.fn(),
    playNext: vi.fn(),
    playPrevious: vi.fn(),
    dismissMiniPlayer: vi.fn(),
    seek: vi.fn(),
    setVolume: vi.fn(),
    toggleMute: vi.fn()
  }
}));
vi.mock('#lib/stores/playback-sync.svelte.ts', () => ({
  playbackSync: state.playbackSync
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: {
    songsById: new Map(),
    likedAtOf: () => null,
    toggleLike: vi.fn()
  }
}));
vi.mock('#lib/components/file-browser/Cover.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/playback-sync/DevicePicker.svelte', async () => {
  const { default: PassThrough } = await import('./DevicePickerPassThrough.test.svelte');
  return { default: PassThrough };
});

const { default: MiniPlayer } = await import('#lib/components/MiniPlayer.svelte');

describe('MiniPlayer pending transfer feedback', () => {
  beforeEach(() => {
    state.mobile = false;
    state.playbackSync.mode = 'local';
    state.playbackSync.showsSession = false;
    state.playbackSync.line = null;
    state.playbackSync.place = null;
    state.playbackSync.isRemote = false;
    state.playbackSync.activeKind = 'unknown';
    state.playbackSync.transferringTo = null;
    state.playbackSync.transferringLine = null;
    state.playbackSync.transferringPlace = null;
    state.playbackSync.transferringKind = 'unknown';
    state.playbackSync.hasOtherDevices = true;
  });

  it('shows spinning switching indicator on desktop when transferring away from local playback', () => {
    state.playbackSync.transferringTo = 'phone-1';
    state.playbackSync.transferringLine = 'Switching to Safari on iPhone…';
    state.playbackSync.transferringPlace = 'iPhone';
    state.playbackSync.transferringKind = 'phone';

    const { body } = render(MiniPlayer);

    expect(body).toContain('pointer-fine:w-[138px]');
    expect(body).toContain('aria-label="Switching to Safari on iPhone…. Choose a device"');
    expect(body).toContain('aria-busy="true"');
    expect(body).not.toMatch(
      /<button[^>]*aria-label="Switching to Safari on iPhone…[^"]*aria-live=/
    );
    expect(body).toContain('animate-spin motion-reduce:animate-none');
    expect(body).toContain('>iPhone<');
  });

  it('shows switching line and spinner on mobile even when playbackSync.line is null', () => {
    state.mobile = true;
    state.playbackSync.transferringTo = 'phone-1';
    state.playbackSync.transferringLine = 'Switching to Safari on iPhone…';
    state.playbackSync.transferringPlace = 'iPhone';
    state.playbackSync.transferringKind = 'phone';

    const { body } = render(MiniPlayer);

    expect(body).toContain('aria-label="Switching to Safari on iPhone…. Choose a device"');
    expect(body).toContain('aria-busy="true"');
    expect(body).not.toMatch(
      /<button[^>]*aria-label="Switching to Safari on iPhone…[^"]*aria-live=/
    );
    expect(body).toContain('animate-spin motion-reduce:animate-none');
    expect(body).toContain('Switching to Safari on iPhone…');
  });
});
