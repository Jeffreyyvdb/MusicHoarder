import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { LazyOverlayErrorInfo } from '#lib/components/lazy-overlay-controller.ts';
import type { PlaybackStatus } from '#lib/playback-status.ts';

const emptyChildren = createRawSnippet(() => ({
  render: () => ''
}));

type CapturedOverlay = {
  active: boolean;
  keepMounted?: boolean;
  load: () => Promise<unknown>;
  fallback?: (renderer: unknown) => void;
  error?: (renderer: unknown, retry: () => void, info: LazyOverlayErrorInfo) => void;
};

let mobileFlag = false;
let currentSong: { id: number; title: string; artist: string } | null = null;
let playbackStatus: PlaybackStatus = 'paused';
let isPanelMounted = false;
let sidebarMode: 'fallback' | 'error' = 'fallback';
let miniPlayerMode: 'fallback' | 'error' = 'fallback';
let simulatedErrorInfo: LazyOverlayErrorInfo = {
  error: new Error('Offline'),
  isChunkError: false,
  updateReady: false,
  reload: vi.fn()
};
let capturedOverlays: CapturedOverlay[] = [];

vi.mock('$app/navigation', () => ({ beforeNavigate: vi.fn() }));
vi.mock('$app/state', () => ({
  page: {
    data: {
      user: {
        id: 'u1',
        displayName: 'Alice',
        email: 'alice@example.com',
        role: 'Admin',
        isAdmin: true,
        capabilities: []
      }
    },
    url: new URL('https://music.example.com/overview')
  }
}));

vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    get current() {
      return mobileFlag;
    }
  }
}));

vi.mock('#lib/hooks/viewport-insets.svelte.ts', () => ({
  isInstalledApp: () => false
}));

vi.mock('#lib/navigation/back-preview.ts', () => ({
  backPreviews: { capture: vi.fn(), clear: vi.fn(), watchScroll: () => () => {} }
}));

vi.mock('#lib/api-client.ts', () => ({
  fetchOverview: vi.fn()
}));

vi.mock('#lib/actions/edge-swipe-back.ts', () => ({
  edgeSwipeBack: () => {}
}));

vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: {
    get currentSong() {
      return currentSong;
    },
    get playbackStatus() {
      return playbackStatus;
    },
    get isPanelMounted() {
      return isPanelMounted;
    },
    get isMiniPlayerDismissed() {
      return false;
    },
    togglePlay: vi.fn()
  }
}));

vi.mock('#lib/stores/pipeline-overlay.svelte.ts', () => ({
  pipelineOverlay: {
    isOpen: false,
    snapshot: null,
    seedOverview: vi.fn(),
    keepLive: () => () => {}
  }
}));

vi.mock('#lib/stores/app-version.svelte.ts', () => ({
  appVersionStore: { ensureLoaded: vi.fn() }
}));

vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { ensureLoaded: vi.fn(), retainViews: vi.fn() }
}));

vi.mock('#lib/stores/song-detail.svelte.ts', () => ({
  songDetail: { isOpen: false, close: vi.fn() }
}));

vi.mock('#lib/stores/storage-usage.svelte.ts', () => ({
  storageUsage: { dialogOpen: false, ensureLoaded: vi.fn() }
}));

vi.mock('#lib/stores/bottom-bar.svelte.ts', () => ({
  bottomBar: { height: 0, kind: 'none' }
}));

vi.mock('#lib/stores/nav-badges.svelte.ts', () => ({
  refreshInboxQueueCounts: vi.fn()
}));

vi.mock('#lib/components/ui/sidebar/index.ts', () => ({
  Provider: (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  },
  Inset: (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  }
}));

vi.mock('#lib/components/SkipLink.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/v2/AppTopBarV2.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/v2/BottomNavV2.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/LibraryOfflineBanner.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/QualityGradingErrorBanner.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/VersionUpdateBanner.svelte', () => ({ default: () => {} }));

vi.mock('#lib/components/LazyOverlay.svelte', () => ({
  default: (renderer: unknown, props: CapturedOverlay) => {
    capturedOverlays.push(props);
    const loadSource = String(props.load);
    if (loadSource.includes('AppSidebarV2')) {
      if (sidebarMode === 'error') {
        props.error?.(renderer, vi.fn(), simulatedErrorInfo);
      } else {
        props.fallback?.(renderer);
      }
      return;
    }
    if (loadSource.includes('MiniPlayer')) {
      if (miniPlayerMode === 'error') {
        props.error?.(renderer, vi.fn(), simulatedErrorInfo);
      } else {
        props.fallback?.(renderer);
      }
    }
  }
}));

import AppShellV2 from '#lib/components/v2/AppShellV2.svelte';

describe('AppShellV2 lazy chrome recovery fallbacks', () => {
  beforeEach(() => {
    mobileFlag = false;
    currentSong = null;
    playbackStatus = 'paused';
    isPanelMounted = false;
    sidebarMode = 'fallback';
    miniPlayerMode = 'fallback';
    simulatedErrorInfo = {
      error: new Error('Offline'),
      isChunkError: false,
      updateReady: false,
      reload: vi.fn()
    };
    capturedOverlays = [];
  });

  it('surfaces an explicit Reload app action alongside Retry when AppSidebarV2 hits a chunk load error', () => {
    sidebarMode = 'error';
    simulatedErrorInfo = {
      error: new TypeError('Failed to fetch dynamically imported module'),
      isChunkError: true,
      updateReady: false,
      reload: vi.fn()
    };

    const { body } = render(AppShellV2, { props: { children: emptyChildren } });

    expect(body).toContain('Retry');
    expect(body).toContain('Reload app');
    expect(body).toContain('Collapse sidebar');
  });

  it('renders a lightweight fallback playback bar while MiniPlayer is loading', () => {
    currentSong = { id: 42, title: 'Midnight City', artist: 'M83' };
    playbackStatus = 'playing';
    miniPlayerMode = 'fallback';

    const { body } = render(AppShellV2, { props: { children: emptyChildren } });

    expect(body).toContain('data-mh-mini-fallback');
    expect(body).toContain('Midnight City');
    expect(body).toContain('M83 · Loading player…');
    expect(body).toContain('aria-label="Pause"');
  });

  it('renders an inline recovery playback bar with play/pause, Retry, and Reload app when MiniPlayer fails', () => {
    currentSong = { id: 42, title: 'Midnight City', artist: 'M83' };
    playbackStatus = 'paused';
    miniPlayerMode = 'error';
    simulatedErrorInfo = {
      error: new TypeError('Failed to fetch dynamically imported module'),
      isChunkError: true,
      updateReady: false,
      reload: vi.fn()
    };

    const { body } = render(AppShellV2, { props: { children: emptyChildren } });

    expect(body).toContain('data-mh-mini-error');
    expect(body).toContain('role="alert"');
    expect(body).toContain('Midnight City');
    expect(body).toContain('aria-label="Play"');
    expect(body).toContain('Retry');
    expect(body).toContain('Reload app');
  });

  it('hides the MiniPlayer recovery bar while the full Now Playing panel is mounted', () => {
    currentSong = { id: 42, title: 'Midnight City', artist: 'M83' };
    isPanelMounted = true;
    miniPlayerMode = 'error';

    const { body } = render(AppShellV2, { props: { children: emptyChildren } });

    expect(body).not.toContain('data-mh-mini-error');
  });

  it('hides the MiniPlayer fallback bar when no song is active or the panel is mounted', () => {
    currentSong = null;
    miniPlayerMode = 'fallback';

    const noSongRender = render(AppShellV2, { props: { children: emptyChildren } });
    expect(noSongRender.body).not.toContain('data-mh-mini-fallback');

    currentSong = { id: 42, title: 'Midnight City', artist: 'M83' };
    isPanelMounted = true;

    const mountedRender = render(AppShellV2, { props: { children: emptyChildren } });
    expect(mountedRender.body).not.toContain('data-mh-mini-fallback');
  });

  it('omits the artist separator in the fallback subtitle when the song has no artist', () => {
    currentSong = { id: 42, title: 'Untitled Demo', artist: '' };
    playbackStatus = 'paused';
    miniPlayerMode = 'fallback';

    const { body } = render(AppShellV2, { props: { children: emptyChildren } });

    expect(body).toContain('data-mh-mini-fallback');
    expect(body).toContain('role="status"');
    expect(body).toContain('aria-live="polite"');
    expect(body).toContain('Untitled Demo');
    expect(body).toContain('Loading player…');
    expect(body).not.toContain('· Loading player…');
  });

  it('renders non-chunk MiniPlayer error copy without Reload app or aria-live', () => {
    currentSong = { id: 42, title: 'Midnight City', artist: 'M83' };
    playbackStatus = 'paused';
    miniPlayerMode = 'error';
    simulatedErrorInfo = {
      error: new Error('Offline'),
      isChunkError: false,
      updateReady: false,
      reload: vi.fn()
    };

    const { body } = render(AppShellV2, { props: { children: emptyChildren } });

    expect(body).toContain('data-mh-mini-error');
    expect(body).toContain('role="alert"');
    expect(body).not.toContain('aria-live="polite"');
    expect(body).toContain('Couldn’t load full player');
    expect(body).toContain('Retry');
    expect(body).not.toContain('Reload app');
  });

  it('applies mobile safe-area positioning and variant padding on mobile viewports', () => {
    mobileFlag = true;
    currentSong = { id: 42, title: 'Midnight City', artist: 'M83' };

    miniPlayerMode = 'fallback';
    const fallbackRender = render(AppShellV2, { props: { children: emptyChildren } });
    expect(fallbackRender.body).toContain('data-mh-mini-fallback');
    expect(fallbackRender.body).toContain('gap-3');
    expect(fallbackRender.body).toContain('px-3.5');
    expect(fallbackRender.body).toContain('bottom-(--mh-player-bottom)');
    expect(fallbackRender.body).toContain('rounded-full');

    miniPlayerMode = 'error';
    const errorRender = render(AppShellV2, { props: { children: emptyChildren } });
    expect(errorRender.body).toContain('data-mh-mini-error');
    expect(errorRender.body).toContain('gap-2');
    expect(errorRender.body).toContain('px-3');
    expect(errorRender.body).not.toContain('px-3.5');
    expect(errorRender.body).toContain('bottom-(--mh-player-bottom)');
    expect(errorRender.body).toContain('rounded-full');
  });
});
