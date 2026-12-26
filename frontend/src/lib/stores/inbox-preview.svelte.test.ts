import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PlaybackSyncHooks, PlayerRemote, PlayerSong } from './player.svelte';

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({
  toast: Object.assign(vi.fn(), { error: vi.fn(), success: vi.fn(), info: vi.fn() })
}));
vi.mock('#lib/api-client.ts', () => ({
  fetchRadio: vi.fn(async () => []),
  reportSongPlayed: vi.fn(async () => {})
}));
vi.mock('#lib/media-urls.ts', () => ({
  artistOfSong: vi.fn(() => ''),
  coverThumbUrl: () => null,
  toPlayerSong: vi.fn()
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));
vi.mock('#lib/track-list-view.svelte.ts', () => ({ artistOf: vi.fn() }));

class FakeAudio extends EventTarget {
  static instances: FakeAudio[] = [];
  static nextPlayImpl: ((audio: FakeAudio) => Promise<void>) | null = null;
  src = '';
  preload = '';
  volume = 1;
  defaultPlaybackRate = 1;
  playbackRate = 1;
  preservesPitch = true;
  currentTime = 0;
  duration = 180;
  paused = true;
  loop = false;
  seeking = false;
  readyState = 0;
  error: { code: number } | null = null;
  play = vi.fn(async () => {
    if (FakeAudio.nextPlayImpl) {
      await FakeAudio.nextPlayImpl(this);
      return;
    }
    this.paused = false;
  });
  pause = vi.fn(() => {
    this.paused = true;
  });
  load = vi.fn(() => {
    this.error = null;
  });
  removeAttribute = vi.fn((name: string) => {
    if (name === 'src') this.src = '';
  });
  canPlayType = vi.fn((_type: string) => 'maybe');

  fail(code: number) {
    this.error = { code };
    this.dispatchEvent(new Event('error'));
  }

  constructor() {
    super();
    FakeAudio.instances.push(this);
  }
}

const makeSong = (id: number, format?: string | null): PlayerSong => ({
  id,
  title: `Track ${id}`,
  artist: 'Artist',
  streamUrl: `/api/mh/songs/${id}/stream`,
  format
});

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

async function loadStores() {
  const { playerStore, initPlayer, setPlaybackSync } = await import('./player.svelte');
  const { inboxPreviewStore } = await import('./inbox-preview.svelte');
  initPlayer();
  const mainAudio = FakeAudio.instances[0]!;
  return { playerStore, setPlaybackSync, inboxPreviewStore, mainAudio };
}

describe('inboxPreviewStore', () => {
  beforeEach(() => {
    vi.resetModules();
    FakeAudio.instances = [];
    FakeAudio.nextPlayImpl = null;
    vi.stubGlobal('Audio', FakeAudio);
    vi.stubGlobal('document', { hidden: false, visibilityState: 'visible' });
    vi.stubGlobal('navigator', { audioSession: { type: 'auto' } });
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => ({ ok: true }))
    );
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('uses a dedicated audio element and preserves playerStore queue, song, and position', async () => {
    const { playerStore, inboxPreviewStore, mainAudio } = await loadStores();
    const track1 = makeSong(1, 'mp3');
    const track2 = makeSong(2, 'mp3');
    const track3 = makeSong(3, 'mp3');
    const inboxTrack = makeSong(901, 'flac');

    await playerStore.playSong(track1, [track1, track2, track3], 0);
    await settle();
    mainAudio.currentTime = 42;
    playerStore.seek(42);

    expect(playerStore.isPlaying).toBe(true);
    expect(playerStore.currentSong?.id).toBe(1);
    expect(playerStore.upNext.map((s) => s.id)).toEqual([2, 3]);
    expect(playerStore.currentTime).toBe(42);

    await inboxPreviewStore.toggle(inboxTrack);

    const previewAudio = FakeAudio.instances[1];
    expect(previewAudio).toBeDefined();
    expect(previewAudio).not.toBe(mainAudio);
    expect(inboxPreviewStore.currentSong).toEqual(inboxTrack);
    expect(inboxPreviewStore.status).toBe('playing');
    expect(inboxPreviewStore.errorMessage).toBeNull();

    // Main playback was paused locally without mutating queue, currentSong, or currentTime.
    expect(playerStore.isPlaying).toBe(false);
    expect(mainAudio.paused).toBe(true);
    expect(playerStore.currentSong?.id).toBe(1);
    expect(playerStore.upNext.map((s) => s.id)).toEqual([2, 3]);
    expect(playerStore.currentTime).toBe(42);

    // Clicking again stops the preview cleanly.
    await inboxPreviewStore.toggle(inboxTrack);
    expect(inboxPreviewStore.status).toBe('idle');
    expect(inboxPreviewStore.currentSong).toBeNull();
    expect(previewAudio!.paused).toBe(true);
    expect(playerStore.currentSong?.id).toBe(1);
    expect(playerStore.upNext.map((s) => s.id)).toEqual([2, 3]);
    expect(playerStore.currentTime).toBe(42);
  });

  it('resolves unsupported formats through playerStore.sourceFor(song)', async () => {
    const { inboxPreviewStore, mainAudio } = await loadStores();
    mainAudio.canPlayType.mockImplementation(() => '');
    const opusTrack = makeSong(505, 'opus');

    await inboxPreviewStore.toggle(opusTrack);

    const previewAudio = FakeAudio.instances[1]!;
    expect(previewAudio.src).toContain('/api/mh/songs/505/stream');
    expect(previewAudio.src).toContain('format=');
  });

  it('mirrors playerStore.volume at start and when volume changes live', async () => {
    const { playerStore, inboxPreviewStore } = await loadStores();
    playerStore.setVolume(0.35);

    const track = makeSong(101, 'mp3');
    await inboxPreviewStore.toggle(track);

    const previewAudio = FakeAudio.instances[1]!;
    expect(previewAudio.volume).toBeCloseTo(0.35);

    playerStore.setVolume(0.8);
    expect(previewAudio.volume).toBeCloseTo(0.8);

    playerStore.toggleMute();
    expect(previewAudio.volume).toBe(0);
  });

  it('does not invoke sync.playIntent or pause a remote device when a remote session is active', async () => {
    const { setPlaybackSync, inboxPreviewStore } = await loadStores();
    const remotePause = vi.fn();
    const remoteResume = vi.fn();
    const playIntent = vi.fn();
    const changed = vi.fn();

    const remoteSong = makeSong(77, 'mp3');
    const remote: PlayerRemote = {
      active: true,
      heldByReachableDevice: true,
      song: remoteSong,
      isPlaying: true,
      currentTime: 30,
      duration: 210,
      hasNext: true,
      pause: remotePause,
      resume: remoteResume,
      next: vi.fn(),
      previous: vi.fn(),
      seek: vi.fn()
    };

    const hooks: PlaybackSyncHooks = {
      playIntent,
      changed,
      remote,
      restoreGate: async () => true,
      playHere: vi.fn(async () => 'played' as const)
    };
    setPlaybackSync(hooks);

    const inboxTrack = makeSong(88, 'mp3');
    await inboxPreviewStore.toggle(inboxTrack);

    expect(inboxPreviewStore.status).toBe('playing');
    expect(playIntent).not.toHaveBeenCalled();
    expect(changed).not.toHaveBeenCalled();
    expect(remotePause).not.toHaveBeenCalled();
    expect(remoteResume).not.toHaveBeenCalled();
  });

  it('shows loading state on slow streams and cancels cleanly when toggled again during loading', async () => {
    const { inboxPreviewStore } = await loadStores();
    let resolvePlay!: () => void;
    const pendingPlay = new Promise<void>((resolve) => {
      resolvePlay = resolve;
    });

    const slowTrack = makeSong(301, 'flac');
    FakeAudio.nextPlayImpl = () => pendingPlay;

    const startPromise = inboxPreviewStore.toggle(slowTrack);
    expect(inboxPreviewStore.status).toBe('loading');
    expect(inboxPreviewStore.currentSong).toEqual(slowTrack);

    // Click again while still loading -> cancels cleanly.
    await inboxPreviewStore.toggle(slowTrack);
    expect(inboxPreviewStore.status).toBe('idle');
    expect(inboxPreviewStore.currentSong).toBeNull();

    // Late resolution of the cancelled play() promise must not flip back to playing.
    resolvePlay();
    await startPromise;
    expect(inboxPreviewStore.status).toBe('idle');
    expect(inboxPreviewStore.currentSong).toBeNull();
  });

  it('transitions to error on broken stream and allows retrying on the next toggle', async () => {
    const { inboxPreviewStore } = await loadStores();
    let shouldFail = true;

    FakeAudio.nextPlayImpl = async (audio) => {
      if (shouldFail) {
        audio.fail(4);
        throw new DOMException('Source not supported', 'NotSupportedError');
      }
      audio.paused = false;
    };

    const brokenTrack = makeSong(404, 'mp3');
    await inboxPreviewStore.toggle(brokenTrack);

    expect(inboxPreviewStore.status).toBe('error');
    expect(inboxPreviewStore.currentSong).toEqual(brokenTrack);
    expect(inboxPreviewStore.errorMessage).toBe('Audio preview could not be loaded.');

    // Next click retries and succeeds.
    shouldFail = false;
    await inboxPreviewStore.toggle(brokenTrack);
    expect(inboxPreviewStore.status).toBe('playing');
    expect(inboxPreviewStore.currentSong).toEqual(brokenTrack);
    expect(inboxPreviewStore.errorMessage).toBeNull();
  });

  it('stops active preview immediately when playerStore resumes or starts main playback', async () => {
    const { playerStore, inboxPreviewStore } = await loadStores();
    const mainTrack = makeSong(1, 'mp3');
    const inboxTrack = makeSong(902, 'mp3');

    await playerStore.playSong(mainTrack, [mainTrack], 0);
    await settle();

    await inboxPreviewStore.toggle(inboxTrack);
    expect(inboxPreviewStore.status).toBe('playing');
    expect(playerStore.isPlaying).toBe(false);

    // Resuming main playback stops the preview immediately.
    playerStore.resume();
    expect(inboxPreviewStore.status).toBe('idle');
    expect(inboxPreviewStore.currentSong).toBeNull();
  });

  it('resets to idle when preview reaches ended or stop() is called', async () => {
    const { inboxPreviewStore } = await loadStores();
    const track = makeSong(601, 'mp3');

    await inboxPreviewStore.toggle(track);
    const previewAudio = FakeAudio.instances[1]!;
    expect(inboxPreviewStore.status).toBe('playing');

    previewAudio.dispatchEvent(new Event('ended'));
    expect(inboxPreviewStore.status).toBe('idle');
    expect(inboxPreviewStore.currentSong).toBeNull();

    await inboxPreviewStore.toggle(track);
    expect(inboxPreviewStore.status).toBe('playing');

    inboxPreviewStore.stop();
    expect(inboxPreviewStore.status).toBe('idle');
    expect(inboxPreviewStore.currentSong).toBeNull();
    expect(previewAudio.paused).toBe(true);
  });
});
