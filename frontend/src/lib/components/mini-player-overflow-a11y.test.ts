import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    current = true;
  }
}));
vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: {
    currentSong: {
      id: 42,
      title: 'Good News',
      artist: 'Mac Miller',
      album: 'Circles',
      coverUrl: null
    },
    isPanelMounted: false,
    isMiniPlayerDismissed: false,
    duration: 342,
    currentTime: 60,
    playbackStatus: 'playing',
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
  playbackSync: {
    line: null,
    activeKind: 'web',
    isRemote: false,
    place: '',
    hasOtherDevices: false,
    showsSession: false
  }
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: {
    songsById: new Map(),
    likedAtOf: () => null,
    toggleLike: vi.fn()
  }
}));
vi.mock('#lib/components/file-browser/Cover.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/playback-sync/DevicePicker.svelte', () => ({ default: () => {} }));

const { default: MiniPlayer } = await import('./MiniPlayer.svelte');

describe('MiniPlayer mobile overflow menu button accessibility', () => {
  it('renders a focusable More actions button beside transport controls on the compact capsule', () => {
    const rendered = render(MiniPlayer);

    const match = rendered.body.match(/<button[^>]*aria-label="More actions"[^>]*>/);
    expect(match).not.toBeNull();
    expect(match?.[0]).toContain('type="button"');
    expect(match?.[0]).toContain('aria-haspopup="menu"');
    expect(match?.[0]).toContain('aria-expanded="false"');
    expect(match?.[0]).toContain('size-9');
    expect(match?.[0]).not.toContain('pointer-coarse:hidden');

    // Verify Next track precedes More actions in DOM / Tab order.
    const nextIdx = rendered.body.indexOf('aria-label="Next track"');
    const moreIdx = rendered.body.indexOf('aria-label="More actions"');
    expect(nextIdx).toBeGreaterThan(-1);
    expect(moreIdx).toBeGreaterThan(nextIdx);
  });
});
