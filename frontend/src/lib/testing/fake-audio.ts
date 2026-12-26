// The stand-ins the player suites share: the audio element, a library song and the sync store.
import { vi } from 'vitest';
import type {
  PlaybackSyncHooks,
  PlayerRemote,
  PlayerSong,
  PlayOutcome
} from '#lib/stores/player.svelte.ts';

export class FakeAudio extends EventTarget {
  static instances: FakeAudio[] = [];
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
  seeking = false;
  readyState = 0;
  play = vi.fn(async () => {
    this.paused = false;
  });
  pause = vi.fn(() => {
    this.paused = true;
  });
  load = vi.fn();
  setAttribute = vi.fn();
  removeAttribute = vi.fn();
  error: { code: number } | null = null;
  /** Every type playable unless a test says otherwise, like a desktop Chrome. */
  canPlayType = vi.fn((_type: string) => 'maybe');

  /** The element failing its load the way a browser reports it: `error` set, then the event. */
  fail(code: number) {
    this.error = { code };
    this.dispatchEvent(new Event('error'));
  }

  /** Audio flowing from `position`, as the element reports it. */
  playFrom(position: number) {
    this.readyState = 4;
    this.currentTime = position;
    this.dispatchEvent(new Event('playing'));
    this.dispatchEvent(new Event('timeupdate'));
  }

  /** The song reaching its end with `loop` set: the element seeks itself back to the start. */
  loopToStart() {
    this.currentTime = 0;
    this.dispatchEvent(new Event('seeking'));
  }

  constructor() {
    super();
    FakeAudio.instances.push(this);
  }
}

export const playerSong = (id: number): PlayerSong => ({
  id,
  title: `Track ${id}`,
  artist: 'Artist',
  streamUrl: `/api/mh/songs/${id}/stream`
});

/** The sync hooks another device's session hands the player; inactive unless overridden. */
export function fakeSync(overrides: Partial<PlayerRemote> = {}, outcome: PlayOutcome = 'played') {
  const remote = {
    active: false,
    heldByReachableDevice: true,
    song: playerSong(9) as PlayerSong | null,
    isPlaying: true,
    currentTime: 42,
    duration: 180,
    hasNext: true,
    pause: vi.fn(),
    resume: vi.fn(),
    next: vi.fn(),
    previous: vi.fn(),
    seek: vi.fn(),
    ...overrides
  };
  return {
    remote,
    playIntent: vi.fn(),
    changed: vi.fn(),
    restoreGate: vi.fn(async () => true),
    playHere: vi.fn(() => Promise.resolve(outcome))
  } satisfies PlaybackSyncHooks;
}
