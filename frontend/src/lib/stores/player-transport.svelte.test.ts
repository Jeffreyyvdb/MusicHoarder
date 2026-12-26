import * as fc from 'fast-check';
import { beforeEach, describe, expect, it, vi } from 'vitest';

import { SLEEP_GAP_MS, WAKE_GUARD_MS } from '#lib/wake-guard.ts';

/**
 * The player store owns a real `new Audio()` and the OS Media Session, neither of which exists
 * under node. Both are faked here with just enough surface for the transport rules: the element
 * keeps `currentTime` and answers play/pause, and the Media Session records the handlers the store
 * registers so a test can see which OS buttons are live. SvelteKit and the app modules the store
 * imports are mocked; each test gets a fresh store (vi.resetModules + a dynamic import).
 */

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({
  toast: Object.assign(vi.fn(), { error: vi.fn(), success: vi.fn(), info: vi.fn() })
}));
vi.mock('#lib/api-client.ts', () => ({
  fetchRadio: vi.fn(async () => []),
  reportSongPlayed: vi.fn(async () => {})
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));

class FakeAudio {
  src = '';
  currentTime = 0;
  duration = 200;
  paused = true;
  volume = 1;
  playbackRate = 1;
  defaultPlaybackRate = 1;
  preservesPitch = true;
  loop = false;
  preload = '';
  readyState = 4;
  private listeners = new Map<string, ((e: Event) => void)[]>();
  addEventListener(type: string, fn: (e: Event) => void) {
    this.listeners.set(type, [...(this.listeners.get(type) ?? []), fn]);
  }
  emit(type: string) {
    for (const fn of this.listeners.get(type) ?? []) fn(new Event(type));
  }
  setAttribute() {}
  removeAttribute() {}
  load() {}
  play() {
    this.paused = false;
    return Promise.resolve();
  }
  pause() {
    this.paused = true;
  }
}

let audio: FakeAudio;
let handlers: Map<string, unknown>;

beforeEach(() => {
  vi.resetModules();
  handlers = new Map();
  vi.stubGlobal(
    'Audio',
    class extends FakeAudio {
      constructor() {
        super();
        audio = this; // eslint-disable-line @typescript-eslint/no-this-alias
      }
    }
  );
  vi.stubGlobal('MediaMetadata', class {});
  vi.stubGlobal('navigator', {
    mediaSession: {
      metadata: null,
      playbackState: 'none',
      setActionHandler: (action: string, handler: unknown) => handlers.set(action, handler),
      setPositionState: () => {}
    }
  });
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => ({ ok: true }))
  );
  // A visible page: loadAndPlay only skips its pre-flight fetch while hidden, and the hidden-page
  // hand-off has its own suite (player.svelte.test.ts).
  vi.stubGlobal('document', { hidden: false });
  vi.stubGlobal('requestAnimationFrame', () => 0);
  vi.stubGlobal('cancelAnimationFrame', () => {});
});

const song = (id: number) => ({
  id,
  title: `Song ${id}`,
  artist: 'Artist',
  streamUrl: `/stream/${id}`
});
const QUEUE = [song(1), song(2), song(3)];

async function freshStore() {
  const { playerStore } = await import('./player.svelte');
  return playerStore;
}

/** Let loadAndPlay's awaited range probe settle. */
const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

describe('previewStep', () => {
  it('previews the live queue, including a Play next insertion, without starting it', async () => {
    const player = await freshStore();
    await player.startQueue(QUEUE, 1);
    expect(player.previewStep('next')?.id).toBe(3);
    player.addToQueue(song(4), 'next');
    expect(player.previewStep('next')?.id).toBe(4);
    expect(player.currentSong?.id).toBe(2);
    player.playNext();
    await settle();
    expect(player.currentSong?.id).toBe(4);
    expect(player.previewStep('previous')?.id).toBe(2);
    expect(player.previewStep('next')?.id).toBe(3);
  });

  it('shows no adjacent song for a restart or an empty tail', async () => {
    const player = await freshStore();
    await player.startQueue(QUEUE);
    expect(player.previewStep('previous')).toBeNull();
    await player.startQueue(QUEUE, 2);
    expect(player.previewStep('next')).toBeNull();
    audio.currentTime = 3;
    expect(player.previewStep('previous')?.id).toBe(2);
    audio.currentTime = 3.1;
    expect(player.previewStep('previous')).toBeNull();
  });
});

describe('Media Session previoustrack', () => {
  it('stays registered at the head of the queue, where it restarts the track', async () => {
    const player = await freshStore();
    await player.playSong(QUEUE[0], QUEUE, 0);
    const previous = handlers.get('previoustrack');
    expect(typeof previous).toBe('function');
    audio.currentTime = 10;
    (previous as () => void)();
    expect(audio.currentTime).toBe(0);
    expect(player.currentSong?.id).toBe(1);
  });
});

describe('startQueue', () => {
  it('keeps the playback source while advancing and replaces it when another list starts', async () => {
    const player = await freshStore();
    const source = { label: 'Liked Songs', href: '/playlists/7' };
    await player.startQueue(QUEUE, 0, { source });
    expect(player.playbackSource).toEqual(source);

    player.playNext();
    await settle();
    expect(player.currentSong?.id).toBe(2);
    expect(player.playbackSource).toEqual(source);

    const album = { label: 'Album', href: '/library?album=album' };
    await player.startQueue(QUEUE, 1, { source: album });
    expect(player.playbackSource).toEqual(album);

    await player.startQueue(QUEUE, 1);
    expect(player.playbackSource).toBeNull();
  });

  it('never pauses the song that is already playing', async () => {
    const player = await freshStore();
    await player.startQueue(QUEUE, 0);
    audio.currentTime = 42;
    await player.startQueue(QUEUE, 0);
    expect(audio.paused).toBe(false);
    // Kept playing where it was rather than restarting.
    expect(audio.currentTime).toBe(42);
    expect(player.currentSong?.id).toBe(1);
  });

  it('resumes the loaded song when it is paused', async () => {
    const player = await freshStore();
    await player.startQueue(QUEUE, 2);
    player.pause();
    audio.currentTime = 17;
    await player.startQueue(QUEUE, 2);
    expect(audio.paused).toBe(false);
    expect(audio.currentTime).toBe(17);
  });

  it('re-seeds the queue even when the target is already loaded', async () => {
    const player = await freshStore();
    await player.startQueue([QUEUE[0]], 0);
    expect(player.hasNext).toBe(true); // the station, not a queued track
    await player.startQueue(QUEUE, 0);
    player.playNext();
    await settle();
    expect(player.currentSong?.id).toBe(2);
  });

  it('brings a hidden mini player back even when the song is already playing', async () => {
    const player = await freshStore();
    await player.startQueue(QUEUE, 0);
    player.dismissMiniPlayer();
    expect(player.isMiniPlayerDismissed).toBe(true);
    await player.startQueue(QUEUE, 0);
    expect(audio.paused).toBe(false);
    expect(player.isMiniPlayerDismissed).toBe(false);
  });

  it('differs from playSong, which toggles the loaded song', async () => {
    const player = await freshStore();
    await player.playSong(QUEUE[0], QUEUE, 0);
    await player.playSong(QUEUE[0], QUEUE, 0);
    expect(audio.paused).toBe(true);
  });
});

describe('Media Session play after the computer wakes', () => {
  const MAC_UA =
    'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36';

  /** A Mac, whose monotonic clock stops while it sleeps and whose wall clock does not. */
  function onAMac() {
    const nav = navigator as unknown as Record<string, unknown>;
    vi.stubGlobal('navigator', { ...nav, userAgent: MAC_UA, maxTouchPoints: 0 });
    vi.stubGlobal('window', { addEventListener: () => {}, removeEventListener: () => {} });
    (document as unknown as Record<string, unknown>).addEventListener = () => {};
    let wall = 1_700_000_000_000;
    let mono = 1_000;
    vi.spyOn(Date, 'now').mockImplementation(() => wall);
    vi.spyOn(performance, 'now').mockImplementation(() => mono);
    return {
      sleep: (ms: number) => (wall += ms),
      pass: (ms: number) => {
        wall += ms;
        mono += ms;
      }
    };
  }

  const osPlay = () => (handlers.get('play') as () => void)();

  it('plays on a press a few seconds after the wake', async () => {
    const mac = onAMac();
    const player = await freshStore();
    await player.playSong(QUEUE[0], QUEUE, 0);
    player.pause();
    mac.sleep(40 * 60 * 1000);
    osPlay();
    mac.pass(6_000);
    osPlay();
    await settle();
    expect(audio.paused).toBe(false);
    vi.restoreAllMocks();
  });

  it('an OS play within the guard of any sleep leaves paused music paused, and one with no sleep plays (f50d89cb)', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.boolean(),
        fc.integer({ min: SLEEP_GAP_MS + 1, max: 8 * 60 * 60 * 1000 }),
        fc.integer({ min: 0, max: WAKE_GUARD_MS - 1 }),
        async (slept, gap, sincePause) => {
          vi.resetModules();
          const mac = onAMac();
          const player = await freshStore();
          await player.playSong(QUEUE[0], QUEUE, 0);
          player.pause();
          if (slept) mac.sleep(gap);
          else mac.pass(gap);
          mac.pass(sincePause);
          osPlay();
          await settle();
          expect(audio.paused).toBe(slept);
          vi.restoreAllMocks();
        }
      ),
      { numRuns: 30 }
    );
  });
});

describe('trackStep', () => {
  it('is next once a skip has loaded the following song', async () => {
    const player = await freshStore();
    await player.playSong(QUEUE[0], QUEUE, 0);
    player.playNext();
    expect(player.currentSong?.id).toBe(1);
    await settle();
    expect(player.currentSong?.id).toBe(2);
    expect(player.trackStep).toBe('next');
  });

  it('is previous after stepping back near the start of a song', async () => {
    const player = await freshStore();
    await player.playSong(QUEUE[2], QUEUE, 2);
    audio.currentTime = 1;
    player.playPrevious();
    await settle();
    expect(player.currentSong?.id).toBe(2);
    expect(player.trackStep).toBe('previous');
  });

  it('is a swap when a song is picked rather than stepped to', async () => {
    const player = await freshStore();
    await player.playSong(QUEUE[0], QUEUE, 0);
    player.playNext();
    await settle();
    await player.playSong(QUEUE[0], QUEUE, 0);
    expect(player.currentSong?.id).toBe(1);
    expect(player.trackStep).toBe('swap');
  });
});

describe('repeat mode', () => {
  it('cycles off -> all -> one -> off only while a local queue is loaded', async () => {
    const player = await freshStore();
    expect(player.repeat).toBe('off');
    expect(player.repeatAvailable).toBe(false);
    player.cycleRepeat();
    expect(player.repeat).toBe('off');

    await player.startQueue(QUEUE, 0);
    expect(player.repeatAvailable).toBe(true);
    player.cycleRepeat();
    expect(player.repeat).toBe('all');
    player.cycleRepeat();
    expect(player.repeat).toBe('one');
    player.cycleRepeat();
    expect(player.repeat).toBe('off');
  });

  it('loops the current track in place on Repeat One while keeping manual Next working', async () => {
    const player = await freshStore();
    const { reportSongPlayed } = await import('#lib/api-client.ts');
    const reportMock = vi.mocked(reportSongPlayed);
    await player.startQueue(QUEUE, 0);
    await settle();
    reportMock.mockClear();

    player.cycleRepeat(); // all
    player.cycleRepeat(); // one
    expect(player.repeat).toBe('one');

    // Simulate natural loop back to 0:00 via audio element events.
    audio.emit('playing');
    audio.currentTime = 180;
    audio.emit('timeupdate');
    audio.currentTime = 0;
    audio.emit('seeking');
    await settle();

    expect(player.currentSong?.id).toBe(1);
    expect(audio.paused).toBe(false);
    expect(player.currentTime).toBe(0);
    expect(reportMock).toHaveBeenCalledExactlyOnceWith(1);

    // Manual Next still advances during Repeat One.
    player.playNext();
    await settle();
    expect(player.currentSong?.id).toBe(2);
    expect(player.repeat).toBe('one');
  });

  it('wraps to index 0 at the queue tail on Repeat All without calling radio', async () => {
    const player = await freshStore();
    const { fetchRadio } = await import('#lib/api-client.ts');
    const radioMock = vi.mocked(fetchRadio);
    await player.startQueue(QUEUE, 2);
    await settle();
    radioMock.mockClear();

    player.cycleRepeat(); // all
    expect(player.repeat).toBe('all');
    expect(player.hasNext).toBe(true);
    expect(player.previewStep('next')?.id).toBe(1);

    player.playNext();
    await settle();

    expect(player.currentSong?.id).toBe(1);
    expect(radioMock).not.toHaveBeenCalled();
  });

  it('suppresses radio prefetch while Repeat All or Repeat One is active', async () => {
    const player = await freshStore();
    const { fetchRadio } = await import('#lib/api-client.ts');
    const radioMock = vi.mocked(fetchRadio);
    await player.startQueue(QUEUE, 0);
    await settle();
    radioMock.mockClear();

    player.cycleRepeat(); // all
    player.playNext(); // index 1 -> near tail
    await settle();
    expect(radioMock).not.toHaveBeenCalled();

    player.cycleRepeat(); // one
    player.playNext(); // index 2 -> at tail
    await settle();
    expect(radioMock).not.toHaveBeenCalled();

    // Returning to Repeat Off resumes radio prefetch at the tail.
    player.cycleRepeat(); // off
    await settle();
    expect(radioMock).toHaveBeenCalledTimes(1);
  });

  it('exposes repeatLoop only during Repeat All without altering upNext', async () => {
    const player = await freshStore();
    expect(player.repeatLoop).toEqual([]);

    await player.startQueue(QUEUE, 2);
    await settle();

    // Repeat Off: empty upNext and empty repeatLoop on the last track.
    expect(player.upNext).toEqual([]);
    expect(player.repeatLoop).toEqual([]);

    // Repeat All on the last track: upNext stays empty, repeatLoop has tracks 0..queueIndex-1.
    player.cycleRepeat(); // all
    expect(player.upNext).toEqual([]);
    expect(player.repeatLoop.map((s) => s.id)).toEqual([1, 2]);

    // Repeat One: repeatLoop is empty.
    player.cycleRepeat(); // one
    expect(player.repeatLoop).toEqual([]);

    // Single-track queue under Repeat All projects [currentSong].
    await player.startQueue([QUEUE[0]], 0);
    await settle();
    while (player.repeat !== 'all') player.cycleRepeat();
    expect(player.upNext).toEqual([]);
    expect(player.repeatLoop.map((s) => s.id)).toEqual([1]);
  });

  it('jumps to a wrapped track via skipToRepeatLoop without mutating queuedBlock or shuffle order', async () => {
    const player = await freshStore();
    await player.startQueue(QUEUE, 0);
    await settle();

    // Enable shuffle and add a song by hand, then advance past it to the tail.
    player.toggleShuffle();
    expect(player.shuffle).toBe(true);
    const added = {
      ...QUEUE[0],
      id: 99,
      title: 'Hand Added',
      streamUrl: '/api/songs/99/stream'
    };
    player.addToQueue(added, 'next');
    expect(player.upNextAdded).toBe(1);

    // Enable Repeat All and jump to the last track in the queue.
    player.cycleRepeat(); // all
    player.skipToInQueue(player.upNext.length - 1);
    await settle();
    expect(player.upNext).toEqual([]);
    expect(player.repeatLoop.length).toBe(3);

    // Out-of-bounds indices are ignored.
    const beforeId = player.currentSong?.id;
    for (const index of [-1, player.repeatLoop.length]) {
      player.seek(45);
      player.skipToRepeatLoop(index);
      await settle();
      expect(player.currentSong?.id).toBe(beforeId);
      expect(player.currentTime).toBe(45);
    }

    // Jumping to index 0 plays the first track in the queue and preserves shuffle & queuedBlock.
    const expectedFirstId = player.repeatLoop[0].id;
    player.skipToRepeatLoop(0);
    await settle();
    expect(player.currentSong?.id).toBe(expectedFirstId);
    expect(player.shuffle).toBe(true);
    expect(player.upNextAdded).toBe(1);
    expect(player.upNext[player.upNextAddedFrom]?.id).toBe(99);
    expect(player.repeatLoop).toEqual([]);

    // Turning shuffle off still restores the original unshuffled order cleanly.
    player.toggleShuffle();
    expect(player.shuffle).toBe(false);
    expect(player.upNext.map((s) => s.id)).toEqual([99, 2, 3]);
  });

  it('restarts a single-track queue via skipToRepeatLoop(0) and ignores calls outside Repeat All', async () => {
    const player = await freshStore();
    await player.startQueue([QUEUE[0]], 0);
    await settle();

    // Repeat Off: skipToRepeatLoop is a no-op.
    player.seek(45);
    player.skipToRepeatLoop(0);
    await settle();
    expect(player.currentSong?.id).toBe(1);
    expect(player.currentTime).toBe(45);

    player.cycleRepeat(); // all
    expect(player.repeatLoop.map((s) => s.id)).toEqual([1]);
    player.seek(45);
    player.skipToRepeatLoop(0);
    await settle();
    expect(player.currentSong?.id).toBe(1);
    expect(player.currentTime).toBe(0);
  });
});

describe('sleep timer', () => {
  it('counts down and pauses local playback when the duration expires', async () => {
    vi.useFakeTimers();
    try {
      vi.setSystemTime(new Date('2026-01-01T00:00:00Z'));
      const player = await freshStore();
      await player.startQueue(QUEUE, 0);
      audio.emit('playing');
      expect(audio.paused).toBe(false);
      expect(player.sleepTimerAvailable).toBe(true);
      expect(player.sleepTimerMode).toBe('off');

      player.setSleepTimer(15);
      expect(player.sleepTimerMode).toBe('duration');
      expect(player.sleepTimerRemainingSeconds).toBe(15 * 60);
      expect(player.sleepTimerEndsAt).toBe(Date.now() + 15 * 60_000);

      await vi.advanceTimersByTimeAsync(60_000);
      expect(player.sleepTimerRemainingSeconds).toBe(14 * 60);
      expect(audio.paused).toBe(false);

      await vi.advanceTimersByTimeAsync(14 * 60_000);
      expect(audio.paused).toBe(true);
      expect(player.isPlaying).toBe(false);
      expect(player.sleepTimerMode).toBe('off');
      expect(player.sleepTimerRemainingSeconds).toBe(0);
      expect(player.sleepTimerEndsAt).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it('adjusts remaining minutes with plus/minus steps and clears when adjusted to zero or below', async () => {
    vi.useFakeTimers();
    try {
      vi.setSystemTime(new Date('2026-01-01T00:00:00Z'));
      const player = await freshStore();
      await player.startQueue(QUEUE, 0);
      audio.emit('playing');

      player.setSleepTimer(10);
      expect(player.sleepTimerRemainingSeconds).toBe(600);

      player.adjustSleepTimer(5);
      expect(player.sleepTimerRemainingSeconds).toBe(900);

      player.adjustSleepTimer(-10);
      expect(player.sleepTimerRemainingSeconds).toBe(300);

      // Subtracting to zero or below clears the timer without pausing playback.
      player.adjustSleepTimer(-5);
      expect(player.sleepTimerMode).toBe('off');
      expect(player.sleepTimerEndsAt).toBeNull();
      expect(player.sleepTimerRemainingSeconds).toBe(0);
      expect(audio.paused).toBe(false);

      // Advancing past the old deadline does not pause.
      await vi.advanceTimersByTimeAsync(20 * 60_000);
      expect(audio.paused).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it('cancels an active timer without pausing playback', async () => {
    vi.useFakeTimers();
    try {
      vi.setSystemTime(new Date('2026-01-01T00:00:00Z'));
      const player = await freshStore();
      await player.startQueue(QUEUE, 0);
      audio.emit('playing');

      player.setSleepTimer(5);
      player.cancelSleepTimer();
      expect(player.sleepTimerMode).toBe('off');
      expect(player.sleepTimerEndsAt).toBeNull();
      expect(player.sleepTimerRemainingSeconds).toBe(0);

      await vi.advanceTimersByTimeAsync(10 * 60_000);
      expect(audio.paused).toBe(false);
    } finally {
      vi.useRealTimers();
    }
  });

  it('pauses at end of track without advancing when end_of_track is active', async () => {
    const player = await freshStore();
    await player.startQueue(QUEUE, 0);
    await settle();

    player.setSleepTimerEndOfTrack();
    expect(player.sleepTimerMode).toBe('end_of_track');

    audio.emit('playing');
    audio.currentTime = 180;
    audio.emit('timeupdate');
    audio.currentTime = 0;
    audio.emit('seeking');
    await settle();

    expect(player.currentSong?.id).toBe(1);
    expect(audio.paused).toBe(true);
    expect(player.isPlaying).toBe(false);
    expect(player.sleepTimerMode).toBe('off');
  });

  it('pauses at end of track instead of looping forever when repeatMode is one', async () => {
    const player = await freshStore();
    await player.startQueue(QUEUE, 0);
    await settle();

    player.cycleRepeat(); // all
    player.cycleRepeat(); // one
    expect(player.repeat).toBe('one');

    player.setSleepTimerEndOfTrack();

    audio.emit('playing');
    audio.currentTime = 180;
    audio.emit('timeupdate');
    audio.currentTime = 0;
    audio.emit('seeking');
    await settle();

    expect(player.currentSong?.id).toBe(1);
    expect(audio.paused).toBe(true);
    expect(player.sleepTimerMode).toBe('off');
  });

  it('clears an active sleep timer when playback stops', async () => {
    vi.useFakeTimers();
    try {
      vi.setSystemTime(new Date('2026-01-01T00:00:00Z'));
      const player = await freshStore();
      await player.startQueue(QUEUE, 0);

      player.setSleepTimer(5);
      expect(player.sleepTimerMode).toBe('duration');

      player.stop();
      expect(player.sleepTimerMode).toBe('off');
      expect(player.sleepTimerEndsAt).toBeNull();
      expect(player.sleepTimerRemainingSeconds).toBe(0);
    } finally {
      vi.useRealTimers();
    }
  });
});
