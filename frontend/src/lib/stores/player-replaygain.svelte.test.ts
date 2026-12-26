import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PlayerSong } from './player.svelte';
import { dbToLinear } from '#lib/audio/replay-gain.ts';
import { FakeAudioContext, LoadedFakeAudio } from '#lib/testing/fake-web-audio.ts';
import { memoryStorage } from '#lib/testing/memory-storage.ts';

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
    LoadedFakeAudio.instances.length = 0;
    FakeAudioContext.instances.length = 0;
    vi.stubGlobal('Audio', LoadedFakeAudio);
    vi.stubGlobal('document', { hidden: false });
    vi.stubGlobal('navigator', {});
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => ({ ok: true }))
    );
    vi.stubGlobal('window', {
      localStorage: memoryStorage(),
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

    const el = LoadedFakeAudio.instances[0];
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
      localStorage: memoryStorage(),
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

    const el = LoadedFakeAudio.instances[0] as LoadedFakeAudio;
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
