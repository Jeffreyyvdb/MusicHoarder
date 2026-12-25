import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PlayerSong } from './player.svelte';
import {
  computeEqualizerHeadroomLinear,
  EQUALIZER_BANDS,
  EQUALIZER_PEAKING_Q,
  getPresetBands
} from '#lib/audio/equalizer.ts';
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

class FakeBiquadFilterNode {
  type: BiquadFilterType = 'peaking';
  frequency = { value: 350 };
  Q = { value: 1 };
  gain = { value: 0 };
  connectedTo: unknown[] = [];
  connect(dest: unknown) {
    this.connectedTo.push(dest);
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
  biquadFilters: FakeBiquadFilterNode[] = [];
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
  createBiquadFilter = vi.fn(() => {
    const node = new FakeBiquadFilterNode();
    this.biquadFilters.push(node);
    return node;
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

describe('playerStore Web Audio 10-band equalizer integration', () => {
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
      AudioContext: FakeAudioContext,
      WebKitPlaybackTargetAvailabilityEvent: class {}
    });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('chains 10 ISO BiquadFilterNodes between source and GainNode and updates live without restarting playback', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setEqualizerEnabled(true);
    playbackSettingsStore.setEqualizerPreset('bass-boost');

    initPlayer();
    const song = makeSong(1);
    await playerStore.playSong(song, [song]);

    const el = FakeAudio.instances[0];
    const ctx = FakeAudioContext.instances[0];
    expect(ctx).toBeDefined();
    expect(ctx.biquadFilters).toHaveLength(10);

    // Verify filter topology and chaining: source -> f0 -> ... -> f9 -> gainNode -> destination
    expect(ctx.sources[0].connectedTo).toEqual([ctx.biquadFilters[0]]);
    for (let i = 0; i < 10; i++) {
      const f = ctx.biquadFilters[i];
      expect(f.type).toBe(EQUALIZER_BANDS[i].filterType);
      expect(f.frequency.value).toBe(EQUALIZER_BANDS[i].frequency);
      if (EQUALIZER_BANDS[i].filterType === 'peaking') {
        expect(f.Q.value).toBeCloseTo(EQUALIZER_PEAKING_Q, 5);
      }
      if (i < 9) {
        expect(f.connectedTo).toEqual([ctx.biquadFilters[i + 1]]);
      } else {
        expect(f.connectedTo).toEqual([ctx.gainNodes[0]]);
      }
    }
    expect(ctx.gainNodes[0].connectedTo).toEqual([ctx.destination]);

    const bassBands = getPresetBands('bass-boost');
    expect(ctx.biquadFilters.map((f) => f.gain.value)).toEqual(bassBands);
    expect(ctx.gainNodes[0].gain.value).toBeCloseTo(
      computeEqualizerHeadroomLinear(bassBands, true),
      5
    );

    // Drag a band mid-playback: updates filter gain and headroom without restarting
    el.currentTime = 33.2;
    const playCallsBefore = el.play.mock.calls.length;
    const srcBefore = el.src;

    playbackSettingsStore.setEqualizerBand(5, 9.5);
    expect(ctx.biquadFilters[5].gain.value).toBe(9.5);
    expect(ctx.gainNodes[0].gain.value).toBeCloseTo(dbToLinear(-9.5), 5);
    expect(el.currentTime).toBe(33.2);
    expect(el.src).toBe(srcBefore);
    expect(el.play.mock.calls.length).toBe(playCallsBefore);

    // Reset to Flat zeroes all 10 filters and restores unity headroom
    playbackSettingsStore.resetEqualizer();
    expect(ctx.biquadFilters.every((f) => f.gain.value === 0)).toBe(true);
    expect(ctx.gainNodes[0].gain.value).toBeCloseTo(1, 5);

    // Re-apply preset then disable EQ: zeroes filters without recreating AudioElement
    playbackSettingsStore.setEqualizerPreset('rock');
    expect(ctx.biquadFilters[0].gain.value).toBe(4);
    playbackSettingsStore.setEqualizerEnabled(false);
    expect(ctx.biquadFilters.every((f) => f.gain.value === 0)).toBe(true);
    expect(ctx.gainNodes[0].gain.value).toBeCloseTo(1, 5);
    expect(FakeAudio.instances).toHaveLength(1);
  });

  it('combines equalizer headroom attenuation with ReplayGain boost to prevent clipping', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setEnabled(true);
    playbackSettingsStore.setMode('track');
    playbackSettingsStore.setPreventClipping(false);
    playbackSettingsStore.setEqualizerEnabled(true);
    playbackSettingsStore.setEqualizerPreset('bass-boost'); // max boost +6 dB

    initPlayer();
    const quietSong = makeSong(2, { replayGainTrackGain: 4.0, replayGainTrackPeak: 0.5 });
    await playerStore.playSong(quietSong, [quietSong]);

    const gainNode = FakeAudioContext.instances[0].gainNodes[0];
    // +4 dB ReplayGain * -6 dB EQ headroom = -2 dB net linear gain
    expect(gainNode.gain.value).toBeCloseTo(dbToLinear(4.0) * dbToLinear(-6.0), 5);
  });

  it('bypasses equalizer filters cleanly during AirPlay wireless playback and restores on exit', async () => {
    const { playbackSettingsStore } = await import('./playback-settings.svelte');
    const { playerStore, initPlayer } = await import('./player.svelte');

    playbackSettingsStore.resetForTest();
    playbackSettingsStore.setEqualizerEnabled(true);
    playbackSettingsStore.setEqualizerPreset('vocal');

    initPlayer();
    const song = makeSong(3);
    await playerStore.playSong(song, [song]);

    const el = FakeAudio.instances[0];
    const ctx = FakeAudioContext.instances[0];
    expect(ctx.biquadFilters[4].gain.value).toBe(4);

    // Enter AirPlay wireless mode
    el.webkitCurrentPlaybackTargetIsWireless = true;
    el.dispatchEvent(new Event('webkitcurrentplaybacktargetiswirelesschanged'));
    expect(ctx.biquadFilters.every((f) => f.gain.value === 0)).toBe(true);
    expect(ctx.gainNodes[0].gain.value).toBeCloseTo(1, 5);

    // Leave AirPlay wireless mode
    el.webkitCurrentPlaybackTargetIsWireless = false;
    el.dispatchEvent(new Event('webkitcurrentplaybacktargetiswirelesschanged'));
    expect(ctx.biquadFilters[4].gain.value).toBe(4);
    expect(ctx.gainNodes[0].gain.value).toBeCloseTo(dbToLinear(-4), 5);
  });
});
