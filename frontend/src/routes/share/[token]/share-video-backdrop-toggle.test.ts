import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { SharePayload, ShareTrack } from '#lib/share-client.ts';
import { videoBackdropPrefs } from '#lib/stores/video-backdrop-prefs.svelte.ts';

const mediaState = vi.hoisted(() => ({
  wide: true,
  reduceMotion: false
}));

const pageState = vi.hoisted(() => ({
  url: new URL('http://localhost/share/tok-video'),
  state: {}
}));

vi.mock('$app/state', () => ({
  page: pageState
}));

vi.mock('$app/env', () => ({
  browser: false,
  version: 'test'
}));

vi.mock('$app/env/public', () => ({
  PUBLIC_ANALYTICS_ENABLED: 'false',
  PUBLIC_UMAMI_RECORDER_SRC: '',
  PUBLIC_UMAMI_SRC: '',
  PUBLIC_UMAMI_WEBSITE_ID: ''
}));

vi.mock('svelte/reactivity', async (importOriginal) => {
  const actual = await importOriginal<typeof import('svelte/reactivity')>();
  class MockMediaQuery {
    readonly query: string;
    constructor(query: string) {
      this.query = query;
    }
    get current(): boolean {
      if (this.query.includes('prefers-reduced-motion')) return mediaState.reduceMotion;
      if (this.query.includes('min-width: 1024px')) return mediaState.wide;
      return false;
    }
  }
  return {
    ...actual,
    MediaQuery: MockMediaQuery
  };
});

import SharePage from './+page.svelte';
import VideoBackdropVideo from '#lib/components/v2/VideoBackdropVideo.svelte';
import type { VideoBackdropSource } from '#lib/components/v2/VideoBackdrop.svelte';
import type { SharePlaybackBridge } from '#lib/share-playback-bridge.ts';

function makeTrack(overrides: Partial<ShareTrack> = {}): ShareTrack {
  return {
    id: 42,
    title: 'Neon Highway',
    artist: 'Test Artist',
    trackNumber: 1,
    discNumber: 1,
    durationMs: 215_000,
    extension: '.flac',
    bitRate: 1024,
    hasCoverArt: true,
    hasSyncedLyrics: false,
    hasPlainLyrics: false,
    isInstrumental: false,
    hasVideo: true,
    videoOffsetMs: 0,
    videoDurationSeconds: 215,
    videoLetterbox: null,
    videoPillarbox: null,
    ...overrides
  };
}

function makePayload(tracks: ShareTrack[]): SharePayload {
  return {
    scope: tracks.length > 1 ? 'Album' : 'Song',
    sharedSongId: tracks[0].id,
    skin: null,
    album: { title: 'Midnight Drive', artist: 'Test Artist', year: 2026 },
    tracks
  };
}

function renderShare(tracks: ShareTrack[]) {
  return render(SharePage, {
    props: {
      data: {
        token: 'tok-video',
        payload: makePayload(tracks),
        errorKind: null
      },
      params: { token: 'tok-video' }
    } as Parameters<typeof SharePage>[1]
  }).body;
}

function findButtonByAriaLabel(html: string, label: string): string | null {
  const buttons = html.match(/<button\b[^>]*>[\s\S]*?<\/button>/g) ?? [];
  return buttons.find((btn) => btn.includes(`aria-label="${label}"`)) ?? null;
}

function createMemoryStorage() {
  const store = new Map<string, string>();
  return {
    getItem: (key: string) => store.get(key) ?? null,
    setItem: (key: string, value: string) => {
      store.set(key, value);
    },
    removeItem: (key: string) => {
      store.delete(key);
    },
    clear: () => {
      store.clear();
    }
  };
}

describe('public share header background video toggle', () => {
  beforeEach(() => {
    mediaState.wide = true;
    mediaState.reduceMotion = false;
    videoBackdropPrefs.setEnabled(true);
  });

  afterEach(() => {
    videoBackdropPrefs.setEnabled(true);
    vi.unstubAllGlobals();
  });

  it('renders the direct Background video toggle beside More with static aria-label and aria-pressed="true" when track has video', () => {
    const html = renderShare([makeTrack({ hasVideo: true })]);
    const toggle = findButtonByAriaLabel(html, 'Background video');
    const more = findButtonByAriaLabel(html, 'More');

    expect(toggle).not.toBeNull();
    expect(more).not.toBeNull();
    expect(toggle).toContain('type="button"');
    expect(toggle).toContain('aria-label="Background video"');
    expect(toggle).toContain('title="Background video"');
    expect(toggle).toContain('aria-pressed="true"');
    expect(toggle).toContain('size-11');
    expect(toggle).toContain('focus-visible:ring-2');
    expect(html.indexOf('aria-label="Background video"')).toBeLessThan(
      html.indexOf('aria-label="More"')
    );
  });

  it('keeps the toggle mounted with aria-pressed="false" after hiding the video and persists mh:video-backdrop', () => {
    const storage = createMemoryStorage();
    vi.stubGlobal('window', { localStorage: storage });

    videoBackdropPrefs.setEnabled(false);
    expect(storage.getItem('mh:video-backdrop')).toBe('0');

    const html = renderShare([makeTrack({ hasVideo: true })]);
    const toggle = findButtonByAriaLabel(html, 'Background video');
    expect(toggle).not.toBeNull();
    expect(toggle).toContain('aria-label="Background video"');
    expect(toggle).toContain('aria-pressed="false"');

    videoBackdropPrefs.setEnabled(true);
    expect(storage.getItem('mh:video-backdrop')).toBe('1');
  });

  it('renders on compact mobile layouts as well as desktop layouts', () => {
    mediaState.wide = false;
    const html = renderShare([makeTrack({ hasVideo: true })]);
    const toggle = findButtonByAriaLabel(html, 'Background video');

    expect(toggle).not.toBeNull();
    expect(toggle).toContain('aria-pressed="true"');
  });

  it('hides the toggle when the active track has no video', () => {
    const html = renderShare([makeTrack({ hasVideo: false })]);
    expect(findButtonByAriaLabel(html, 'Background video')).toBeNull();
    expect(findButtonByAriaLabel(html, 'More')).not.toBeNull();
  });

  it('hides the toggle when prefers-reduced-motion: reduce is active', () => {
    mediaState.reduceMotion = true;
    const html = renderShare([makeTrack({ hasVideo: true })]);
    expect(findButtonByAriaLabel(html, 'Background video')).toBeNull();
    expect(findButtonByAriaLabel(html, 'More')).not.toBeNull();
  });

  it('unmounts the backdrop <video> when videoBackdropPrefs is disabled while audio remains playing', () => {
    const video: VideoBackdropSource = {
      playable: true,
      songId: 42,
      offsetMs: 0,
      generation: 0,
      info: { status: 'Ready', durationSeconds: 215, letterbox: null, pillarbox: null }
    };
    const playback = {
      currentSong: { id: 42 },
      isPlaying: true,
      currentTime: 12,
      playbackRate: 1
    } as unknown as SharePlaybackBridge;

    const enabledHtml = render(VideoBackdropVideo, {
      props: {
        songId: 42,
        video,
        streamUrl: '/api/mh/api/share/tok-video/songs/42/video',
        isCurrent: true,
        playback,
        scrim: (() => {}) as never
      }
    }).body;
    expect(enabledHtml).toContain('<video');

    videoBackdropPrefs.setEnabled(false);
    expect(playback.isPlaying).toBe(true);

    const disabledHtml = render(VideoBackdropVideo, {
      props: {
        songId: 42,
        video,
        streamUrl: '/api/mh/api/share/tok-video/songs/42/video',
        isCurrent: true,
        playback,
        scrim: (() => {}) as never
      }
    }).body;
    expect(disabledHtml).not.toContain('<video');
  });
});
