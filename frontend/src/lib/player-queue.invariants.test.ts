import { describe, expect, it } from 'vitest';
import {
  carryQueued,
  clearQueued,
  enqueue,
  moveUpcoming,
  queuedCount,
  queuedRange,
  queuedSongs,
  removeUpcoming,
  type QueuedBlock,
  type QueueEdit
} from './player-queue.ts';

/**
 * Exhaustive bounded checks of `#lib/player-queue` over every well-formed store state: queues of
 * length 1..MAX_LEN, every current index, and every stored block 0 <= from <= end <= length
 * (stale ones included: a block whose start lies at or before the current song, which Next leaves
 * behind, and one that starts further on, which Previous leaves behind). Entries are distinct
 * objects, so identity tells every song apart, including two entries with one id.
 *
 * The functions only compare and shift indices, so a longer queue adds no new case shape beyond
 * "before the block / in it / after it / past the end"; six positions realise every ordering of
 * index, from, end and length with at least one song in each gap.
 */

interface Song {
  id: number;
  tag: string;
}

const MAX_LEN = 6;

function makeQueue(len: number): Song[] {
  return Array.from({ length: len }, (_, k) => ({ id: k % 4, tag: `q${k}` }));
}

const added = (n: number, salt: string): Song[] =>
  Array.from({ length: n }, (_, k) => ({ id: 10 + k, tag: `${salt}${k}` }));

interface State {
  queue: Song[];
  index: number;
  block: QueuedBlock;
}

function* states(): Generator<State> {
  for (let len = 1; len <= MAX_LEN; len++) {
    const queue = makeQueue(len);
    for (let index = 0; index < len; index++) {
      for (let from = 0; from <= len; from++) {
        for (let end = from; end <= len; end++) yield { queue, index, block: { from, end } };
      }
    }
  }
}

const describeState = (s: State) =>
  `len=${s.queue.length} index=${s.index} block=[${s.block.from},${s.block.end})`;

function wellFormed(edit: QueueEdit<Song>): string | null {
  const { from, end } = edit.block;
  if (!Number.isInteger(from) || !Number.isInteger(end)) return 'block is not integral';
  if (from < 0) return `block starts before the queue (${from})`;
  if (from > end) return `block is inverted [${from},${end})`;
  if (end > edit.queue.length) return `block ends past the queue (${end} > ${edit.queue.length})`;
  return null;
}

const upcoming = (s: { queue: Song[] }, index: number) => s.queue.slice(index + 1);
const notIn = (xs: Song[], ys: Song[]) => xs.filter((x) => !ys.includes(x));

let checked = 0;

describe('player-queue, exhaustive over every well-formed state', () => {
  it('enqueue: well-formed, history kept, added songs land in order, nothing else moves', () => {
    checked = 0;
    for (const s of states()) {
      const before = queuedSongs(s.queue, s.index, s.block);
      const live = queuedRange(s.index, s.block);
      for (const n of [1, 2]) {
        for (const where of ['next', 'last'] as const) {
          const songs = added(n, where);
          const edit = enqueue(s.queue, s.index, s.block, songs, where);
          const ctx = `${describeState(s)} enqueue ${n} ${where}`;
          expect(wellFormed(edit), `${ctx}: block well-formed`).toBeNull();
          expect(edit.queue.slice(0, s.index + 1), `${ctx}: history and current kept`).toEqual(
            s.queue.slice(0, s.index + 1)
          );
          expect(edit.queue.length, `${ctx}: exactly the songs inserted`).toBe(s.queue.length + n);
          expect(notIn(edit.queue, songs), `${ctx}: the rest keeps its order`).toEqual(s.queue);
          const after = queuedSongs(edit.queue, s.index, edit.block);
          if (where === 'last') {
            expect(after, `${ctx}: added after the songs already added`).toEqual([
              ...before,
              ...songs
            ]);
          } else {
            expect(after.slice(0, n), `${ctx}: Play next plays them next`).toEqual(songs);
            expect(upcoming(edit, s.index).slice(0, n), `${ctx}: right after current`).toEqual(
              songs
            );
            const joined = before.length > 0 ? s.queue.slice(s.index + 1, live.end) : [];
            expect(after.slice(n), `${ctx}: what was added stays added, behind them`).toEqual(
              joined
            );
          }
          checked++;
        }
      }
    }
    expect(checked).toBeGreaterThan(1000);
  });

  it('removeUpcoming: removes exactly that song, its added status gone with it, nothing else', () => {
    for (const s of states()) {
      const before = queuedSongs(s.queue, s.index, s.block);
      for (let position = -1; position <= s.queue.length - s.index; position++) {
        const edit = removeUpcoming(s.queue, s.index, s.block, position);
        const ctx = `${describeState(s)} remove ${position}`;
        expect(wellFormed(edit), `${ctx}: block well-formed`).toBeNull();
        const at = s.index + 1 + position;
        const valid = position >= 0 && at < s.queue.length;
        const gone = valid ? s.queue[at] : undefined;
        expect(edit.queue, `${ctx}: exactly that song removed`).toEqual(
          valid ? s.queue.filter((_, k) => k !== at) : s.queue
        );
        expect(queuedSongs(edit.queue, s.index, edit.block), `${ctx}: run minus it`).toEqual(
          before.filter((x) => x !== gone)
        );
      }
    }
  });

  it('moveUpcoming: a permutation of what is to come; only the moved song can change status', () => {
    for (const s of states()) {
      const before = queuedSongs(s.queue, s.index, s.block);
      const count = s.queue.length - s.index - 1;
      for (let from = -1; from <= count; from++) {
        for (let to = -1; to <= count; to++) {
          const edit = moveUpcoming(s.queue, s.index, s.block, from, to);
          const ctx = `${describeState(s)} move ${from}->${to}`;
          expect(wellFormed(edit), `${ctx}: block well-formed`).toBeNull();
          expect(edit.queue.slice(0, s.index + 1), `${ctx}: history kept`).toEqual(
            s.queue.slice(0, s.index + 1)
          );
          const valid = from !== to && from >= 0 && to >= 0 && from < count && to < count;
          const was = upcoming(s, s.index);
          const now = upcoming(edit, s.index);
          if (!valid) {
            expect(edit.queue, `${ctx}: ignored`).toEqual(s.queue);
            expect(queuedSongs(edit.queue, s.index, edit.block), `${ctx}: ignored`).toEqual(before);
            continue;
          }
          const song = was[from];
          expect(now[to], `${ctx}: lands at to`).toBe(song);
          expect(
            now.filter((x) => x !== song),
            `${ctx}: others keep order`
          ).toEqual(was.filter((x) => x !== song));
          const after = queuedSongs(edit.queue, s.index, edit.block);
          expect(
            after.filter((x) => x !== song),
            `${ctx}: every other song keeps its added status and order`
          ).toEqual(before.filter((x) => x !== song));
        }
      }
    }
  });

  it('clearQueued: takes out exactly the live run; the list follows the current song again', () => {
    for (const s of states()) {
      const live = queuedRange(s.index, s.block);
      const edit = clearQueued(s.queue, s.index, s.block);
      const ctx = describeState(s);
      expect(wellFormed(edit), `${ctx}: block well-formed`).toBeNull();
      expect(edit.queue, `${ctx}: the live run removed`).toEqual([
        ...s.queue.slice(0, live.from),
        ...s.queue.slice(live.end)
      ]);
      expect(queuedCount(s.index, edit.block), `${ctx}: nothing added left`).toBe(0);
    }
  });

  it('carryQueued: the new list plays its song, then the pending ones (one copy of it dropped)', () => {
    for (let len = 1; len <= MAX_LEN; len++) {
      const list = makeQueue(len);
      for (let index = 0; index < len; index++) {
        for (let n = 0; n <= 3; n++) {
          for (let mask = 0; mask < 1 << n; mask++) {
            const pending = Array.from({ length: n }, (_, k) => ({
              id: mask & (1 << k) ? list[index].id : 20 + k,
              tag: `p${k}`
            }));
            const edit = carryQueued(pending, list, index);
            const ctx = `len=${len} index=${index} pending=${pending.map((p) => p.id).join(',')}`;
            expect(wellFormed(edit), `${ctx}: block well-formed`).toBeNull();
            const firstDup = pending.findIndex((p) => p.id === list[index].id);
            const kept = pending.filter((_, k) => k !== firstDup);
            expect(edit.queue[index], `${ctx}: the list's song is current`).toBe(list[index]);
            expect(queuedSongs(edit.queue, index, edit.block), `${ctx}: pending carried`).toEqual(
              kept
            );
            expect(edit.queue, `${ctx}: the list around them is intact`).toEqual([
              ...list.slice(0, index + 1),
              ...kept,
              ...list.slice(index + 1)
            ]);
          }
        }
      }
    }
  });

  it('queuedCount never exceeds the songs still to come, for every well-formed state', () => {
    for (const s of states()) {
      const count = queuedCount(s.index, s.block);
      expect(count, describeState(s)).toBe(queuedSongs(s.queue, s.index, s.block).length);
      expect(count).toBeLessThanOrEqual(s.queue.length - s.index - 1);
    }
  });
});
