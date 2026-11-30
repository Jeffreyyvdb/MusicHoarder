import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';

/**
 * The row-tap rule (`activateTrack`, via `tapActionFor`), checked against the real player store
 * in every player state a tap can meet: nothing loaded; the row's song loaded and playing, paused,
 * or given up on after its stream failed; another song loaded in each of those. Times two queue
 * positions and three playing seconds. A tap on the loaded song opens Now Playing, never pauses
 * it, never restarts it and never replaces its queue, and resumes it when it was not playing; a
 * tap on any other song plays the row's list from it.
 */

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({
  toast: Object.assign(vi.fn(), { error: vi.fn(), success: vi.fn(), info: vi.fn() })
}));
vi.mock('#lib/api-client.ts', async (importOriginal) => ({
  ...(await importOriginal<object>()),
  coverThumbUrl: () => null,
  fetchRadio: vi.fn(async () => []),
  reportSongPlayed: vi.fn(async () => {}),
  toPlayerSong: vi.fn()
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));
vi.mock('#lib/stores/song-detail.svelte.ts', () => ({ songDetail: { open: vi.fn() } }));

class FakeAudio extends EventTarget {
  static last: FakeAudio;
  src = '';
  preload = '';
  volume = 1;
  defaultPlaybackRate = 1;
  playbackRate = 1;
  preservesPitch = true;
  loop = false;
  duration = 200;
  paused = true;
  readyState = 0;
  currentTime = 0;
  error: { code: number } | null = null;
  pauses = 0;
  play() {
    this.paused = false;
    return Promise.resolve();
  }
  pause() {
    this.pauses++;
    this.paused = true;
  }
  load() {
    this.error = null;
    this.readyState = 0;
    this.currentTime = 0;
  }
  canPlayType() {
    return 'maybe';
  }
  setAttribute() {}
  removeAttribute() {}
  constructor() {
    super();
    FakeAudio.last = this;
  }
}

const song = (id: number): PlayerSong => ({
  id,
  title: `Track ${id}`,
  artist: 'Artist',
  streamUrl: `/api/mh/songs/${id}/stream`
});
const LIST = [1, 2, 3].map(song);

async function flush() {
  for (let k = 0; k < 8; k++) await Promise.resolve();
}

beforeEach(() => {
  vi.resetModules();
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
  vi.stubGlobal('Audio', FakeAudio);
  vi.stubGlobal('document', { hidden: true });
  vi.stubGlobal('navigator', {});
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => ({ ok: true }))
  );
  vi.stubGlobal('requestAnimationFrame', () => 0);
  vi.stubGlobal('cancelAnimationFrame', () => {});
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

type Loaded = 'none' | 'playing' | 'paused' | 'gaveUp';

describe('the row-tap rule', () => {
  it('opens and never pauses or restarts the loaded song; plays any other: every state', async () => {
    const { playerStore, localPlayback, initPlayer } = await import('#lib/stores/player.svelte.ts');
    const { songDetail } = await import('#lib/stores/song-detail.svelte.ts');
    const { activateTrack } = await import('./activate-track.ts');
    initPlayer();
    const cases = (['none', 'playing', 'paused', 'gaveUp'] as Loaded[]).flatMap((loaded) =>
      [0, 2].flatMap((loadedAt) =>
        [0, 2, 75].flatMap((second) =>
          [0, 1, 2].map((tappedAt) => ({ loaded, loadedAt, second, tappedAt }))
        )
      )
    );
    expect(cases).toHaveLength(4 * 2 * 3 * 3);

    async function putInState(loaded: Loaded, loadedAt: number, second: number) {
      vi.clearAllTimers();
      playerStore.stop();
      await flush();
      const audio = FakeAudio.last;
      if (loaded === 'none') return audio;
      await playerStore.playSong(LIST[loadedAt], LIST, loadedAt);
      await flush();
      audio.readyState = 4;
      audio.currentTime = second;
      audio.dispatchEvent(new Event('playing'));
      audio.dispatchEvent(new Event('timeupdate'));
      if (loaded === 'paused') playerStore.pause();
      if (loaded === 'gaveUp') {
        audio.error = { code: 2 };
        audio.dispatchEvent(new Event('error'));
        vi.setSystemTime(Date.now() + 10 * 60_000);
        vi.advanceTimersByTime(1000);
        expect(playerStore.isPlaying, 'the slept-through retry gave up').toBe(false);
      }
      return audio;
    }

    for (const { loaded, loadedAt, second, tappedAt } of cases) {
      const audio = await putInState(loaded, loadedAt, second);
      const before = {
        queue: localPlayback.state()?.queue,
        index: localPlayback.state()?.queueIndex,
        pauses: audio.pauses
      };
      vi.mocked(songDetail.open).mockClear();
      const play = vi.fn(() => void playerStore.startQueue(LIST, tappedAt));
      activateTrack(LIST[tappedAt].id, play);
      await flush();
      const ctx = `loaded=${loaded} at=${loadedAt} second=${second} tapped=${tappedAt}`;
      if (loaded !== 'none' && tappedAt === loadedAt) {
        expect(play, `${ctx}: the loaded song is not started again`).not.toHaveBeenCalled();
        expect(songDetail.open, `${ctx}: Now Playing opens`).toHaveBeenCalledOnce();
        expect(audio.pauses, `${ctx}: never paused`).toBe(before.pauses);
        expect(audio.paused, `${ctx}: playing after the tap`).toBe(false);
        expect(audio.currentTime, `${ctx}: never restarted`).toBe(second);
        expect(localPlayback.state()?.queue, `${ctx}: the queue is kept`).toEqual(before.queue);
        expect(localPlayback.state()?.queueIndex, `${ctx}: and its position`).toBe(before.index);
      } else {
        expect(play, `${ctx}: another song plays the row's list`).toHaveBeenCalledOnce();
        expect(playerStore.currentSong?.id, `${ctx}: from the tapped song`).toBe(LIST[tappedAt].id);
        expect(audio.paused, `${ctx}: playing`).toBe(false);
      }
    }
  });
});
