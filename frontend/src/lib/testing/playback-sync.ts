import { vi } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';
import type { PlaybackSession } from '#lib/playback-sync/wire.ts';

export class FakeAudio {
  src = '';
  currentTime = 0;
  duration = 200;
  paused = true;
  volume = 1;
  playbackRate = 1;
  defaultPlaybackRate = 1;
  preservesPitch = true;
  preload = '';
  playResult: 'ok' | 'blocked' = 'ok';
  /** Set by a failed source; as on the real element, only a new load clears it (not `paused`). */
  error: { code: number } | null = null;
  readyState = 0;
  loop = false;
  /** `play()` stays unanswered (the stream buffering) until `finishLoading()`. */
  hold = false;
  private waiting: { resolve: () => void; reject: (err: unknown) => void } | null = null;
  private listeners = new Map<string, ((e: Event) => void)[]>();
  addEventListener(type: string, fn: (e: Event) => void) {
    this.listeners.set(type, [...(this.listeners.get(type) ?? []), fn]);
  }
  dispatch(type: string) {
    for (const fn of this.listeners.get(type) ?? []) fn(new Event(type));
  }
  setAttribute() {}
  removeAttribute() {}
  load() {
    this.currentTime = 0;
    this.paused = true;
    this.readyState = 0;
    this.error = null;
  }
  /**
   * The track plays out. The element loops (see the player's `songFinished`), so the end is audio
   * flowing near it and then the jump back to 0:00, never an `ended`.
   */
  end() {
    this.readyState = 4;
    this.currentTime = this.duration - 1;
    this.dispatch('playing');
    this.dispatch('timeupdate');
    this.currentTime = 0;
    this.dispatch('seeking');
  }
  play = vi.fn(() => {
    if (this.playResult === 'blocked') {
      return Promise.reject(new DOMException('no gesture', 'NotAllowedError'));
    }
    this.paused = false;
    this.dispatch('play');
    if (!this.hold) return Promise.resolve();
    return new Promise<void>((resolve, reject) => (this.waiting = { resolve, reject }));
  });
  finishLoading() {
    this.waiting?.resolve();
    this.waiting = null;
  }
  pause() {
    if (this.paused) return;
    this.paused = true;
    // As the real element does: a pause aborts a play() still waiting to start.
    this.waiting?.reject(new DOMException('interrupted by pause()', 'AbortError'));
    this.waiting = null;
    this.dispatch('pause');
  }
}

export const ME = 'tab-mac-0001';
export const PHONE = 'phone-00001';
export const USER = { id: 'u1', email: 'a@example.com', role: 'Admin' as const, displayName: null };

/** Every session the "server" produces is newer than the last, as versions are. */
let version = 0;
const nextVersion = () => ++version;

export function resetPlaybackSyncVersion() {
  version = 0;
}

export function row(id: number): ApiSong {
  return {
    id,
    sourcePath: `/music/${id}.flac`,
    fileName: `${id}.flac`,
    fileSizeBytes: 1,
    title: `Song ${id}`,
    artist: 'Artist',
    durationSeconds: 200
  } as ApiSong;
}

export const song = (id: number) => ({
  id,
  title: `Song ${id}`,
  artist: 'Artist',
  streamUrl: `/api/mh/songs/${id}/stream`
});
export const QUEUE = [song(1), song(2), song(3)];

export function remoteSession(overrides: Partial<PlaybackSession> = {}): PlaybackSession {
  return {
    version: nextVersion(),
    songId: 2,
    title: 'Song 2',
    artist: 'Artist',
    album: null,
    queue: [1, 2, 3],
    queueIndex: 1,
    positionMs: 30_000,
    durationMs: 200_000,
    isPlaying: false,
    playbackRate: 1,
    radioSeedId: 7,
    shuffle: false,
    activeDeviceId: PHONE,
    activeDeviceName: 'Safari on iPhone',
    live: true,
    lastCommandId: null,
    updatedAtUtc: null,
    ...overrides
  };
}

export const phoneDevice = {
  deviceId: PHONE,
  installId: 'install-phone',
  name: 'Safari on iPhone',
  kind: 'phone' as const,
  client: 'web' as const,
  online: true,
  isActive: true
};

export function phoneSends(
  commandId: string,
  command: 'pause' | 'resume' | 'next' | 'previous' | 'seek' | 'transfer',
  positionMs: number | null = null
) {
  return {
    commandId,
    command,
    positionMs,
    fromDeviceId: PHONE,
    fromDeviceName: 'Safari on iPhone'
  };
}
