import { describe, expect, it } from 'vitest';
import {
  QUEUE_CAP,
  QUEUE_KEEP_BEHIND,
  adoptStart,
  extrapolatePositionMs,
  landedCommands,
  commandLanded,
  resolveAdoptQueue,
  shouldApplySession,
  trimQueue,
  type PendingCommand
} from './session';
import type { PlaybackCommandName, PlaybackSession } from './wire';

/** Exhaustive bounded checks of the pure session rules the sync store and the server lean on. */

const sameIds = <T>(x: T[], y: T[]) => x.length === y.length && x.every((v, i) => v === y[i]);

function powerset<T>(items: readonly T[]): T[][] {
  const sets: T[][] = [[]];
  for (const item of items) for (const set of [...sets]) sets.push([...set, item]);
  return sets;
}

const range = (n: number) => Array.from({ length: n }, (_, i) => i);

function* words<T>(alphabet: readonly T[], maxLength: number): Generator<T[]> {
  yield [];
  if (maxLength === 0) return;
  for (const head of words(alphabet, maxLength - 1))
    if (head.length === maxLength - 1) for (const t of alphabet) yield [...head, t];
}

function* allWords<T>(alphabet: readonly T[], maxLength: number): Generator<T[]> {
  for (let n = 0; n <= maxLength; n++)
    for (const w of words(alphabet, n)) if (w.length === n) yield w;
}

describe('picking a session up (adoptStart, resolveAdoptQueue)', () => {
  /**
   * Queues of length 1-8, every index, positions around the 3 s restart rule. adoptStart reads the
   * index only against 0 and length-1 and the position only against 3 s, so these cover its cases.
   */
  it('starts a remembered Play exactly where the session is, so no listen is counted', () => {
    const positions = [0, 1, 2999, 3000, 3001, 60_000];
    const cases = range(8).flatMap((l) =>
      range(l + 1).flatMap((index) =>
        positions.map((positionMs) => ({ length: l + 1, index, positionMs }))
      )
    );
    const failures: string[] = [];
    for (const { length, index, positionMs } of cases) {
      const still = adoptStart(index, length, positionMs, 'none');
      if (still.index !== index || still.positionMs !== positionMs)
        failures.push(`none ${length}/${index}/${positionMs}`);
      for (const step of ['next', 'previous'] as const) {
        const r = adoptStart(index, length, positionMs, step);
        const inQueue = r.index >= 0 && r.index < length;
        const fromStart = r.index === index || r.positionMs === 0;
        if (!inQueue || !fromStart) failures.push(`${step} ${length}/${index}/${positionMs}`);
      }
    }
    expect(cases).toHaveLength(36 * 6);
    expect(
      failures,
      'Play stays put; Next and Previous stay in the queue and start a new song at 0:00'
    ).toEqual([]);
  });

  /**
   * Queues of length 1-5 over ids 1-3, every index, the session's song 1-4, every resolvable subset
   * of 1-4, with and without stand-ins: 30,000+ cases. The function only tests ids for membership,
   * so a fourth id (the song that is never in the queue) covers a session whose song left it.
   */
  it('keeps the queue order, puts the session song at the index, and refuses only an unplayable current song', () => {
    const failures: string[] = [];
    let cases = 0;
    const queues = [...allWords([1, 2, 3], 5)].filter((q) => q.length > 0);
    const shapes = queues.flatMap((queue) =>
      range(queue.length).flatMap((queueIndex) =>
        [1, 2, 3, 4].flatMap((songId) =>
          powerset([1, 2, 3, 4]).flatMap((known) =>
            [false, true].map((standIns) => ({ queue, queueIndex, songId, known, standIns }))
          )
        )
      )
    );
    for (const { queue, queueIndex, songId, known, standIns } of shapes) {
      cases++;
      const resolve = (id: number) => (known.includes(id) ? `row${id}` : null);
      const standIn = (id: number) => (standIns ? `stand${id}` : null);
      const r = resolveAdoptQueue({ songId, queue, queueIndex }, resolve, standIn);
      const name = (id: number) => resolve(id) ?? standIn(id);
      const expected = queue
        .map((id, i) => (i === queueIndex ? name(songId) : name(id)))
        .filter((x) => x !== null);
      const before = queue.slice(0, queueIndex).filter((id) => name(id) !== null).length;
      const ok =
        name(songId) === null
          ? r === null
          : r !== null &&
            sameIds(r.queue, expected) &&
            r.index === before &&
            r.queue[r.index] === name(songId);
      if (!ok) failures.push(JSON.stringify({ queue, queueIndex, songId, known, standIns, r }));
    }
    expect(cases).toBeGreaterThan(30_000);
    expect(failures.slice(0, 3), `${failures.length} of ${cases} cases`).toEqual([]);
  });
});

/**
 * PlaybackRules.TrimQueue (MusicHoarder.Api/Playback/PlaybackRules.cs:58-66), transcribed. The
 * client trims before sending "by the same rule the server enforces" (session.ts:96-104), and the
 * server returns a queue within the cap unchanged, so the two must agree wherever the server
 * accepts the index (PlaybackCoordinator.cs:183-195 rejects one out of range).
 */
function serverTrimQueue(queue: number[], index: number): { queue: number[]; queueIndex: number } {
  if (queue.length <= QUEUE_CAP) return { queue, queueIndex: index };
  const start = Math.max(0, index - QUEUE_KEEP_BEHIND);
  const count = Math.min(QUEUE_CAP, queue.length - start);
  return { queue: queue.slice(start, start + count), queueIndex: index - start };
}

describe('trimQueue against the server rule', () => {
  /**
   * Lengths 0-60, around the cap (940-1060), and long queues (2000-2060). For each, every index
   * within 60 of 0, of 50, of the last index and of length-1000+50, plus every 13th index: the rule
   * compares the index only with 50, length-1 and length-1000+50.
   */
  it('agrees with the server, keeps the current song, stays within the cap, and is unchanged by the server', () => {
    const failures: string[] = [];
    let cases = 0;
    const lengths = [
      ...Array.from({ length: 61 }, (_, i) => i),
      ...Array.from({ length: 121 }, (_, i) => 940 + i),
      ...Array.from({ length: 61 }, (_, i) => 2000 + i)
    ];
    for (const length of lengths) {
      const ids = Array.from({ length }, (_, i) => i + 1);
      const near = (x: number) => Array.from({ length: 121 }, (_, i) => x - 60 + i);
      const indices = new Set([
        ...near(0),
        ...near(QUEUE_KEEP_BEHIND),
        ...near(length - 1),
        ...near(length - QUEUE_CAP + QUEUE_KEEP_BEHIND),
        ...Array.from({ length: Math.ceil(length / 13) }, (_, i) => i * 13)
      ]);
      for (const index of indices) {
        if (index < 0 || index >= length) continue;
        cases++;
        const client = trimQueue(ids, index);
        const server = serverTrimQueue(ids, index);
        const again = serverTrimQueue(client.queue, client.queueIndex);
        const ok =
          client.queueIndex === server.queueIndex &&
          sameIds(client.queue, server.queue) &&
          client.queue.length <= QUEUE_CAP &&
          client.queue[client.queueIndex] === ids[index] &&
          again.queueIndex === client.queueIndex &&
          sameIds(again.queue, client.queue);
        if (!ok) failures.push(`length ${length} index ${index}`);
      }
    }
    expect(cases).toBeGreaterThan(30_000);
    expect(failures.slice(0, 5), `${failures.length} of ${cases} cases`).toEqual([]);
  });
});

describe('landedCommands', () => {
  const TARGETS = ['X', 'Y'];
  const COMMANDS: PlaybackCommandName[] = ['pause', 'transfer'];
  const commandsOf = (n: number): PendingCommand[][] => {
    const one: PendingCommand[] = TARGETS.flatMap((targetDeviceId) =>
      COMMANDS.flatMap((command) =>
        [false, true].map((targetHeldSession) => ({
          commandId: '',
          command,
          targetDeviceId,
          targetHeldSession
        }))
      )
    );
    const out: PendingCommand[][] = [];
    for (const w of allWords(one, n)) out.push(w.map((c, i) => ({ ...c, commandId: `c${i}` })));
    return out;
  };

  /**
   * Every pending list of length 0-3 over 2 targets × {pause, transfer} × targetHeldSession, against
   * every session whose lastCommandId is one of them, another or none and whose active device is X,
   * Y or nobody (plus no session): 585 lists, 9,111 cases.
   */
  it('lands a prefix per target in send order, each command once, and every command its own rule lands', () => {
    const failures: string[] = [];
    let cases = 0;
    for (const pending of commandsOf(3)) {
      const sessions: (PlaybackSession | null)[] = [null];
      for (const lastCommandId of [null, 'other', ...pending.map((c) => c.commandId)])
        for (const activeDeviceId of [null, 'X', 'Y'])
          sessions.push({ lastCommandId, activeDeviceId } as PlaybackSession);
      for (const session of sessions) {
        cases++;
        const landed = landedCommands(session, pending);
        const order = pending.map((c) => c.commandId).filter((id) => landed.includes(id));
        let ok = new Set(landed).size === landed.length && sameIds(landed, order);
        for (const target of TARGETS) {
          const mine = pending
            .filter((c) => c.targetDeviceId === target)
            .map((c) => landed.includes(c.commandId));
          const firstOut = mine.indexOf(false);
          ok &&= firstOut === -1 || mine.slice(firstOut).every((x) => !x);
        }
        for (const c of pending) if (commandLanded(session, c)) ok &&= landed.includes(c.commandId);
        if (!ok) failures.push(JSON.stringify({ pending, session, landed }));
      }
    }
    expect(cases).toBe(9111);
    expect(failures.slice(0, 3), `${failures.length} of ${cases} cases`).toEqual([]);
  });
});

describe('shouldApplySession', () => {
  /** Every sequence of up to 4 session events over versions 0-4, each a snapshot or a session event. */
  it('never applies a session event older than or equal to the one applied, and always applies a snapshot', () => {
    const failures: string[] = [];
    for (const seq of allWords(
      [0, 1, 2, 3, 4].flatMap((v) => [`s${v}`, `n${v}`]),
      4
    )) {
      let last: number | null = null;
      for (const item of seq) {
        const kind = item[0] === 's' ? 'snapshot' : 'session';
        const version = Number(item.slice(1));
        const applied = shouldApplySession(version, last, kind);
        const expected = kind === 'snapshot' || last === null || version > last;
        if (applied !== expected) failures.push(seq.join(','));
        if (applied) last = version;
      }
    }
    expect(failures.slice(0, 3)).toEqual([]);
  });
});

describe('extrapolatePositionMs', () => {
  /** Positions, durations, rates and clock pairs around every clamp the function applies. */
  it('stays within [0, duration], stands still when paused, and never runs backwards', () => {
    const positions = [-5, 0, 1, 999, 199_999, 200_000, 250_000];
    const durations = [null, 0, 200_000];
    const rates = [-1, 0, 0.5, 1, 2];
    const clocks = [0, 1, 500, 10_000, 1_000_000];
    const sessions = positions.flatMap((positionMs) =>
      durations.flatMap((durationMs) =>
        [false, true].flatMap((isPlaying) =>
          rates.map((playbackRate) => ({ positionMs, durationMs, isPlaying, playbackRate }))
        )
      )
    );
    const failures: string[] = [];
    for (const s of sessions) {
      const floor = Math.max(0, s.positionMs);
      const still = s.durationMs ? Math.min(floor, s.durationMs) : floor;
      for (const receivedAt of clocks) {
        const shown = clocks.map((now) => extrapolatePositionMs(s, receivedAt, now));
        const inRange = shown.every((p) => p >= 0 && (!s.durationMs || p <= s.durationMs));
        const monotone = shown.every((p, i) => i === 0 || p >= shown[i - 1]);
        const paused = s.isPlaying || shown.every((p) => p === still);
        if (!inRange || !monotone || !paused)
          failures.push(JSON.stringify({ s, receivedAt, shown }));
      }
    }
    expect(failures.slice(0, 3), `${failures.length} violating cases`).toEqual([]);
  });
});
