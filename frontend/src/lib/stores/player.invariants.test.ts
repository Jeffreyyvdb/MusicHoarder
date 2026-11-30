import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PlayerSong } from './player.svelte';

/**
 * Explicit-state checks of the real player store against a fake audio element: every sequence of
 * environment events (the element's own) and user actions up to a depth, from one initial state,
 * with the invariant asserted after every step. `PLAYER_INVARIANT_DEPTH` deepens the search
 * (invariants/sliceA/run-deep.sh); the default keeps the file within a few seconds.
 *
 * A fresh module per sequence costs ~30 ms, so sequences run on one store reset between them
 * (`stop()`, cleared timers, a fresh pick). `the reset is a fresh store` replays a sample of
 * sequences on freshly imported stores and requires identical traces, which closes that gap.
 */

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({
  toast: Object.assign(vi.fn(), { error: vi.fn(), success: vi.fn(), info: vi.fn() })
}));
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

// eslint-disable-next-line node/no-process-env -- the deep run (invariants/sliceA/run-deep.sh) sets the depth
const DEPTH = Number(process.env.PLAYER_INVARIANT_DEPTH ?? 0);
const TIMEOUT = DEPTH ? 7_200_000 : 120_000;
const MEDIA_ERR_NETWORK = 2;
const BASE_TIME = Date.UTC(2026, 10, 30, 12);

class FakeAudio extends EventTarget {
  static last: FakeAudio;
  src = '';
  preload = '';
  volume = 1;
  defaultPlaybackRate = 1;
  playbackRate = 1;
  preservesPitch = true;
  loop = false;
  duration = NaN;
  paused = true;
  readyState = 0;
  error: { code: number } | null = null;
  plays = 0;
  loads = 0;
  /** A position set by the store on a loaded source: the element announces it later. */
  pendingSeek = false;
  private t = 0;
  get currentTime() {
    return this.t;
  }
  set currentTime(v: number) {
    this.t = v;
    if (this.readyState >= 1) this.pendingSeek = true;
  }
  /** The element moving by itself (playing on, or its loop): no seek of the store's. */
  moveTo(v: number) {
    this.t = v;
  }
  play() {
    this.plays++;
    this.paused = false;
    return Promise.resolve();
  }
  pause() {
    this.paused = true;
  }
  load() {
    this.loads++;
    this.error = null;
    this.readyState = 0;
    this.t = 0;
    this.pendingSeek = false;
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
  fire(type: string) {
    this.dispatchEvent(new Event(type));
  }
  /** Audio flowing at `to`, as the element reports it. */
  flow(to: number) {
    this.readyState = 4;
    this.duration = 10;
    this.t = to;
    this.fire('playing');
    this.fire('timeupdate');
  }
  settleSeeks() {
    while (this.pendingSeek) {
      this.pendingSeek = false;
      this.fire('seeking');
      this.fire('timeupdate');
    }
  }
}

const song = (id: number): PlayerSong => ({
  id,
  title: `Track ${id}`,
  artist: 'Artist',
  streamUrl: `/api/mh/songs/${id}/stream`
});

async function flush() {
  for (let k = 0; k < 8; k++) await Promise.resolve();
}

let doc: { hidden: boolean };

async function boot() {
  const { playerStore, localPlayback, initPlayer } = await import('./player.svelte');
  const { toast } = await import('svelte-sonner');
  const api = await import('#lib/api-client.ts');
  initPlayer();
  return {
    player: playerStore,
    local: localPlayback,
    toast: vi.mocked(toast),
    reported: vi.mocked(api.reportSongPlayed),
    audio: FakeAudio.last
  };
}
type Booted = Awaited<ReturnType<typeof boot>>;

function* sequences<T>(alphabet: readonly T[], depth: number): Generator<T[]> {
  if (depth === 0) {
    yield [];
    return;
  }
  for (const prefix of sequences(alphabet, depth - 1)) {
    for (const a of alphabet) yield [...prefix, a];
  }
}

function sample<T>(all: T[][], n: number, seed: number): T[][] {
  let x = seed;
  const out: T[][] = [];
  for (let k = 0; k < n; k++) {
    x = (x * 1103515245 + 12345) % 2147483648;
    out.push(all[x % all.length]);
  }
  return out;
}

beforeEach(() => {
  vi.resetModules();
  vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
  vi.setSystemTime(BASE_TIME);
  doc = { hidden: true };
  vi.stubGlobal('Audio', FakeAudio);
  vi.stubGlobal('document', doc);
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

// ── The loop coming round: one advance per song end, never one otherwise ─────────────────────

const LOOP_EVENTS = [
  'tick',
  'wrapSeek',
  'wrapQuiet',
  'seek0',
  'seekEnd',
  'prev',
  'next',
  'pause',
  'resume'
] as const;
type LoopEvent = (typeof LOOP_EVENTS)[number];
const LOOP_QUEUE = [song(1), song(2), song(3)];
const SONG_END = 10;

async function loopStart(b: Booted, hidden: boolean) {
  vi.clearAllTimers();
  b.player.stop();
  await flush();
  doc.hidden = hidden;
  await b.player.playSong(LOOP_QUEUE[0], LOOP_QUEUE, 0);
  await flush();
  b.audio.settleSeeks();
}

/**
 * Runs one sequence, asserting after every step that the store sits on the track the model says:
 * a song end moves on by exactly one (or stays at the tail, the station being empty), Next moves
 * on by one, Previous follows `previousAction`, and nothing else moves the queue.
 */
async function runLoop(b: Booted, seq: readonly LoopEvent[], hidden: boolean): Promise<string[]> {
  await loopStart(b, hidden);
  const { audio, player, local } = b;
  let model = 0;
  const trace: string[] = [];
  for (const [step, e] of seq.entries()) {
    const atEnd =
      !audio.paused && !audio.error && audio.readyState >= 1 && audio.currentTime >= SONG_END;
    switch (e) {
      case 'tick':
        if (audio.paused) break;
        audio.flow(audio.currentTime === 0 ? 2 : SONG_END);
        break;
      case 'wrapSeek':
      case 'wrapQuiet':
        if (!atEnd) break;
        audio.moveTo(0);
        if (e === 'wrapSeek') audio.fire('seeking');
        audio.fire('timeupdate');
        model = Math.min(model + 1, LOOP_QUEUE.length - 1);
        break;
      case 'seek0':
        player.seek(0);
        break;
      case 'seekEnd':
        player.seek(9.6);
        break;
      case 'prev': {
        const position = audio.currentTime;
        player.playPrevious();
        if (!(position > 3) && model > 0) model -= 1;
        break;
      }
      case 'next':
        player.playNext();
        model = Math.min(model + 1, LOOP_QUEUE.length - 1);
        break;
      case 'pause':
        player.pause();
        break;
      case 'resume':
        player.resume();
        break;
    }
    await flush();
    audio.settleSeeks();
    await flush();
    const state = local.state();
    const where = `${hidden ? 'hidden' : 'visible'} [${seq.slice(0, step + 1).join(' ')}]`;
    expect(state?.queueIndex, `${where}: the queue sits on the model's track`).toBe(model);
    expect(player.currentSong?.id, `${where}: the element holds the model's track`).toBe(
      LOOP_QUEUE[model].id
    );
    trace.push(
      `${state?.queueIndex}:${player.currentSong?.id}:${audio.currentTime}:${audio.paused}`
    );
  }
  return trace;
}

describe('the loop hand-off (cameRoundToStart / songFinished)', () => {
  const depth = DEPTH || 4;
  it(
    `moves on exactly once per song end and never otherwise, every sequence of depth ${depth}`,
    async () => {
      const b = await boot();
      let n = 0;
      for (const hidden of [true, false]) {
        for (const seq of sequences(LOOP_EVENTS, depth)) {
          await runLoop(b, seq, hidden);
          n++;
        }
      }
      expect(n).toBe(2 * LOOP_EVENTS.length ** depth);
    },
    TIMEOUT
  );

  it('the reset between sequences is a fresh store: identical traces on a sample', async () => {
    const all = [...sequences(LOOP_EVENTS, 5)];
    const picked = sample(all, 12, 7);
    const shared = await boot();
    for (const seq of picked) {
      const reused = await runLoop(shared, seq, true);
      vi.resetModules();
      const fresh = await runLoop(await boot(), seq, true);
      expect(reused, seq.join(' ')).toEqual(fresh);
    }
  }, 60_000);

  it.fails('counterexample: a song shorter than the loop window is never seen to end', async () => {
    const b = await boot();
    await loopStart(b, true);
    b.audio.flow(0.3);
    b.audio.moveTo(0);
    b.audio.fire('seeking');
    b.audio.fire('timeupdate');
    expect(b.player.currentSong?.id, 'a 0.4 s song that played to its end moved on').toBe(2);
  });

  it('pins the observed output of that counterexample: the short song loops in place', async () => {
    const b = await boot();
    await loopStart(b, true);
    for (let lap = 0; lap < 3; lap++) {
      b.audio.flow(0.3);
      b.audio.moveTo(0);
      b.audio.fire('seeking');
      b.audio.fire('timeupdate');
    }
    expect(b.player.currentSong?.id).toBe(1);
    expect(b.audio.paused).toBe(false);
  });
});

// ── Previous: past 3 s restarts, else steps back, never dark while loaded ───────────────────────

describe('Previous', () => {
  it('restarts past 3 s, steps back at or before it, restarts on the first track: every boundary', async () => {
    const b = await boot();
    const positions = [0, 1, 3 - 1e-9, 3, 3 + 1e-9, 3.5, 10, 1e9];
    for (const index of [0, 1, 2]) {
      for (const position of positions) {
        for (const paused of [false, true]) {
          vi.clearAllTimers();
          b.player.stop();
          await flush();
          await b.player.playSong(LOOP_QUEUE[index], LOOP_QUEUE, index);
          await flush();
          b.audio.flow(position);
          if (paused) b.player.pause();
          expect(b.player.hasPrevious).toBe(true);
          b.player.playPrevious();
          await flush();
          const ctx = `index=${index} position=${position} paused=${paused}`;
          const restart = position > 3 || index === 0;
          expect(b.local.state()?.queueIndex, `${ctx}: index`).toBe(restart ? index : index - 1);
          if (restart) {
            expect(b.audio.currentTime, `${ctx}: restarted at 0`).toBe(0);
            expect(b.audio.paused, `${ctx}: play state kept`).toBe(paused);
          }
        }
      }
    }
  });
});

// ── Recovering a stream ─────────────────────────────────────────────────────────────────────────

const RECOVERY_EVENTS = [
  'fail',
  'failTrack',
  't1',
  't3',
  't10',
  'sleep',
  'progress',
  'stall',
  'pause',
  'resume'
] as const;
type RecoveryEvent = (typeof RECOVERY_EVENTS)[number];
const RECOVERY_QUEUE = [1, 2, 3, 4, 5, 6, 7].map(song);

async function recoveryStart(b: Booted) {
  vi.clearAllTimers();
  b.player.stop();
  await flush();
  vi.setSystemTime(BASE_TIME);
  doc.hidden = false;
  await b.player.playSong(RECOVERY_QUEUE[0], RECOVERY_QUEUE, 0);
  await flush();
  b.audio.flow(60);
  doc.hidden = true;
  b.toast.error.mockClear();
}

/**
 * `failTrack` is the stream failing at every attempt, each retry firing on time, until the player
 * moves on or gives up: one event, so the three-skip limit is in reach of a shallow search.
 *
 * The recovery rules, as observed from outside: a track is reloaded by itself at most twice before
 * audio flows again; at most three tracks are skipped in a row before audio flows; and once the
 * player gave up ("Playback failed") or the listener paused, nothing plays, loads or moves on by
 * itself until the listener presses Play. A retry that fires after the page slept is one of those
 * give-ups: the step that wakes it loads and plays nothing.
 */
async function runRecovery(b: Booted, seq: readonly RecoveryEvent[]): Promise<string[]> {
  await recoveryStart(b);
  const { audio, player, toast } = b;
  let reloadsSinceFlow = 0;
  let skipsSinceFlow = 0;
  let quiet = false;
  const base = { plays: audio.plays, loads: audio.loads };
  const trace: string[] = [];
  for (const [step, e] of seq.entries()) {
    const where = `[${seq.slice(0, step + 1).join(' ')}]`;
    const before = { plays: audio.plays, loads: audio.loads, id: player.currentSong?.id };
    const failedBefore = toast.error.mock.calls.filter(([t]) => t === 'Playback failed').length;
    switch (e) {
      case 'fail':
        if (audio.error || !audio.src) break;
        audio.error = { code: MEDIA_ERR_NETWORK };
        audio.fire('error');
        break;
      case 'failTrack':
        for (let k = 0; k < 3 && player.currentSong?.id === before.id; k++) {
          if (audio.error || !audio.src) break;
          audio.error = { code: MEDIA_ERR_NETWORK };
          audio.fire('error');
          await vi.advanceTimersByTimeAsync(3000);
        }
        break;
      case 't1':
        await vi.advanceTimersByTimeAsync(1000);
        break;
      case 't3':
        await vi.advanceTimersByTimeAsync(3000);
        break;
      case 't10':
        await vi.advanceTimersByTimeAsync(10_000);
        break;
      case 'sleep':
        vi.setSystemTime(Date.now() + 10 * 60_000);
        await vi.advanceTimersByTimeAsync(1000);
        break;
      case 'progress':
        if (audio.paused || audio.error) break;
        audio.flow(audio.currentTime + 15);
        reloadsSinceFlow = 0;
        skipsSinceFlow = 0;
        break;
      case 'stall':
        if (audio.paused || audio.error || audio.readyState < 1) break;
        audio.fire('waiting');
        break;
      case 'pause':
        player.pause();
        quiet = true;
        break;
      case 'resume':
        player.resume();
        quiet = false;
        reloadsSinceFlow = 0;
        skipsSinceFlow = 0;
        break;
    }
    await flush();
    const moved = player.currentSong?.id !== before.id;
    const reloaded = !moved && audio.loads > before.loads;
    const acted = moved || audio.loads > before.loads || audio.plays > before.plays;
    if (e !== 'resume') {
      if (reloaded) reloadsSinceFlow += audio.loads - before.loads;
      if (moved) {
        skipsSinceFlow += 1;
        reloadsSinceFlow = 0;
      }
      expect(quiet && acted, `${where}: nothing happens by itself after a pause or a give-up`).toBe(
        false
      );
      if (e === 'sleep') expect(acted, `${where}: a retry slept through gives up`).toBe(false);
    }
    expect(
      reloadsSinceFlow,
      `${where}: at most two reloads of a track before audio flows`
    ).toBeLessThanOrEqual(2);
    expect(skipsSinceFlow, `${where}: at most three skips in a row`).toBeLessThanOrEqual(3);
    const failedNow = toast.error.mock.calls.filter(([t]) => t === 'Playback failed').length;
    if (failedNow > failedBefore) {
      quiet = true;
      expect(audio.paused, `${where}: gave up paused`).toBe(true);
      expect(player.isPlaying, `${where}: gave up, not playing`).toBe(false);
    }
    trace.push(
      `${player.currentSong?.id}:${audio.loads - base.loads}:${audio.plays - base.plays}:${audio.paused}:${audio.currentTime}:${failedNow}`
    );
  }
  return trace;
}

describe('stream recovery', () => {
  const depth = DEPTH || 4;
  it(
    `reloads twice, skips thrice, and never acts after giving up: every sequence of depth ${depth}`,
    async () => {
      const b = await boot();
      let n = 0;
      for (const seq of sequences(RECOVERY_EVENTS, depth)) {
        await runRecovery(b, seq);
        n++;
      }
      expect(n).toBe(RECOVERY_EVENTS.length ** depth);
    },
    TIMEOUT
  );

  it('the reset between sequences is a fresh store: identical traces on a sample', async () => {
    const picked = sample([...sequences(RECOVERY_EVENTS, 5)], 12, 11);
    const shared = await boot();
    for (const seq of picked) {
      const reused = await runRecovery(shared, seq);
      vi.resetModules();
      const fresh = await runRecovery(await boot(), seq);
      expect(reused, seq.join(' ')).toEqual(fresh);
    }
  }, 60_000);
});

// ── The queue and Shuffle: what the hand-added run and the history keep through every edit ────

const QUEUE_EVENTS = [
  'addLast',
  'addNext',
  'toggle',
  'next',
  'prev',
  'moveIn',
  'moveOut',
  'remove0'
] as const;
type QueueEvent = (typeof QUEUE_EVENTS)[number];
const LIST = [1, 2, 3, 4].map(song);

interface QueueView {
  ids: number[];
  index: number;
  upNext: number[];
  added: number[];
  from: number;
  count: number;
}

function view(b: Booted): QueueView {
  const state = b.local.state()!;
  const upNext = b.player.upNext.map((s) => s.id);
  const from = b.player.upNextAddedFrom;
  const count = b.player.upNextAdded;
  return {
    ids: state.queue,
    index: state.queueIndex,
    upNext,
    added: upNext.slice(from, from + count),
    from,
    count
  };
}

/**
 * Every sequence of queue edits, steps and Shuffle toggles from a list started at its second song.
 * After every step: the history and the playing song stay put under every edit; the songs added by
 * hand keep their order through Shuffle; nothing to come is there twice; the run lies inside what
 * is to come; and Shuffle turned on and straight off again gives back the queue it started from.
 */
async function runQueue(
  b: Booted,
  seq: readonly QueueEvent[],
  rng: number,
  duplicates: string[] = [],
  roundTrips: string[] = []
): Promise<string[]> {
  vi.clearAllTimers();
  b.player.stop();
  await flush();
  vi.spyOn(Math, 'random').mockReturnValue(rng);
  await b.player.playSong(LIST[1], LIST, 1);
  await flush();
  let fresh = 100;
  let beforeOn: QueueView | null = null;
  const trace: string[] = [];
  for (const [step, e] of seq.entries()) {
    const where = `rng=${rng} [${seq.slice(0, step + 1).join(' ')}]`;
    const before = view(b);
    const wasShuffled = b.player.shuffle;
    switch (e) {
      case 'addLast':
      case 'addNext':
        b.player.addToQueue(song(fresh++), e === 'addLast' ? 'last' : 'next');
        break;
      case 'toggle':
        b.player.toggleShuffle();
        break;
      case 'next':
        b.player.playNext();
        break;
      case 'prev':
        b.audio.flow(0);
        b.player.playPrevious();
        break;
      case 'moveIn':
        b.player.moveInQueue(before.upNext.length - 1, 0);
        break;
      case 'moveOut':
        b.player.moveInQueue(0, before.upNext.length - 1);
        break;
      case 'remove0':
        b.player.removeFromQueue(0);
        break;
    }
    await flush();
    const after = view(b);
    if (e !== 'next' && e !== 'prev') {
      expect(after.ids.slice(0, after.index + 1), `${where}: history and current kept`).toEqual(
        before.ids.slice(0, before.index + 1)
      );
    }
    if (e === 'toggle') {
      expect(after.added, `${where}: the added songs survive Shuffle, in order`).toEqual(
        before.added
      );
    }
    const twice = after.upNext.filter((id, k) => after.upNext.indexOf(id) !== k);
    const twiceBefore = before.upNext.filter((id, k) => before.upNext.indexOf(id) !== k);
    if (twice.length > twiceBefore.length) {
      const cause =
        e === 'toggle' &&
        wasShuffled &&
        twice.filter((id) => !twiceBefore.includes(id)).every((id) => before.added.includes(id))
          ? 'shuffle-off-readds-run'
          : 'other';
      duplicates.push(`${cause} ${where} -> upNext ${after.upNext.join(',')}`);
    }
    expect(
      after.from >= 0 && after.from + after.count <= after.upNext.length,
      `${where}: run inside`
    ).toBe(true);
    if (e === 'toggle' && !wasShuffled) beforeOn = before;
    else if (e === 'toggle' && beforeOn && seq[step - 1] === 'toggle') {
      const same =
        after.ids.join(',') === beforeOn.ids.join(',') &&
        after.added.join(',') === beforeOn.added.join(',');
      if (!same)
        roundTrips.push(
          `${where} gap=${beforeOn.from} ${beforeOn.ids.join(',')} -> ${after.ids.join(',')}`
        );
    }
    if (e !== 'toggle') beforeOn = null;
    trace.push(`${after.index}|${after.ids.join(',')}|${after.from}+${after.count}`);
  }
  vi.restoreAllMocks();
  return trace;
}

describe('the queue and Shuffle', () => {
  const depth = DEPTH || 3;
  it(
    `keeps history and the added run, every sequence of depth ${depth}`,
    async () => {
      const b = await boot();
      const duplicates: string[] = [];
      const roundTrips: string[] = [];
      for (const rng of [0, 0.99999]) {
        for (const seq of sequences(QUEUE_EVENTS, depth)) {
          await runQueue(b, seq, rng, duplicates, roundTrips);
        }
      }
      expect(
        roundTrips.filter((r) => !/ gap=[1-9]/.test(r)),
        'Shuffle on then off gives the queue back whenever the added run follows the playing song'
      ).toEqual([]);
      expect(
        duplicates.filter((d) => !d.startsWith('shuffle-off-readds-run')),
        'a duplicate only ever appears at Shuffle off, of a song that was in the added run'
      ).toEqual([]);
    },
    TIMEOUT
  );

  it.fails('counterexample: a song dragged into Next in queue under Shuffle plays twice after Shuffle off', async () => {
    const b = await boot();
    const duplicates: string[] = [];
    await runQueue(b, ['addLast', 'toggle', 'moveIn', 'toggle'], 0, duplicates);
    expect(duplicates, 'nothing to come is there twice').toEqual([]);
  });

  it.fails('counterexample: Shuffle on then off reorders a queue a Previous left a gap in', async () => {
    const b = await boot();
    const roundTrips: string[] = [];
    await runQueue(b, ['addLast', 'prev', 'toggle', 'toggle'], 0, [], roundTrips);
    expect(roundTrips, 'Shuffle on then off gives the queue back').toEqual([]);
  });

  it('pins the observed output of the gap counterexample', async () => {
    const b = await boot();
    const trace = await runQueue(b, ['addLast', 'prev', 'toggle', 'toggle'], 0);
    expect(trace).toEqual([
      '1|1,2,100,3,4|0+1',
      '0|1,2,100,3,4|1+1',
      '0|1,2,100,4,3|1+1',
      '0|1,100,2,3,4|0+1'
    ]);
  });

  it.fails('counterexample: a song added by hand plays twice after Shuffle on, Previous, Shuffle off', async () => {
    const b = await boot();
    const duplicates: string[] = [];
    await runQueue(b, ['addLast', 'next', 'toggle', 'prev', 'toggle'], 0, duplicates);
    expect(duplicates, 'nothing to come is there twice').toEqual([]);
  });

  it('pins the observed output of the Previous counterexample', async () => {
    const b = await boot();
    const trace = await runQueue(b, ['addLast', 'next', 'toggle', 'prev', 'toggle'], 0);
    expect(trace).toEqual([
      '1|1,2,100,3,4|0+1',
      '2|1,2,100,3,4|0+0',
      '2|1,2,100,4,3|0+0',
      '1|1,2,100,4,3|0+1',
      '1|1,2,100,100,3,4|0+1'
    ]);
  });

  it('pins the observed output of the drag counterexample', async () => {
    const b = await boot();
    const trace = await runQueue(b, ['addLast', 'toggle', 'moveIn', 'toggle'], 0);
    expect(trace).toEqual([
      '1|1,2,100,3,4|0+1',
      '1|1,2,100,4,3|0+1',
      '1|1,2,3,100,4|0+2',
      '1|1,2,3,100,3,4|0+2'
    ]);
  });
});
