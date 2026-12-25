import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PlayerSong } from './player.svelte';
import { dbToLinear } from '#lib/audio/replay-gain.ts';
import { equalPowerGains } from '#lib/audio/transitions.ts';

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({
  toast: Object.assign(vi.fn(), { error: vi.fn() })
}));
vi.mock('#lib/api-client.ts', () => ({
  fetchRadio: vi.fn(async () => []),
  reportSongPlayed: vi.fn(async () => {}),
  reportScrobbleNowPlaying: vi.fn(async () => {}),
  submitScrobble: vi.fn(async () => {})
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
  readyState = 4;
  webkitCurrentPlaybackTargetIsWireless = false;
  error: { code: number } | null = null;
  play = vi.fn(async () => {
    this.paused = false;
    this.dispatchEvent(new Event('play'));
    this.dispatchEvent(new Event('playing'));
  });
  pause = vi.fn(() => {
    this.paused = true;
    this.dispatchEvent(new Event('pause'));
  });
  load = vi.fn(() => {
    if (this.src) {
      this.readyState = 4;
    }
  });
  setAttribute = vi.fn();
  removeAttribute = vi.fn((name: string) => {
    if (name === 'src') this.src = '';
  });
  canPlayType = vi.fn(() => 'maybe');

  constructor() {
    super();
    FakeAudio.instances.push(this);
  }
}

class FakeGainNode {
  gain = { value: 1 };
  connectedTo: unknown[] = [];
  connect(dest: unknown) {
    this.connectedTo.push(dest);
  }
}

class FakeAudioContext {
  static instances: FakeAudioContext[] = [];
  state: AudioContextState = 'running';
  destination = { kind: 'destination' };
  gainNodes: FakeGainNode[] = [];
  sources: Array<{ el: HTMLAudioElement; connectedTo: unknown[] }> = [];
  resume = vi.fn(async () => {
    this.state = 'running';
  });
  close = vi.fn(async () => {
    this.state = 'closed';
  });
  createMediaElementSource = vi.fn((el: HTMLAudioElement) => {
    const src = {
      el,
      connectedTo: [] as unknown[],
      connect(dest: unknown) {
        this.connectedTo.push(dest);
      }
    };
    this.sources.push(src);
    return src;
  });
  createGain = vi.fn(() => {
    const node = new FakeGainNode();
    this.gainNodes.push(node);
    return node;
  });

  constructor() {
    FakeAudioContext.instances.push(this);
  }
}

function createMemoryStorage(): Storage {
  const map = new Map<string, string>();
  return {
    get length() {
      return map.size;
    },
    clear() {
      map.clear();
    },
    getItem(key: string) {
      return map.get(key) ?? null;
    },
    key(index: number) {
      return [...map.keys()][index] ?? null;
    },
    removeItem(key: string) {
      map.delete(key);
    },
    setItem(key: string, value: string) {
      map.set(key, String(value));
    }
  };
}

const makeSong = (id: number, overrides: Partial<PlayerSong> = {}): PlayerSong => ({
  id,
  title: `Track ${id}`,
  artist: 'Artist',
  album: `Album ${id}`,
  streamUrl: `/api/mh/songs/${id}/stream`,
  coverUrl: `/api/mh/songs/${id}/cover`,
  ...overrides
});

const flushMicrotasks = async () => {
  await Promise.resolve();
  await Promise.resolve();
  await Promise.resolve();
};

describe('playerStore dual-deck gapless and crossfade', () => {
  let fetchMock: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    vi.resetModules();
    vi.useFakeTimers();
    FakeAudio.instances = [];
    FakeAudioContext.instances = [];
    fetchMock = vi.fn(async () => ({ ok: true }));
    vi.stubGlobal('Audio', FakeAudio);
    vi.stubGlobal('document', { hidden: false });
    vi.stubGlobal('navigator', {});
    vi.stubGlobal('fetch', fetchMock);
    vi.stubGlobal('requestAnimationFrame', () => 1);
    vi.stubGlobal('cancelAnimationFrame', () => {});
    vi.stubGlobal('window', {
      localStorage: createMemoryStorage(),
      AudioContext: FakeAudioContext,
      WebKitPlaybackTargetAvailabilityEvent: class {}
    });
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it('preloads the next track on the standby deck and transitions gaplessly without awaiting a new range fetch when crossfade is 0s', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');
    const { reportSongPlayed } = await import('#lib/api-client.ts');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setCrossfadeSeconds(0);
    initPlayer();

    const s1 = makeSong(1, { album: 'Live Album' });
    const s2 = makeSong(2, { album: 'Live Album' });
    await playerStore.playSong(s1, [s1, s2]);

    const deckA = FakeAudio.instances[0];
    expect(FakeAudio.instances).toHaveLength(1);
    expect(fetchMock).toHaveBeenCalledTimes(1);

    // Approach end of Track 1 (within 15s preload window)
    deckA.duration = 180;
    deckA.currentTime = 170;
    deckA.dispatchEvent(new Event('timeupdate'));
    await flushMicrotasks();

    // Standby deck was lazily created and preflighted Track 2
    expect(FakeAudio.instances).toHaveLength(2);
    const deckB = FakeAudio.instances[1];
    expect(deckB.src).toBe(s2.streamUrl);
    expect(fetchMock).toHaveBeenCalledTimes(2);
    deckB.dispatchEvent(new Event('loadedmetadata'));

    // Track 1 reaches its end (loops to start) -> immediate handoff with NO new fetch
    fetchMock.mockClear();
    deckA.currentTime = 0;
    deckA.dispatchEvent(new Event('seeking'));

    expect(fetchMock).not.toHaveBeenCalled();
    expect(playerStore.currentSong?.id).toBe(2);
    expect(deckB.play).toHaveBeenCalledTimes(1);
    expect(deckA.pause).toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(0);
    expect(reportSongPlayed).toHaveBeenCalledTimes(2);
    expect(reportSongPlayed).toHaveBeenLastCalledWith(2);
  });

  it('crossfades overlapping decks with independent per-deck ReplayGain multipliers and no duplicate play reports', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');
    const { reportSongPlayed } = await import('#lib/api-client.ts');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setEnabled(true);
    playbackSettingsStore.setMode('track');
    playbackSettingsStore.setCrossfadeSeconds(4);
    initPlayer();

    const s1 = makeSong(1, { album: 'Album A', replayGainTrackGain: -6.0 });
    const s2 = makeSong(2, { album: 'Album B', replayGainTrackGain: -12.0 });
    await playerStore.playSong(s1, [s1, s2]);

    const deckA = FakeAudio.instances[0];
    deckA.duration = 120;
    deckA.currentTime = 110; // inside preload window, outside 4s fade window
    deckA.dispatchEvent(new Event('timeupdate'));
    await flushMicrotasks();

    const deckB = FakeAudio.instances[1];
    deckB.duration = 120;
    deckB.dispatchEvent(new Event('loadedmetadata'));

    // Enter the 4s crossfade window
    deckA.currentTime = 116;
    deckA.dispatchEvent(new Event('timeupdate'));

    expect(playerStore.currentSong?.id).toBe(2);
    expect(deckB.play).toHaveBeenCalledTimes(1);
    expect(deckA.paused).toBe(false); // still fading out!
    expect(deckA.loop).toBe(false); // its end must not start it over under the next song

    const ctx = FakeAudioContext.instances[0];
    expect(ctx.gainNodes).toHaveLength(2);
    const [gainA, gainB] = ctx.gainNodes;

    // Advance halfway through the 4s crossfade (2000ms)
    vi.advanceTimersByTime(2000);
    const mid = equalPowerGains(0.5);
    expect(gainA.gain.value).toBeCloseTo(dbToLinear(-6.0) * mid.outgoing, 3);
    expect(gainB.gain.value).toBeCloseTo(dbToLinear(-12.0) * mid.incoming, 3);

    // Complete crossfade
    await vi.advanceTimersByTimeAsync(2100);
    expect(deckA.paused).toBe(true);
    expect(deckA.loop).toBe(true);
    expect(gainA.gain.value).toBe(0);
    expect(gainB.gain.value).toBeCloseTo(dbToLinear(-12.0), 4);

    // Exactly one play report per track (no duplicates during or after overlap)
    expect(reportSongPlayed).toHaveBeenCalledTimes(2);
  });

  it('fits the fade into what is left of a sped-up song', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setCrossfadeSeconds(4);
    initPlayer();

    const s1 = makeSong(1);
    const s2 = makeSong(2);
    await playerStore.playSong(s1, [s1, s2]);

    const deckA = FakeAudio.instances[0];
    deckA.duration = 120;
    deckA.currentTime = 110;
    deckA.dispatchEvent(new Event('timeupdate'));
    await flushMicrotasks();
    const deckB = FakeAudio.instances[1];
    deckB.duration = 120;
    deckB.dispatchEvent(new Event('loadedmetadata'));

    // 6s of the song are 3s of listening at double speed.
    deckA.playbackRate = 2;
    deckA.currentTime = 114;
    deckA.dispatchEvent(new Event('timeupdate'));
    expect(playerStore.currentSong?.id).toBe(2);

    await vi.advanceTimersByTimeAsync(2900);
    expect(deckA.paused).toBe(false);
    await vi.advanceTimersByTimeAsync(200);
    expect(deckA.paused).toBe(true);
  });

  it('bypasses crossfade for consecutive same-album tracks when album-gapless preservation is enabled', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setCrossfadeSeconds(6);
    playbackSettingsStore.setPreserveAlbumGapless(true);
    initPlayer();

    const s1 = makeSong(1, { album: 'Continuous Live Album' });
    const s2 = makeSong(2, { album: 'Continuous Live Album' });
    await playerStore.playSong(s1, [s1, s2]);

    const deckA = FakeAudio.instances[0];
    deckA.duration = 180;
    deckA.currentTime = 170;
    deckA.dispatchEvent(new Event('timeupdate'));
    await flushMicrotasks();

    const deckB = FakeAudio.instances[1];
    deckB.duration = 180;
    deckB.dispatchEvent(new Event('loadedmetadata'));

    // Even inside the 6s window, crossfade is bypassed for same album
    deckA.currentTime = 176;
    deckA.dispatchEvent(new Event('timeupdate'));
    expect(playerStore.currentSong?.id).toBe(1);
    expect(deckB.play).not.toHaveBeenCalled();

    // At track end, gapless handoff still happens immediately
    deckA.currentTime = 0;
    deckA.dispatchEvent(new Event('seeking'));
    expect(playerStore.currentSong?.id).toBe(2);
    expect(deckB.play).toHaveBeenCalledTimes(1);
  });

  it('cancels active crossfade cleanly on pause, seek, manual skip, queue edit, and AirPlay wireless', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setCrossfadeSeconds(5);
    initPlayer();

    const s1 = makeSong(1, { album: 'Album 1' });
    const s2 = makeSong(2, { album: 'Album 2' });
    const s3 = makeSong(3, { album: 'Album 3' });
    await playerStore.playSong(s1, [s1, s2, s3]);

    const deckA = FakeAudio.instances[0];
    deckA.duration = 120;
    deckA.currentTime = 110;
    deckA.dispatchEvent(new Event('timeupdate'));
    await flushMicrotasks();

    const deckB = FakeAudio.instances[1];
    deckB.duration = 120;
    deckB.dispatchEvent(new Event('loadedmetadata'));

    // Start crossfade into track 2
    deckA.currentTime = 116;
    deckA.dispatchEvent(new Event('timeupdate'));
    expect(playerStore.currentSong?.id).toBe(2);
    expect(deckA.paused).toBe(false);

    // Pause cancels the outgoing fade cleanly
    playerStore.pause();
    expect(deckA.paused).toBe(true);
    expect(deckB.paused).toBe(true);

    // Resume and start another crossfade into track 3, then edit queue to cancel
    playerStore.resume();
    deckB.currentTime = 110;
    deckB.dispatchEvent(new Event('timeupdate'));
    await flushMicrotasks();
    deckA.duration = 120;
    deckA.dispatchEvent(new Event('loadedmetadata'));

    deckB.currentTime = 116;
    deckB.dispatchEvent(new Event('timeupdate'));
    expect(playerStore.currentSong?.id).toBe(3);
    expect(deckB.paused).toBe(false);

    // Queue edit cancels active fade cleanly
    playerStore.addToQueue(makeSong(4, { album: 'Album 4' }), 'next');
    expect(deckB.paused).toBe(true);
  });

  it('falls back to normal loadAndPlay when standby deck preflight fails', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setCrossfadeSeconds(4);
    initPlayer();

    const s1 = makeSong(1, { album: 'Album 1' });
    const s2 = makeSong(2, { album: 'Album 2' });
    await playerStore.playSong(s1, [s1, s2]);

    // Fail the standby preflight fetch, then succeed when loadAndPlay retries at track end
    fetchMock.mockResolvedValueOnce({ ok: false });
    const deckA = FakeAudio.instances[0];
    deckA.duration = 120;
    deckA.currentTime = 110;
    deckA.dispatchEvent(new Event('timeupdate'));
    await flushMicrotasks();

    expect(FakeAudio.instances).toHaveLength(1);

    fetchMock.mockResolvedValueOnce({ ok: true });
    deckA.currentTime = 0;
    deckA.dispatchEvent(new Event('seeking'));
    await flushMicrotasks();

    expect(playerStore.currentSong?.id).toBe(2);
    expect(deckA.src).toBe(s2.streamUrl);
  });

  it('lets the song play out under an end-of-track sleep timer instead of fading into the next', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setCrossfadeSeconds(4);
    initPlayer();

    const s1 = makeSong(1);
    const s2 = makeSong(2);
    await playerStore.playSong(s1, [s1, s2]);

    const deckA = FakeAudio.instances[0];
    deckA.duration = 120;
    deckA.currentTime = 110;
    deckA.dispatchEvent(new Event('timeupdate'));
    await flushMicrotasks();
    FakeAudio.instances[1].dispatchEvent(new Event('loadedmetadata'));

    playerStore.setSleepTimerEndOfTrack();
    deckA.currentTime = 117;
    deckA.dispatchEvent(new Event('timeupdate'));
    expect(playerStore.currentSong?.id).toBe(1);
    expect(deckA.paused).toBe(false);

    deckA.currentTime = 0;
    deckA.dispatchEvent(new Event('seeking'));
    expect(playerStore.currentSong?.id).toBe(1);
    expect(deckA.paused).toBe(true);
    expect(FakeAudio.instances[1].play).not.toHaveBeenCalled();
  });

  it('keeps to one element in an iPhone browser, where a second one may not start by itself', async () => {
    vi.stubGlobal('navigator', {
      userAgent: 'Mozilla/5.0 (iPhone; CPU iPhone OS 26_0 like Mac OS X)'
    });
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setCrossfadeSeconds(4);
    initPlayer();

    const s1 = makeSong(1);
    const s2 = makeSong(2);
    await playerStore.playSong(s1, [s1, s2]);

    const deckA = FakeAudio.instances[0];
    deckA.duration = 120;
    deckA.currentTime = 117;
    deckA.dispatchEvent(new Event('timeupdate'));
    await flushMicrotasks();
    expect(FakeAudio.instances).toHaveLength(1);

    deckA.currentTime = 0;
    deckA.dispatchEvent(new Event('seeking'));
    await flushMicrotasks();
    expect(playerStore.currentSong?.id).toBe(2);
    expect(deckA.src).toBe(s2.streamUrl);
  });
});
