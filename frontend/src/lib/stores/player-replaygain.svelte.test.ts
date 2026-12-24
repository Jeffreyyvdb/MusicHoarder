import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PlayerSong } from './player.svelte';
import { dbToLinear } from '#lib/audio/replay-gain.ts';

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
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
  src = '';
  preload = '';
  volume = 1;
  defaultPlaybackRate = 1;
  playbackRate = 1;
  preservesPitch = true;
  currentTime = 0;
  duration = 200;
  paused = true;
  loop = false;
  seeking = false;
  readyState = 4;
  play = vi.fn(async () => {
    this.paused = false;
  });
  pause = vi.fn(() => {
    this.paused = true;
  });
  load = vi.fn();
  setAttribute = vi.fn();
  removeAttribute = vi.fn();
  webkitCurrentPlaybackTargetIsWireless = false;
  error: { code: number } | null = null;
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
  state: AudioContextState = 'suspended';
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
  album: 'Album A',
  streamUrl: `/api/mh/songs/${id}/stream`,
  coverUrl: `/api/mh/songs/${id}/cover`,
  ...overrides
});

describe('playerStore Web Audio ReplayGain integration', () => {
  beforeEach(() => {
    vi.resetModules();
    FakeAudio.instances = [];
    FakeAudioContext.instances = [];
    vi.stubGlobal('Audio', FakeAudio);
    vi.stubGlobal('document', { hidden: false });
    vi.stubGlobal('navigator', {});
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => ({ ok: true }))
    );
    vi.stubGlobal('window', {
      localStorage: createMemoryStorage(),
      AudioContext: FakeAudioContext
    });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('applies per-track gain via Web Audio GainNode and updates live without restarting or losing seek position', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setEnabled(true);
    playbackSettingsStore.setMode('track');

    initPlayer();
    const loudTrack = makeSong(1, {
      replayGainTrackGain: -9.0,
      replayGainTrackPeak: 0.99,
      replayGainAlbumGain: -6.0,
      replayGainAlbumPeak: 1.0
    });

    await playerStore.playSong(loudTrack, [loudTrack]);

    const el = FakeAudio.instances[0];
    const ctx = FakeAudioContext.instances[0];
    expect(ctx).toBeDefined();
    expect(ctx.resume).toHaveBeenCalled();

    const gainNode = ctx.gainNodes[0];
    expect(gainNode.gain.value).toBeCloseTo(dbToLinear(-9.0), 5);
    expect(el.volume).toBe(1);

    // Advance playback position, then switch normalization settings live
    el.currentTime = 42.5;
    const playCallsBefore = el.play.mock.calls.length;
    const srcBefore = el.src;

    playbackSettingsStore.setMode('album');
    expect(gainNode.gain.value).toBeCloseTo(dbToLinear(-6.0), 5);
    expect(el.currentTime).toBe(42.5);
    expect(el.src).toBe(srcBefore);
    expect(el.play.mock.calls.length).toBe(playCallsBefore);

    // Disabling normalization restores unity gain immediately without restarting
    playbackSettingsStore.setEnabled(false);
    expect(gainNode.gain.value).toBe(1);
    expect(el.currentTime).toBe(42.5);
    expect(el.play.mock.calls.length).toBe(playCallsBefore);
  });

  it('applies anti-clipping peak limiting on quiet tracks and lifts it when preventClipping is disabled', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setEnabled(true);
    playbackSettingsStore.setMode('track');
    playbackSettingsStore.setPreventClipping(true);

    initPlayer();
    const quietTrack = makeSong(2, {
      replayGainTrackGain: 6.0,
      replayGainTrackPeak: 0.8
    });

    await playerStore.playSong(quietTrack, [quietTrack]);

    const gainNode = FakeAudioContext.instances[0].gainNodes[0];
    expect(gainNode.gain.value).toBeCloseTo(1.25, 5);

    playbackSettingsStore.setPreventClipping(false);
    expect(gainNode.gain.value).toBeCloseTo(dbToLinear(6.0), 5);
  });

  it('outputs unity track gain and resumes a suspended AudioContext when AirPlay becomes wireless', async () => {
    vi.stubGlobal('window', {
      localStorage: createMemoryStorage(),
      AudioContext: FakeAudioContext,
      WebKitPlaybackTargetAvailabilityEvent: class {}
    });

    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setEnabled(true);
    playbackSettingsStore.setMode('track');

    initPlayer();
    playerStore.setVolume(0.7);
    const loudTrack = makeSong(3, {
      replayGainTrackGain: -9.0,
      replayGainTrackPeak: 0.99
    });

    await playerStore.playSong(loudTrack, [loudTrack]);

    const el = FakeAudio.instances[0];
    const ctx = FakeAudioContext.instances[0];
    const gainNode = ctx.gainNodes[0];
    expect(gainNode.gain.value).toBeCloseTo(0.7 * dbToLinear(-9.0), 5);

    // Simulate AirPlay wireless route activation while AudioContext is suspended
    ctx.state = 'suspended';
    ctx.resume.mockClear();
    const playCallsBefore = el.play.mock.calls.length;
    const srcBefore = el.src;

    el.webkitCurrentPlaybackTargetIsWireless = true;
    el.dispatchEvent(new Event('webkitcurrentplaybacktargetiswirelesschanged'));

    expect(gainNode.gain.value).toBeCloseTo(0.7, 5);
    expect(el.volume).toBe(1);
    expect(ctx.resume).toHaveBeenCalledTimes(1);
    expect(el.src).toBe(srcBefore);
    expect(el.play.mock.calls.length).toBe(playCallsBefore);

    // Leaving AirPlay restores normalized gain without recreating the audio element
    el.webkitCurrentPlaybackTargetIsWireless = false;
    el.dispatchEvent(new Event('webkitcurrentplaybacktargetiswirelesschanged'));
    expect(gainNode.gain.value).toBeCloseTo(0.7 * dbToLinear(-9.0), 5);
  });
});
