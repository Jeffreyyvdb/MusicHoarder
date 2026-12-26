import { render } from 'svelte/server';
import { resolve } from 'node:path';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { SleepTimerMode } from '#lib/stores/player.svelte.ts';
import { collectStaticGraph } from '#lib/testing/static-graph.ts';

const midnightCity = {
  id: 7,
  title: 'Midnight City',
  artist: 'M83',
  album: "Hurry Up, We're Dreaming",
  coverUrl: null
};

const mockState = {
  isMobile: false,
  sleepTimerAvailable: true,
  sleepTimerMode: 'off' as SleepTimerMode,
  sleepTimerRemainingSeconds: 0
};

vi.mock('$app/navigation', () => ({
  goto: vi.fn()
}));

vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/library'),
    data: {}
  }
}));

vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    get current() {
      return mockState.isMobile;
    }
  }
}));

vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: {
    setDownloadedCheck: () => {},
    currentSong: midnightCity,
    isPanelMounted: false,
    isMiniPlayerDismissed: false,
    playbackStatus: 'playing',
    currentTime: 84,
    duration: 243,
    volume: 0.72,
    isPlaying: true,
    hasNext: true,
    hasPrevious: true,
    trackStep: 0,
    shuffle: false,
    shuffleAvailable: true,
    repeat: 'off',
    repeatAvailable: true,
    speedAdjustable: true,
    playbackRate: 1.25,
    get sleepTimerAvailable() {
      return mockState.sleepTimerAvailable;
    },
    get sleepTimerMode() {
      return mockState.sleepTimerMode;
    },
    get sleepTimerRemainingSeconds() {
      return mockState.sleepTimerRemainingSeconds;
    },
    togglePlay: vi.fn(),
    playNext: vi.fn(),
    playPrevious: vi.fn(),
    toggleShuffle: vi.fn(),
    cycleRepeat: vi.fn(),
    seek: vi.fn(),
    setVolume: vi.fn(),
    toggleMute: vi.fn(),
    dismissMiniPlayer: vi.fn(),
    restoreMiniPlayer: vi.fn(),
    setSleepTimer: vi.fn(),
    adjustSleepTimer: vi.fn(),
    setSleepTimerEndOfTrack: vi.fn(),
    cancelSleepTimer: vi.fn()
  }
}));

vi.mock('#lib/stores/playback-sync.svelte.ts', () => ({
  playbackSync: {
    line: null,
    activeKind: 'desktop',
    isRemote: false,
    showsSession: false,
    hasOtherDevices: false,
    place: ''
  }
}));

vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: {
    songsById: new Map([[7, { id: 7, likedAtUtc: null }]]),
    likedAtOf: () => null,
    ratingOf: () => null,
    playStatsOf: () => ({ playCount: 0, lastPlayedAtUtc: null }),
    toggleLike: vi.fn(),
    setRating: vi.fn()
  }
}));

const { default: SongTransport } = await import('./SongTransport.svelte');
const { default: MiniPlayer } = await import('#lib/components/MiniPlayer.svelte');

describe('Inline sleep timer pills and compact indicator', () => {
  beforeEach(() => {
    mockState.isMobile = false;
    mockState.sleepTimerAvailable = true;
    mockState.sleepTimerMode = 'off';
    mockState.sleepTimerRemainingSeconds = 0;
  });

  it('hides sleep timer pills and indicators on SongTransport and MiniPlayer when idle', () => {
    const transportBody = render(SongTransport, {
      props: {
        isActive: true,
        isPlaying: true,
        fallbackDuration: 243,
        format: 'FLAC',
        media: true,
        onPlayToggle: () => {}
      }
    }).body;
    expect(transportBody).not.toContain('data-mh-sleep-timer-pill');

    mockState.isMobile = false;
    expect(render(MiniPlayer).body).not.toContain('data-mh-sleep-timer-pill');

    mockState.isMobile = true;
    expect(render(MiniPlayer).body).not.toContain('data-mh-sleep-timer-indicator');
  });

  it('renders a clickable tinted moon pill inside [data-mh-capsules] on SongTransport when active', () => {
    mockState.sleepTimerMode = 'duration';
    mockState.sleepTimerRemainingSeconds = 872;

    const { body } = render(SongTransport, {
      props: {
        isActive: true,
        isPlaying: true,
        fallbackDuration: 243,
        format: 'FLAC',
        media: true,
        onPlayToggle: () => {}
      }
    });

    const capsulesMatch = body.match(
      /<span\b[^>]*data-mh-capsules[^>]*>([\s\S]*?)<\/span>\s*<span class="min-w-0 shrink-0 text-right"/
    );
    expect(capsulesMatch).not.toBeNull();
    expect(capsulesMatch![1]).toContain('data-mh-sleep-timer-pill');
    expect(capsulesMatch![1]).toContain('14:32');
    expect(capsulesMatch![1]).toContain('aria-label="14:32, Sleep timer"');
    expect(capsulesMatch![1]).toContain('bg-primary/15 text-primary');
    expect(capsulesMatch![1]).toContain('after:-bottom-3');

    mockState.sleepTimerMode = 'end_of_track';
    mockState.sleepTimerRemainingSeconds = 0;
    const endOfTrackBody = render(SongTransport, {
      props: {
        isActive: true,
        isPlaying: true,
        fallbackDuration: 243,
        format: 'FLAC',
        media: true,
        onPlayToggle: () => {}
      }
    }).body;
    expect(endOfTrackBody).toContain('End of track');
    expect(endOfTrackBody).toContain('aria-label="End of track, Sleep timer"');
  });

  it('renders the active sleep timer pill in wide MiniPlayer and countdown indicator in compact MiniPlayer', () => {
    mockState.sleepTimerMode = 'duration';
    mockState.sleepTimerRemainingSeconds = 872;

    mockState.isMobile = false;
    const wideBody = render(MiniPlayer).body;
    expect(wideBody).toContain('data-mh-sleep-timer-pill');
    expect(wideBody).toContain('14:32');
    expect(wideBody).toContain('aria-label="14:32, Sleep timer"');
    expect(wideBody).toContain('pointer-fine:w-[138px]');

    mockState.isMobile = true;
    const compactBody = render(MiniPlayer).body;
    expect(compactBody).toContain('data-mh-sleep-timer-indicator');
    expect(compactBody).toContain('14:32');
  });

  it('hides sleep timer UI when sleepTimerAvailable is false', () => {
    mockState.sleepTimerAvailable = false;
    mockState.sleepTimerMode = 'duration';
    mockState.sleepTimerRemainingSeconds = 872;

    const transportBody = render(SongTransport, {
      props: {
        isActive: true,
        isPlaying: true,
        fallbackDuration: 243,
        onPlayToggle: () => {}
      }
    }).body;
    expect(transportBody).not.toContain('data-mh-sleep-timer-pill');

    mockState.isMobile = false;
    expect(render(MiniPlayer).body).not.toContain('data-mh-sleep-timer-pill');

    mockState.isMobile = true;
    expect(render(MiniPlayer).body).not.toContain('data-mh-sleep-timer-indicator');
  });

  it('keeps SongTransportSleepTimerMenu out of SongTransportSleepTimerPill static graph', () => {
    const pillEntry = resolve(import.meta.dirname, 'SongTransportSleepTimerPill.svelte');
    const graph = collectStaticGraph(pillEntry).files;
    expect(graph.has('src/lib/components/file-browser/SongTransportSleepTimerMenu.svelte')).toBe(
      false
    );
    expect(graph.has('src/lib/components/ui/dropdown-menu/index.ts')).toBe(false);
  });
});
