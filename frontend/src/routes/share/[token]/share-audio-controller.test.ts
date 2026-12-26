import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  createShareAudioController,
  type ShareAudioTrack
} from './share-audio-controller.svelte.ts';

class FakeAudioElement extends EventTarget {
  src = '';
  preload = '';
  volume = 1;
  playbackRate = 1;
  defaultPlaybackRate = 1;
  preservesPitch = true;
  currentTime = 0;
  duration = 180;
  readyState = 0;
  paused = true;
  error: { code: number } | null = null;
  attributes = new Map<string, string>();
  canPlayTypeImpl: (mediaType: string) => string = () => 'probably';
  playCount = 0;
  pauseCount = 0;
  loadCount = 0;
  airPlayPickerCalls = 0;

  setAttribute(name: string, value: string) {
    this.attributes.set(name, value);
  }

  removeAttribute(name: string) {
    this.attributes.delete(name);
    if (name === 'src') this.src = '';
  }

  canPlayType(mediaType: string): string {
    return this.canPlayTypeImpl(mediaType);
  }

  load() {
    this.loadCount += 1;
    this.dispatchEvent(new Event('loadstart'));
  }

  play(): Promise<void> {
    this.playCount += 1;
    this.paused = false;
    this.dispatchEvent(new Event('playing'));
    return Promise.resolve();
  }

  pause() {
    this.pauseCount += 1;
    this.paused = true;
    this.dispatchEvent(new Event('pause'));
  }

  webkitShowPlaybackTargetPicker() {
    this.airPlayPickerCalls += 1;
  }

  emitMetadata(duration = 180) {
    this.duration = duration;
    this.readyState = 1;
    this.dispatchEvent(new Event('loadedmetadata'));
  }

  emitEnded() {
    this.paused = true;
    this.dispatchEvent(new Event('ended'));
  }

  emitError(code: number) {
    this.error = { code };
    this.dispatchEvent(new Event('error'));
  }
}

function makeTrack(id: number, overrides: Partial<ShareAudioTrack> = {}): ShareAudioTrack {
  return {
    id,
    title: `Track ${id}`,
    artist: 'Test Artist',
    streamUrl: `/api/mh/api/share/tok/songs/${id}/stream`,
    coverUrl: `/api/mh/api/share/tok/songs/${id}/cover`,
    album: 'Test Album',
    format: 'flac',
    durationSeconds: 180,
    ...overrides
  };
}

describe('createShareAudioController', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('plays, pauses, seeks, and applies pre-play startTimeSeconds on loadedmetadata', async () => {
    const audio = new FakeAudioElement();
    const controller = createShareAudioController({
      createAudio: () => audio as unknown as HTMLAudioElement,
      storage: null,
      userAgent: 'test-ua'
    });
    const track = makeTrack(1);

    await controller.playTrack(track, [track], { startTimeSeconds: 42 });
    expect(controller.currentSong?.id).toBe(1);
    expect(controller.isPlaying).toBe(true);
    expect(controller.playbackStatus).toBe('playing');

    audio.emitMetadata(200);
    expect(audio.currentTime).toBe(42);
    expect(controller.duration).toBe(200);

    controller.seek(95);
    expect(audio.currentTime).toBe(95);
    expect(controller.currentTime).toBe(95);

    controller.togglePlay();
    expect(controller.isPlaying).toBe(false);
    expect(controller.playbackStatus).toBe('paused');

    controller.togglePlay();
    expect(controller.isPlaying).toBe(true);

    controller.destroy();
  });

  it('navigates album queue, obeys 3s restart rule on previous, advances on ended, and toggles shuffle', async () => {
    const audio = new FakeAudioElement();
    const controller = createShareAudioController({
      createAudio: () => audio as unknown as HTMLAudioElement,
      storage: null,
      userAgent: 'test-ua'
    });
    const tracks = [makeTrack(1), makeTrack(2), makeTrack(3)];

    await controller.playTrack(tracks[0], tracks);
    audio.emitMetadata(180);
    expect(controller.hasNext).toBe(true);
    expect(controller.upNext.map((t) => t.id)).toEqual([2, 3]);

    // Ended auto-advances to track 2.
    audio.emitEnded();
    expect(controller.currentSong?.id).toBe(2);
    expect(controller.queueIndex).toBe(1);

    // Past 3s: previous restarts track 2 instead of stepping back.
    audio.emitMetadata(180);
    controller.seek(10);
    controller.playPrevious();
    expect(controller.currentSong?.id).toBe(2);
    expect(controller.currentTime).toBe(0);

    // At 0s: previous steps back to track 1.
    controller.playPrevious();
    expect(controller.currentSong?.id).toBe(1);

    // Skip to track 3 via upNext index 1.
    controller.skipToInQueue(1);
    expect(controller.currentSong?.id).toBe(3);
    expect(controller.hasNext).toBe(false);

    // Shuffle and unshuffle round-trip.
    await controller.playTrack(tracks[0], tracks);
    controller.toggleShuffle();
    expect(controller.shuffle).toBe(true);
    expect(controller.currentSong?.id).toBe(1);
    controller.toggleShuffle();
    expect(controller.shuffle).toBe(false);
    expect(controller.upNext.map((t) => t.id)).toEqual([2, 3]);

    controller.destroy();
  });

  it('controls volume, mute, and clamped playback rate', async () => {
    const audio = new FakeAudioElement();
    const controller = createShareAudioController({
      createAudio: () => audio as unknown as HTMLAudioElement,
      storage: null,
      userAgent: 'test-ua'
    });
    const track = makeTrack(1);

    await controller.playTrack(track, [track]);
    controller.setVolume(0.6);
    expect(controller.volume).toBe(0.6);
    expect(audio.volume).toBe(0.6);

    controller.toggleMute();
    expect(controller.volume).toBe(0);
    controller.toggleMute();
    expect(controller.volume).toBe(0.6);

    controller.setPlaybackRate(1.5);
    expect(controller.playbackRate).toBe(1.5);
    expect(audio.playbackRate).toBe(1.5);
    expect(audio.defaultPlaybackRate).toBe(1.5);

    controller.setPlaybackRate(5);
    expect(controller.playbackRate).toBe(2);

    controller.destroy();
  });

  it('pauses from the play button while the track is still buffering', async () => {
    const audio = new FakeAudioElement();
    audio.play = () => new Promise<void>(() => {}); // the browser is still waiting for data
    const controller = createShareAudioController({
      createAudio: () => audio as unknown as HTMLAudioElement,
      storage: null,
      userAgent: 'test-ua'
    });
    void controller.playTrack(makeTrack(1), [makeTrack(1)]);
    expect(controller.isPlaying).toBe(false);

    controller.togglePlay();
    expect(audio.pauseCount).toBeGreaterThan(0);
    expect(controller.playbackStatus).toBe('paused');
    controller.destroy();
  });

  it('keeps the failed state when the pending play() rejects after the error', async () => {
    const audio = new FakeAudioElement();
    const rejects: ((reason: unknown) => void)[] = [];
    audio.play = () => new Promise<void>((_, reject) => rejects.push(reject));
    const controller = createShareAudioController({
      createAudio: () => audio as unknown as HTMLAudioElement,
      storage: null,
      userAgent: 'test-ua'
    });
    const playing = controller.playTrack(makeTrack(1, { format: 'wav' }), [
      makeTrack(1, { format: 'wav' })
    ]);
    audio.emitError(4);
    if (controller.playbackStatus !== 'failed') audio.emitError(4);
    expect(controller.playbackStatus).toBe('failed');
    for (const reject of rejects) reject(new DOMException('no source', 'NotSupportedError'));
    await playing;
    expect(controller.playbackStatus).toBe('failed');
    controller.destroy();
  });

  it('falls back to converted WAV stream when format is unsupported or decode fails', async () => {
    const audio = new FakeAudioElement();
    audio.canPlayTypeImpl = (type) => (type.includes('wma') ? '' : 'probably');

    const controller = createShareAudioController({
      createAudio: () => audio as unknown as HTMLAudioElement,
      storage: null,
      userAgent: 'test-ua'
    });

    // Proactive conversion via canPlayType === ''.
    const wmaTrack = makeTrack(1, { format: 'wma' });
    await controller.playTrack(wmaTrack, [wmaTrack]);
    expect(audio.src).toBe('/api/mh/api/share/tok/songs/1/stream?format=wav');

    // Reactive fallback on MEDIA_ERR_DECODE (3).
    const opusTrack = makeTrack(2, { format: 'opus' });
    await controller.playTrack(opusTrack, [opusTrack]);
    expect(audio.src).toBe('/api/mh/api/share/tok/songs/2/stream');
    audio.emitError(3);
    expect(audio.src).toBe('/api/mh/api/share/tok/songs/2/stream?format=wav');

    controller.destroy();
  });
});
