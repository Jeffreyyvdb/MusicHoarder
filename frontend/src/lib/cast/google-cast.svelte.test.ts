import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: true }));

const fetchCastStreamTokenMock = vi.fn();
vi.mock('#lib/api/cast.ts', () => ({
  fetchCastStreamToken: (...args: unknown[]) => fetchCastStreamTokenMock(...args)
}));

vi.mock('#lib/native/shell.ts', () => ({
  isNativeShell: () => false
}));

import { googleCast, isChromiumCastBrowser, resetGoogleCastForTest } from './google-cast.svelte.ts';

describe('isChromiumCastBrowser', () => {
  it('returns true on desktop Chrome and Edge, false on Firefox and Safari', () => {
    expect(
      isChromiumCastBrowser(
        {
          userAgent:
            'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36'
        },
        { chrome: {} }
      )
    ).toBe(true);

    expect(
      isChromiumCastBrowser(
        {
          userAgent:
            'Mozilla/5.0 (Macintosh; Intel Mac OS X 10.15; rv:130.0) Gecko/20100101 Firefox/130.0'
        },
        {}
      )
    ).toBe(false);

    expect(
      isChromiumCastBrowser(
        {
          userAgent:
            'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15'
        },
        {}
      )
    ).toBe(false);
  });
});

describe('googleCast store', () => {
  const originalWindow = globalThis.window;
  const originalNavigator = globalThis.navigator;
  const originalDocument = globalThis.document;

  const restoreGlobals = () => {
    Object.defineProperty(globalThis, 'window', {
      value: originalWindow,
      configurable: true,
      writable: true
    });
    Object.defineProperty(globalThis, 'navigator', {
      value: originalNavigator,
      configurable: true,
      writable: true
    });
    Object.defineProperty(globalThis, 'document', {
      value: originalDocument,
      configurable: true,
      writable: true
    });
  };

  beforeEach(() => {
    resetGoogleCastForTest();
    fetchCastStreamTokenMock.mockReset();
    restoreGlobals();
  });

  afterEach(() => {
    resetGoogleCastForTest();
    restoreGlobals();
  });

  it('degrades cleanly with no errors on Firefox without loading the Cast SDK', () => {
    const appendChild = vi.fn();
    Object.defineProperty(globalThis, 'window', {
      value: { location: { origin: 'https://music.example.test' } },
      configurable: true,
      writable: true
    });
    Object.defineProperty(globalThis, 'navigator', {
      value: {
        userAgent: 'Mozilla/5.0 (X11; Linux x86_64; rv:130.0) Gecko/20100101 Firefox/130.0'
      },
      configurable: true,
      writable: true
    });
    Object.defineProperty(globalThis, 'document', {
      value: { querySelector: () => null, head: { appendChild }, createElement: vi.fn() },
      configurable: true,
      writable: true
    });

    googleCast.init();
    expect(appendChild).not.toHaveBeenCalled();
    expect(googleCast.available).toBe(false);
    expect(googleCast.connected).toBe(false);
  });

  it('loads signed track URLs, forwards transport controls, and hands back position on stopCasting', async () => {
    const castListeners = new Map<string, (e: Record<string, unknown>) => void>();
    const playerListeners = new Map<string, () => void>();
    const loadMedia = vi.fn().mockResolvedValue(undefined);
    const endSession = vi.fn();
    let currentCastState = 'NOT_CONNECTED';

    const fakeRemotePlayer = {
      isConnected: true,
      isMediaLoaded: true,
      isPaused: false,
      isMuted: false,
      currentTime: 42.5,
      duration: 210,
      volumeLevel: 0.75,
      playerState: 'PLAYING'
    };

    const fakeController = {
      addEventListener: (type: string, fn: () => void) => playerListeners.set(type, fn),
      playOrPause: vi.fn(() => {
        fakeRemotePlayer.isPaused = !fakeRemotePlayer.isPaused;
      }),
      seek: vi.fn(),
      setVolumeLevel: vi.fn(),
      muteOrUnmute: vi.fn(() => {
        fakeRemotePlayer.isMuted = !fakeRemotePlayer.isMuted;
      })
    };

    const fakeSession = {
      getCastDevice: () => ({ friendlyName: 'Living Room Speaker' }),
      loadMedia,
      endSession
    };

    const fakeContext = {
      setOptions: vi.fn(),
      getCastState: () => currentCastState,
      getCurrentSession: () => (currentCastState === 'CONNECTED' ? fakeSession : null),
      requestSession: vi.fn(async () => {
        currentCastState = 'CONNECTED';
        castListeners.get('caststatechanged')?.({ castState: 'CONNECTED' });
      }),
      addEventListener: (type: string, fn: (e: Record<string, unknown>) => void) =>
        castListeners.set(type, fn)
    };

    const fakeWindow: Record<string, unknown> = {
      location: { origin: 'https://music.example.test' },
      chrome: {
        cast: {
          AutoJoinPolicy: { ORIGIN_SCOPED: 'origin_scoped' },
          Image: class {
            constructor(public url: string) {}
          },
          media: {
            DEFAULT_MEDIA_RECEIVER_APP_ID: 'CC1AD845',
            StreamType: { BUFFERED: 'BUFFERED' },
            MediaInfo: class {
              metadata: unknown = null;
              streamType = '';
              constructor(
                public contentId: string,
                public contentType: string
              ) {}
            },
            MusicTrackMediaMetadata: class {
              title = '';
              artist = '';
              albumName = '';
              images: unknown[] = [];
            },
            LoadRequest: class {
              autoplay = false;
              currentTime = 0;
              constructor(public mediaInfo: unknown) {}
            }
          }
        }
      },
      cast: {
        framework: {
          CastContext: { getInstance: () => fakeContext },
          CastContextEventType: {
            CAST_STATE_CHANGED: 'caststatechanged',
            SESSION_STATE_CHANGED: 'sessionstatechanged'
          },
          RemotePlayer: function RemotePlayer() {
            return fakeRemotePlayer;
          },
          RemotePlayerController: function RemotePlayerController() {
            return fakeController;
          },
          RemotePlayerEventType: {
            IS_CONNECTED_CHANGED: 'isConnectedChanged',
            IS_PAUSED_CHANGED: 'isPausedChanged',
            IS_MUTED_CHANGED: 'isMutedChanged',
            CURRENT_TIME_CHANGED: 'currentTimeChanged',
            DURATION_CHANGED: 'durationChanged',
            VOLUME_LEVEL_CHANGED: 'volumeLevelChanged',
            PLAYER_STATE_CHANGED: 'playerStateChanged'
          }
        }
      }
    };

    Object.defineProperty(globalThis, 'window', {
      value: fakeWindow,
      configurable: true,
      writable: true
    });
    Object.defineProperty(globalThis, 'navigator', {
      value: {
        userAgent:
          'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36'
      },
      configurable: true,
      writable: true
    });

    const onConnected = vi.fn();
    googleCast.init({ onConnected });
    expect(googleCast.available).toBe(true);
    expect(googleCast.connected).toBe(false);

    const connected = await googleCast.requestSession();
    expect(connected).toBe(true);
    expect(googleCast.connected).toBe(true);
    expect(googleCast.deviceName).toBe('Living Room Speaker');
    expect(onConnected).toHaveBeenCalledWith('Living Room Speaker');

    fetchCastStreamTokenMock.mockResolvedValue({
      streamUrl: '/api/cast/songs/7/stream?token=signed-abc',
      coverUrl: '/api/cast/songs/7/cover?token=signed-cov',
      contentType: 'audio/mpeg',
      transcoded: false,
      expiresAtUtc: '2026-12-26T17:30:00Z'
    });

    const loaded = await googleCast.loadTrack(
      { id: 7, title: 'Subterranean Light', artist: 'Four Tet', album: 'Three' },
      18.5,
      true
    );
    expect(loaded).toBe(true);
    expect(fetchCastStreamTokenMock).toHaveBeenCalledWith(7);
    expect(loadMedia).toHaveBeenCalledTimes(1);

    googleCast.pause();
    expect(fakeController.playOrPause).toHaveBeenCalledTimes(1);

    googleCast.seek(64);
    expect(fakeController.seek).toHaveBeenCalledTimes(1);
    expect(googleCast.currentTime).toBe(64);

    googleCast.setVolume(0.5);
    expect(fakeController.setVolumeLevel).toHaveBeenCalledTimes(1);
    expect(googleCast.volume).toBe(0.5);

    fakeRemotePlayer.currentTime = 95.2;
    const resumeAt = googleCast.stopCasting();
    expect(resumeAt).toBe(95.2);
    expect(endSession).toHaveBeenCalledWith(true);
    expect(googleCast.connected).toBe(false);
  });
});
