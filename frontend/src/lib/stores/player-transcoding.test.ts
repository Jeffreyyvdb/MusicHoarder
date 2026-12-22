import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/api-client.ts', () => ({
  coverThumbUrl: () => null,
  fetchRadio: vi.fn(async () => []),
  reportSongPlayed: vi.fn(async () => {}),
  toPlayerSong: vi.fn()
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));

class FakeAudio extends EventTarget {
  src = '';
  preload = '';
  volume = 1;
  defaultPlaybackRate = 1;
  playbackRate = 1;
  preservesPitch = true;
  currentTime = 0;
  duration = NaN;
  paused = true;
  loop = false;
  readyState = 0;
  error: { code: number } | null = null;
  play = async () => {
    this.paused = false;
  };
  pause = () => {
    this.paused = true;
  };
  load = () => {};
  removeAttribute = () => {};
  setAttribute = () => {};
  canPlayType = () => 'maybe';
}

const librarySong: PlayerSong = {
  id: 42,
  title: 'Lossless Track',
  artist: 'Artist',
  streamUrl: '/api/mh/songs/42/stream',
  format: 'flac'
};

const catalogPreview: PlayerSong = {
  id: -101,
  title: 'Catalog Preview',
  artist: 'Artist',
  streamUrl: 'https://cdn.example.com/preview.mp3',
  format: 'mp3',
  catalogId: '101'
};

describe('playerStore stream URLs with cellular/Wi-Fi quality', () => {
  beforeEach(() => {
    vi.stubGlobal('Audio', FakeAudio);
    vi.stubGlobal('document', { hidden: true });
    vi.stubGlobal('navigator', {
      userAgent:
        'Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Mobile Safari/537.36'
    });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('switches between original on Wi-Fi and opus/aac transcode on cellular, never transcoding catalog previews', async () => {
    const { playbackQualityStore } = await import('#lib/stores/playback-quality.svelte.ts');
    const { playerStore } = await import('#lib/stores/player.svelte.ts');

    playbackQualityStore.resetForTest();
    playbackQualityStore.setCellularQuality(192);
    playbackQualityStore.setWifiQuality('original');

    // Wi-Fi: original lossless stream.
    playbackQualityStore.setDetectedNetwork('wifi');
    expect(playerStore.sourceFor(librarySong).url).toBe('/api/mh/songs/42/stream');

    // Cellular on Android/Chrome: opus at 192 kbps.
    playbackQualityStore.setDetectedNetwork('cellular');
    expect(playerStore.sourceFor(librarySong).url).toBe(
      '/api/mh/songs/42/stream?format=opus&bitrate=192'
    );

    // Catalog previews are never transcoded even on cellular.
    expect(playerStore.sourceFor(catalogPreview).url).toBe('https://cdn.example.com/preview.mp3');

    // Cellular on iPhone/Safari: aac at 192 kbps.
    vi.stubGlobal('navigator', {
      userAgent:
        'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1'
    });
    expect(playerStore.sourceFor(librarySong).url).toBe(
      '/api/mh/songs/42/stream?format=aac&bitrate=192'
    );

    // Back to Wi-Fi: restored to original.
    playbackQualityStore.setDetectedNetwork('wifi');
    expect(playerStore.sourceFor(librarySong).url).toBe('/api/mh/songs/42/stream');
  });
});
