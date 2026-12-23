import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';

const toastMock = vi.hoisted(() => Object.assign(vi.fn(), { error: vi.fn(), warning: vi.fn() }));

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast: toastMock }));
vi.mock('#lib/api-client.ts', () => ({
  coverThumbUrl: () => null,
  fetchRadio: vi.fn(async () => []),
  reportSongPlayed: vi.fn(async () => {}),
  toPlayerSong: vi.fn()
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));

const audios: FakeAudio[] = [];

class FakeAudio extends EventTarget {
  constructor() {
    super();
    audios.push(this);
  }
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

const original = '/api/mh/songs/42/stream';
const opus = `${original}?format=opus&bitrate=192`;
const MEDIA_ERR_SRC_NOT_SUPPORTED = 4;

/** The player with a cap of 192 kbps on cellular and none on Wi-Fi. */
async function loadPlayer() {
  const { playbackQualityStore } = await import('#lib/stores/playback-quality.svelte.ts');
  const { playerStore } = await import('#lib/stores/player.svelte.ts');
  playbackQualityStore.setCellularQuality(192);
  playbackQualityStore.setWifiQuality('original');
  const loadedFrom = async (song: PlayerSong) => {
    await playerStore.playSong(song);
    return audios[0].src;
  };
  return { playbackQualityStore, playerStore, loadedFrom };
}

describe('playback under a quality cap', () => {
  const fetchMock = vi.fn(async () => ({ ok: true }));

  beforeEach(() => {
    vi.resetModules();
    audios.length = 0;
    fetchMock.mockClear();
    toastMock.mockClear();
    toastMock.error.mockClear();
    toastMock.warning.mockClear();
    vi.stubGlobal('Audio', FakeAudio);
    vi.stubGlobal('document', { hidden: true });
    vi.stubGlobal('fetch', fetchMock);
    vi.stubGlobal('navigator', {
      userAgent:
        'Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Mobile Safari/537.36'
    });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('streams the original on Wi-Fi and a transcode on cellular, never one of a catalog preview', async () => {
    const { playbackQualityStore, loadedFrom } = await loadPlayer();

    playbackQualityStore.setDetectedNetwork('wifi');
    expect(await loadedFrom(librarySong)).toBe(original);

    playbackQualityStore.setDetectedNetwork('cellular');
    expect(await loadedFrom({ ...librarySong, id: 43 })).toBe(opus);
    expect(await loadedFrom(catalogPreview)).toBe('https://cdn.example.com/preview.mp3');

    vi.stubGlobal('navigator', {
      userAgent:
        'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1'
    });
    expect(await loadedFrom({ ...librarySong, id: 44 })).toBe(`${original}?format=aac&bitrate=192`);
  });

  it('downloads the original on cellular, and plays a downloaded song from it', async () => {
    const { playbackQualityStore, playerStore, loadedFrom } = await loadPlayer();
    playbackQualityStore.setDetectedNetwork('cellular');

    expect(playerStore.sourceFor(librarySong)).toEqual({ url: original, converted: false });

    playerStore.setDownloadedCheck((id) => id === librarySong.id);
    expect(await loadedFrom(librarySong)).toBe(original);
  });

  it('falls back to the original when the transcode fails, and does not blame the format', async () => {
    const { playbackQualityStore, playerStore, loadedFrom } = await loadPlayer();
    playbackQualityStore.setDetectedNetwork('cellular');
    expect(await loadedFrom(librarySong)).toBe(opus);

    const audio = audios[0];
    audio.error = { code: MEDIA_ERR_SRC_NOT_SUPPORTED };
    audio.dispatchEvent(new Event('error'));
    expect(audio.src).toBe(original);

    audio.error = null;
    audio.dispatchEvent(new Event('loadedmetadata'));
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(playerStore.sourceFor(librarySong)).toEqual({ url: original, converted: false });
  });

  it('warns once per cellular session on transcode fallback and resets after a transcoded stream plays or quality changes', async () => {
    const { playbackQualityStore, loadedFrom } = await loadPlayer();
    playbackQualityStore.setDetectedNetwork('cellular');

    expect(await loadedFrom(librarySong)).toBe(opus);
    const audio = audios[0];
    audio.error = { code: MEDIA_ERR_SRC_NOT_SUPPORTED };
    audio.dispatchEvent(new Event('error'));
    expect(audio.src).toBe(original);
    expect(toastMock.warning).toHaveBeenCalledExactlyOnceWith(
      'Streaming original quality',
      expect.objectContaining({
        id: 'transcode-fallback',
        description: expect.stringContaining('mobile data')
      })
    );

    // Consecutive fallback in the same cellular session is throttled.
    const secondSong = { ...librarySong, id: 43, streamUrl: '/api/mh/songs/43/stream' };
    expect(await loadedFrom(secondSong)).toBe('/api/mh/songs/43/stream?format=opus&bitrate=192');
    audio.error = { code: MEDIA_ERR_SRC_NOT_SUPPORTED };
    audio.dispatchEvent(new Event('error'));
    expect(audio.src).toBe('/api/mh/songs/43/stream');
    expect(toastMock.warning).toHaveBeenCalledTimes(1);

    // Playing a transcoded stream resets the throttle so a later fallback warns again.
    const thirdSong = { ...librarySong, id: 44, streamUrl: '/api/mh/songs/44/stream' };
    expect(await loadedFrom(thirdSong)).toBe('/api/mh/songs/44/stream?format=opus&bitrate=192');
    audio.error = null;
    audio.dispatchEvent(new Event('playing'));

    const fourthSong = { ...librarySong, id: 45, streamUrl: '/api/mh/songs/45/stream' };
    expect(await loadedFrom(fourthSong)).toBe('/api/mh/songs/45/stream?format=opus&bitrate=192');
    audio.error = { code: MEDIA_ERR_SRC_NOT_SUPPORTED };
    audio.dispatchEvent(new Event('error'));
    expect(toastMock.warning).toHaveBeenCalledTimes(2);

    // Changing quality settings also resets the throttle.
    playbackQualityStore.setCellularQuality(128);
    const fifthSong = { ...librarySong, id: 46, streamUrl: '/api/mh/songs/46/stream' };
    expect(await loadedFrom(fifthSong)).toBe('/api/mh/songs/46/stream?format=opus&bitrate=128');
    audio.error = { code: MEDIA_ERR_SRC_NOT_SUPPORTED };
    audio.dispatchEvent(new Event('error'));
    expect(toastMock.warning).toHaveBeenCalledTimes(3);
  });

  it('warns on cellular override when network kind is unknown, and stays silent on Wi-Fi or format conversion fallback', async () => {
    const { playbackQualityStore, loadedFrom } = await loadPlayer();

    // Wi-Fi capped playback fallback should stay silent.
    playbackQualityStore.setDetectedNetwork('wifi');
    playbackQualityStore.setWifiQuality(192);
    expect(await loadedFrom(librarySong)).toBe(opus);
    const audio = audios[0];
    audio.error = { code: MEDIA_ERR_SRC_NOT_SUPPORTED };
    audio.dispatchEvent(new Event('error'));
    expect(audio.src).toBe(original);
    expect(toastMock.warning).not.toHaveBeenCalled();

    // Non-transcoded format conversion fallback on cellular should stay silent.
    playbackQualityStore.setDetectedNetwork('cellular');
    playbackQualityStore.setCellularQuality('original');
    const opusSong = {
      ...librarySong,
      id: 47,
      streamUrl: '/api/mh/songs/47/stream',
      format: 'opus'
    };
    expect(await loadedFrom(opusSong)).toBe('/api/mh/songs/47/stream');
    audio.error = { code: MEDIA_ERR_SRC_NOT_SUPPORTED };
    audio.dispatchEvent(new Event('error'));
    expect(audio.src).toBe('/api/mh/songs/47/stream?format=wav');
    expect(toastMock.warning).not.toHaveBeenCalled();

    // Unknown network with cellularOverride enabled counts as cellular and warns.
    playbackQualityStore.setDetectedNetwork('unknown');
    playbackQualityStore.setCellularQuality(192);
    playbackQualityStore.setCellularOverride(true);
    const overrideSong = { ...librarySong, id: 48, streamUrl: '/api/mh/songs/48/stream' };
    expect(await loadedFrom(overrideSong)).toBe('/api/mh/songs/48/stream?format=opus&bitrate=192');
    audio.error = { code: MEDIA_ERR_SRC_NOT_SUPPORTED };
    audio.dispatchEvent(new Event('error'));
    expect(audio.src).toBe('/api/mh/songs/48/stream');
    expect(toastMock.warning).toHaveBeenCalledTimes(1);
  });
});
