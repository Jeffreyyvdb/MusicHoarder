import * as fc from 'fast-check';
import { afterEach, describe, expect, it, vi } from 'vitest';

import type { PlayerSong } from './player.svelte.ts';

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
  duration = Number.NaN;
  paused = true;
  loop = false;
  seeking = false;
  readyState = 0;
  error: { code: number } | null = null;
  play = vi.fn(async () => {
    this.paused = false;
  });
  pause = vi.fn(() => {
    this.paused = true;
  });
  load = vi.fn();
  removeAttribute = vi.fn();
  canPlayType = vi.fn((_type: string) => 'maybe');

  /** Audio flowing from `position`, as the element reports it. */
  playFrom(position: number) {
    this.readyState = 4;
    this.currentTime = position;
    this.dispatchEvent(new Event('playing'));
    this.dispatchEvent(new Event('timeupdate'));
  }

  /** The element moving to `position` and telling the page, as it does after a seek or a loop. */
  jumpTo(position: number) {
    this.currentTime = position;
    this.dispatchEvent(new Event('seeking'));
    this.dispatchEvent(new Event('timeupdate'));
  }

  constructor() {
    super();
    FakeAudio.instances.push(this);
  }
}

const song = (id: number): PlayerSong => ({
  id,
  title: `Track ${id}`,
  artist: 'Artist',
  streamUrl: `/api/mh/songs/${id}/stream`
});
const queueOf = (length: number) => Array.from({ length }, (_, i) => song(i + 1));

const settle = async () => {
  for (let i = 0; i < 30; i++) await Promise.resolve();
};

/** Frames are drawn only when a test draws them; a hidden page draws none. */
function fakeFrames() {
  const waiting = new Map<number, FrameRequestCallback>();
  let asked = 0;
  vi.stubGlobal('requestAnimationFrame', (callback: FrameRequestCallback) => {
    waiting.set(++asked, callback);
    return asked;
  });
  vi.stubGlobal('cancelAnimationFrame', (handle: number) => waiting.delete(handle));
  return {
    get asked() {
      return asked;
    },
    get waiting() {
      return waiting.size;
    },
    draw(now: number) {
      const due = [...waiting.values()];
      waiting.clear();
      for (const callback of due) callback(now);
    }
  };
}

/** A player loaded from scratch, with the browser around it faked. */
async function freshPlayer(
  options: { mediaSession?: object; fetch?: (url: string) => Promise<unknown> } = {}
) {
  vi.resetModules();
  FakeAudio.instances = [];
  const doc = { hidden: false };
  const audioSession = { type: 'auto' };
  const fetchMock = vi.fn(options.fetch ?? (async () => ({ ok: true })));
  const frames = fakeFrames();
  vi.stubGlobal('Audio', FakeAudio);
  vi.stubGlobal('document', doc);
  vi.stubGlobal('navigator', {
    audioSession,
    ...(options.mediaSession ? { mediaSession: options.mediaSession } : {})
  });
  vi.stubGlobal('MediaMetadata', class {});
  vi.stubGlobal('fetch', fetchMock);
  const { playerStore, initPlayer } = await import('./player.svelte.ts');
  initPlayer();
  return { playerStore, audio: FakeAudio.instances.at(-1)!, doc, audioSession, fetchMock, frames };
}

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('player', () => {
  it('tells the lock screen the element’s own second, not the last one drawn (92d53aa3)', async () => {
    const change = fc.record({
      position: fc.double({ min: 0, max: 700, noNaN: true }),
      trigger: fc.oneof(
        fc.constant({ kind: 'metadata' as const }),
        fc.record({
          kind: fc.constant('rate' as const),
          rate: fc.constantFrom(0.5, 0.75, 1, 1.25, 1.5, 2)
        })
      )
    });
    await fc.assert(
      fc.asyncProperty(
        fc.integer({ min: 30, max: 600 }),
        fc.array(change, { minLength: 1, maxLength: 5 }),
        async (duration, changes) => {
          const setPositionState = vi.fn();
          const { playerStore, audio } = await freshPlayer({
            mediaSession: { metadata: null, setActionHandler: () => {}, setPositionState }
          });
          await playerStore.playSong(song(1), queueOf(2));
          audio.duration = duration;
          audio.dispatchEvent(new Event('loadedmetadata'));

          let rate = 1;
          for (const { position, trigger } of changes) {
            audio.currentTime = position;
            if (trigger.kind === 'rate') {
              rate = trigger.rate;
              playerStore.setPlaybackRate(rate);
            } else {
              audio.dispatchEvent(new Event('loadedmetadata'));
            }
            expect(setPositionState).toHaveBeenLastCalledWith({
              duration,
              position: Math.min(position, duration),
              playbackRate: rate
            });
          }
        }
      ),
      { numRuns: 30 }
    );
  });

  it('asks for about one frame per position commit while a song plays, at any refresh rate (98a1e9d1)', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.integer({ min: 500, max: 6000 }),
        fc.constantFrom(1000 / 120, 1000 / 60, 1000 / 30),
        async (playedMs, frameMs) => {
          vi.useFakeTimers();
          const { playerStore, audio, frames } = await freshPlayer();
          await playerStore.playSong(song(1), queueOf(2));
          audio.dispatchEvent(new Event('play'));
          const before = frames.asked;

          for (let t = 0; t < playedMs; t += frameMs) {
            audio.currentTime = t / 1000;
            if (frames.waiting > 0) frames.draw(1000 + t);
            vi.advanceTimersByTime(frameMs);
          }

          expect(frames.asked - before).toBeLessThanOrEqual(Math.ceil(playedMs / 90) + 2);
          playerStore.stop();
          vi.useRealTimers();
        }
      ),
      { numRuns: 30 }
    );
  });

  it('mute and unmute bring back the last audible volume, which always stays within 0 to 1 (#247)', async () => {
    const op = fc.oneof(
      fc
        .double({ min: -0.5, max: 1.5, noNaN: true })
        .map((volume) => ({ kind: 'set' as const, volume })),
      fc.constant({ kind: 'mute' as const })
    );
    await fc.assert(
      fc.asyncProperty(fc.array(op, { maxLength: 15 }), async (ops) => {
        const { playerStore, audio } = await freshPlayer();
        let volume = playerStore.volume;
        let audible = volume > 0 ? volume : 1;
        for (const o of ops) {
          if (o.kind === 'set') {
            playerStore.setVolume(o.volume);
            volume = Math.max(0, Math.min(1, o.volume));
          } else {
            playerStore.toggleMute();
            volume = volume > 0 ? 0 : audible;
          }
          if (volume > 0) audible = volume;
          expect(playerStore.volume).toBe(volume);
          expect(audio.volume).toBe(volume);
        }
      }),
      { numRuns: 60 }
    );
  });

  it('in the background, each song that comes round starts the next at once, with no request between (81647832)', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc
          .integer({ min: 2, max: 8 })
          .chain((length) =>
            fc.tuple(
              fc.constant(length),
              fc.integer({ min: 0, max: length - 2 }),
              fc.double({ min: 1, max: 400, noNaN: true })
            )
          ),
        async ([length, start, reached]) => {
          const queue = queueOf(length);
          const { playerStore, audio, doc, audioSession, fetchMock } = await freshPlayer();
          await playerStore.playSong(queue[start], queue);
          doc.hidden = true;

          for (let next = start + 1; next < length; next++) {
            audio.playFrom(reached);
            fetchMock.mockClear();
            audio.play.mockClear();
            audio.jumpTo(0);
            expect(audio.src).toBe(queue[next].streamUrl);
            expect(audio.play).toHaveBeenCalledOnce();
            expect(fetchMock).not.toHaveBeenCalled();
            expect(audioSession.type).toBe('playback');
            expect(audio.loop).toBe(true);
          }
        }
      ),
      { numRuns: 40 }
    );
  });

  it('a seek of the page’s own, to any second including the start, never counts as the song ending (d376b429)', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.double({ min: 1, max: 400, noNaN: true }),
        fc.array(fc.oneof(fc.constant(0), fc.double({ min: 0, max: 400, noNaN: true })), {
          minLength: 1,
          maxLength: 6
        }),
        fc.boolean(),
        async (reached, seeks, hidden) => {
          const queue = queueOf(3);
          const { playerStore, audio, doc } = await freshPlayer();
          await playerStore.playSong(queue[0], queue);
          doc.hidden = hidden;
          audio.playFrom(reached);

          for (const to of seeks) {
            playerStore.seek(to);
            audio.jumpTo(to);
            expect(playerStore.currentSong?.id).toBe(1);
            expect(audio.src).toBe(queue[0].streamUrl);
            audio.playFrom(to + 0.25);
          }
        }
      ),
      { numRuns: 40 }
    );
  });

  it('of several picks whose checks with the server come back in any order, the last pick plays (#225)', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.integer({ min: 2, max: 5 }).chain((picks) =>
          fc.tuple(
            fc.uniqueArray(fc.integer({ min: 1, max: 6 }), { minLength: picks, maxLength: picks }),
            fc.shuffledSubarray(
              Array.from({ length: picks }, (_, i) => i),
              { minLength: picks, maxLength: picks }
            )
          )
        ),
        async ([picked, answerOrder]) => {
          const pending: (() => void)[] = [];
          const { playerStore, audio } = await freshPlayer({
            fetch: () => new Promise((resolve) => pending.push(() => resolve({ ok: true })))
          });
          const queue = queueOf(6);

          for (const id of picked) {
            void playerStore.playSong(queue[id - 1], queue);
            await settle();
          }
          expect(pending).toHaveLength(picked.length);
          for (const i of answerOrder) {
            pending[i]();
            await settle();
          }

          const last = picked.at(-1)!;
          expect(audio.src).toBe(queue[last - 1].streamUrl);
          expect(playerStore.currentSong?.id).toBe(last);
        }
      ),
      { numRuns: 40 }
    );
  });
});
