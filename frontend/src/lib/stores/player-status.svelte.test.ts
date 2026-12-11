import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  isPlaybackBusy,
  playbackStatusLabel,
  transportPlayAriaLabel,
  type PlaybackStatus
} from '#lib/playback-status.ts';
import type { PlayerRemote, PlayerSong } from './player.svelte.ts';

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({
  toast: Object.assign(vi.fn(), { error: vi.fn(), success: vi.fn(), info: vi.fn() })
}));
vi.mock('#lib/api-client.ts', () => ({
  fetchRadio: vi.fn(async () => []),
  reportSongPlayed: vi.fn(async () => {})
}));
vi.mock('#lib/media-urls.ts', () => ({
  artistOfSong: () => '',
  coverThumbUrl: (url: string | null | undefined) => url ?? null,
  toPlayerSong: vi.fn()
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map([[1, { id: 1 }]]) }
}));
vi.mock('#lib/track-list-view.svelte.ts', () => ({ artistOf: () => '' }));

const MEDIA_ERR_NETWORK = 2;

class FakeAudio extends EventTarget {
  src = '';
  preload = '';
  volume = 1;
  defaultPlaybackRate = 1;
  playbackRate = 1;
  preservesPitch = true;
  loop = false;
  currentTime = 0;
  duration = 200;
  paused = true;
  readyState = 0;
  error: { code: number } | null = null;
  canPlayType = vi.fn(() => 'maybe');
  setAttribute = vi.fn();
  removeAttribute = vi.fn(() => {
    this.src = '';
  });
  load = vi.fn(() => {
    this.error = null;
    this.readyState = 0;
  });
  play = vi.fn(() => {
    this.paused = false;
    this.dispatchEvent(new Event('play'));
    return Promise.resolve();
  });
  pause = vi.fn(() => {
    this.paused = true;
    this.dispatchEvent(new Event('pause'));
  });

  emitPlaying(at = this.currentTime) {
    this.readyState = 4;
    this.currentTime = at;
    this.dispatchEvent(new Event('playing'));
    this.dispatchEvent(new Event('timeupdate'));
  }

  fail(code = MEDIA_ERR_NETWORK) {
    this.error = { code };
    this.dispatchEvent(new Event('error'));
  }
}

const song = (id: number): PlayerSong => ({
  id,
  title: `Track ${id}`,
  artist: 'Artist',
  streamUrl: `/api/mh/songs/${id}/stream`
});

let audio: FakeAudio;

beforeEach(() => {
  vi.useFakeTimers();
  vi.resetModules();
  vi.stubGlobal(
    'Audio',
    class extends FakeAudio {
      constructor() {
        super();
        audio = this; // eslint-disable-line @typescript-eslint/no-this-alias
      }
    }
  );
  vi.stubGlobal('MediaMetadata', class {});
  vi.stubGlobal('navigator', {
    userAgent: 'TestBrowser',
    mediaSession: {
      metadata: null,
      playbackState: 'none',
      setActionHandler: vi.fn(),
      setPositionState: vi.fn()
    }
  });
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => ({ ok: true }))
  );
  vi.stubGlobal('document', { hidden: true });
  vi.stubGlobal('requestAnimationFrame', () => 0);
  vi.stubGlobal('cancelAnimationFrame', () => {});
});

afterEach(() => {
  vi.useRealTimers();
});

async function loadPlayer() {
  const mod = await import('./player.svelte.ts');
  await mod.preloadPlayerLibraryDeps();
  const { toast } = await import('svelte-sonner');
  return { ...mod, toast };
}

describe('playback-status helpers', () => {
  it('maps busy flags, status labels, and accessible button labels across all statuses', () => {
    const cases: Array<[PlaybackStatus, boolean, string | null, string]> = [
      ['idle', false, null, 'Play'],
      ['paused', false, null, 'Play'],
      ['playing', false, null, 'Pause'],
      ['buffering', true, null, 'Buffering, click to pause'],
      ['reconnecting', true, 'Reconnecting...', 'Reconnecting, click to pause'],
      ['failed', false, 'Playback failed', 'Retry playback']
    ];

    for (const [status, busy, label, aria] of cases) {
      expect(isPlaybackBusy(status)).toBe(busy);
      expect(playbackStatusLabel(status)).toBe(label);
      expect(transportPlayAriaLabel(status)).toBe(aria);
    }
  });
});

describe('playerStore playbackStatus transitions', () => {
  it('starts idle and never flashes buffering when audio plays within 300ms', async () => {
    const { playerStore } = await loadPlayer();
    expect(playerStore.playbackStatus).toBe('idle');
    expect(playerStore.playbackError).toBeNull();

    await playerStore.playSong(song(1), [song(1)]);
    audio.dispatchEvent(new Event('loadstart'));

    vi.advanceTimersByTime(299);
    expect(playerStore.playbackStatus).toBe('playing');

    audio.emitPlaying(0);
    vi.advanceTimersByTime(1000);
    expect(playerStore.playbackStatus).toBe('playing');
  });

  it('debounces buffering by 300ms and clears immediately on playing, canplay, pause, and stop', async () => {
    const { playerStore } = await loadPlayer();
    await playerStore.playSong(song(1), [song(1)]);
    audio.emitPlaying(10);
    expect(playerStore.playbackStatus).toBe('playing');

    // Mid-track waiting -> debounced 300ms -> cleared on canplay
    audio.dispatchEvent(new Event('waiting'));
    vi.advanceTimersByTime(299);
    expect(playerStore.playbackStatus).toBe('playing');
    vi.advanceTimersByTime(1);
    expect(playerStore.playbackStatus).toBe('buffering');

    audio.dispatchEvent(new Event('canplay'));
    expect(playerStore.playbackStatus).toBe('playing');

    // Waiting again -> cleared on playing
    audio.dispatchEvent(new Event('waiting'));
    vi.advanceTimersByTime(300);
    expect(playerStore.playbackStatus).toBe('buffering');
    audio.emitPlaying(12);
    expect(playerStore.playbackStatus).toBe('playing');

    // Waiting again -> cleared on pause
    audio.dispatchEvent(new Event('waiting'));
    vi.advanceTimersByTime(300);
    expect(playerStore.playbackStatus).toBe('buffering');
    playerStore.pause();
    expect(playerStore.playbackStatus).toBe('paused');

    // Resume and wait -> cleared on stop
    playerStore.resume();
    audio.dispatchEvent(new Event('waiting'));
    vi.advanceTimersByTime(300);
    expect(playerStore.playbackStatus).toBe('buffering');
    playerStore.stop();
    expect(playerStore.playbackStatus).toBe('idle');
  });

  it('triggers the stall watchdog on a hanging initial load and transitions into reconnecting', async () => {
    const { playerStore } = await loadPlayer();
    await playerStore.playSong(song(1), [song(1)]);
    audio.load.mockClear();
    audio.play.mockClear();

    // After 300ms without playing, shows buffering
    vi.advanceTimersByTime(300);
    expect(playerStore.playbackStatus).toBe('buffering');

    // After 10s total, stall watchdog fires recoverStream() -> reconnecting
    vi.advanceTimersByTime(9_700);
    expect(playerStore.playbackStatus).toBe('reconnecting');

    // After 1s retry delay, reloads and attempts playback while staying reconnecting until playing
    vi.advanceTimersByTime(1000);
    expect(audio.load).toHaveBeenCalledTimes(1);
    expect(audio.play).toHaveBeenCalledTimes(1);
    expect(playerStore.playbackStatus).toBe('reconnecting');

    // Once audio finally flows, transitions cleanly to playing
    audio.emitPlaying(0);
    expect(playerStore.playbackStatus).toBe('playing');
  });

  it('stays reconnecting throughout recoverStream backoff delays without flashing paused', async () => {
    const { playerStore } = await loadPlayer();
    await playerStore.playSong(song(1), [song(1)]);
    audio.emitPlaying(45);
    audio.load.mockClear();

    // First failure -> 1s backoff
    audio.fail(MEDIA_ERR_NETWORK);
    expect(playerStore.playbackStatus).toBe('reconnecting');
    vi.advanceTimersByTime(500);
    expect(playerStore.playbackStatus).toBe('reconnecting');
    vi.advanceTimersByTime(500);
    expect(audio.load).toHaveBeenCalledTimes(1);
    expect(playerStore.playbackStatus).toBe('reconnecting');

    // Second failure -> 3s backoff
    audio.fail(MEDIA_ERR_NETWORK);
    expect(playerStore.playbackStatus).toBe('reconnecting');
    vi.advanceTimersByTime(2999);
    expect(playerStore.playbackStatus).toBe('reconnecting');
    vi.advanceTimersByTime(1);
    expect(audio.load).toHaveBeenCalledTimes(2);
    expect(playerStore.playbackStatus).toBe('reconnecting');

    audio.emitPlaying(45);
    expect(playerStore.playbackStatus).toBe('playing');
  });

  it('enters failed state with playbackError and working Retry toast action when retries exhaust', async () => {
    const { playerStore, toast } = await loadPlayer();
    await playerStore.playSong(song(1), [song(1)]);
    audio.emitPlaying(73);
    audio.load.mockClear();
    audio.play.mockClear();

    audio.fail(MEDIA_ERR_NETWORK);
    vi.advanceTimersByTime(1000);
    audio.fail(MEDIA_ERR_NETWORK);
    vi.advanceTimersByTime(3000);
    audio.fail(MEDIA_ERR_NETWORK);

    expect(playerStore.playbackStatus).toBe('failed');
    expect(playerStore.playbackError).toBe('Could not play "Track 1".');
    expect(playerStore.isPlaying).toBe(false);

    // Toast includes a Retry action button
    expect(toast.error).toHaveBeenCalledWith(
      'Playback failed',
      expect.objectContaining({
        description: 'Could not play "Track 1".',
        action: expect.objectContaining({ label: 'Retry', onClick: expect.any(Function) })
      })
    );

    // Invoking the toast Retry action reloads from lastPlayedPosition
    const lastCall = vi.mocked(toast.error).mock.calls.at(-1);
    const options = lastCall?.[1] as unknown as { action: { onClick: () => void } };
    audio.load.mockClear();
    audio.play.mockClear();
    options.action.onClick();

    expect(audio.load).toHaveBeenCalledTimes(1);
    expect(audio.currentTime).toBe(73);
    expect(audio.play).toHaveBeenCalledTimes(1);
    expect(playerStore.playbackError).toBeNull();

    audio.emitPlaying(73);
    expect(playerStore.playbackStatus).toBe('playing');
  });

  it('supports inline retry via togglePlay() and retry() from failed state', async () => {
    const { playerStore } = await loadPlayer();
    await playerStore.playSong(song(1), [song(1)]);
    audio.emitPlaying(32);

    audio.fail(MEDIA_ERR_NETWORK);
    vi.advanceTimersByTime(1000);
    audio.fail(MEDIA_ERR_NETWORK);
    vi.advanceTimersByTime(3000);
    audio.fail(MEDIA_ERR_NETWORK);
    expect(playerStore.playbackStatus).toBe('failed');

    audio.load.mockClear();
    audio.play.mockClear();
    playerStore.togglePlay();

    expect(audio.load).toHaveBeenCalledTimes(1);
    expect(audio.currentTime).toBe(32);
    expect(audio.play).toHaveBeenCalledTimes(1);
    audio.emitPlaying(32);
    expect(playerStore.playbackStatus).toBe('playing');
  });

  it('cancels buffering or reconnecting cleanly when togglePlay() or playNext() is clicked', async () => {
    const { playerStore } = await loadPlayer();
    await playerStore.playSong(song(1), [song(1), song(2)]);
    audio.emitPlaying(15);

    // Cancel buffering via togglePlay()
    audio.dispatchEvent(new Event('waiting'));
    vi.advanceTimersByTime(300);
    expect(playerStore.playbackStatus).toBe('buffering');

    audio.load.mockClear();
    playerStore.togglePlay();
    expect(playerStore.playbackStatus).toBe('paused');
    vi.advanceTimersByTime(30_000);
    expect(audio.load).not.toHaveBeenCalled();

    // Cancel reconnecting via togglePlay()
    playerStore.resume();
    audio.emitPlaying(15);
    audio.fail(MEDIA_ERR_NETWORK);
    expect(playerStore.playbackStatus).toBe('reconnecting');

    audio.load.mockClear();
    playerStore.togglePlay();
    expect(playerStore.playbackStatus).toBe('paused');
    vi.advanceTimersByTime(30_000);
    expect(audio.load).not.toHaveBeenCalled();

    // Cancel reconnecting via playNext()
    playerStore.resume();
    audio.emitPlaying(15);
    audio.fail(MEDIA_ERR_NETWORK);
    expect(playerStore.playbackStatus).toBe('reconnecting');

    playerStore.playNext();
    expect(playerStore.currentSong?.id).toBe(2);
    audio.emitPlaying(0);
    expect(playerStore.playbackStatus).toBe('playing');
  });

  it('isolates playbackStatus and playbackError when a remote Connect session is active', async () => {
    const { playerStore, setPlaybackSync } = await loadPlayer();
    await playerStore.playSong(song(1), [song(1)]);
    audio.emitPlaying(10);
    audio.fail(MEDIA_ERR_NETWORK);
    expect(playerStore.playbackStatus).toBe('reconnecting');

    let remotePlaying = true;
    let remoteSong: PlayerSong | null = song(2);
    const remote: PlayerRemote = {
      active: true,
      heldByReachableDevice: true,
      get song() {
        return remoteSong;
      },
      get isPlaying() {
        return remotePlaying;
      },
      currentTime: 25,
      duration: 200,
      hasNext: true,
      pause: vi.fn(),
      resume: vi.fn(),
      next: vi.fn(),
      previous: vi.fn(),
      seek: vi.fn()
    };

    setPlaybackSync({
      remote,
      playIntent: vi.fn(),
      changed: vi.fn(),
      restoreGate: async () => false,
      playHere: async () => 'played'
    });

    expect(playerStore.playbackStatus).toBe('playing');
    expect(playerStore.playbackError).toBeNull();

    remotePlaying = false;
    expect(playerStore.playbackStatus).toBe('paused');

    remoteSong = null;
    expect(playerStore.playbackStatus).toBe('idle');

    setPlaybackSync(null);
  });
});
