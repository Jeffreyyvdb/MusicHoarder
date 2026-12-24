import { describe, expect, it } from 'vitest';
import {
  NO_QUEUED,
  clearQueued,
  enqueue,
  moveUpcoming,
  queuedCount,
  queuedRange,
  queuedSongs,
  removeUpcoming,
  restoreUpcoming
} from './player-queue';

const songs = (...ids: number[]) => ids.map((id) => ({ id }));
const ids = (list: readonly { id: number }[]) => list.map((s) => s.id);

describe('queuedRange', () => {
  it('drops what has been played: the run starts after the current song at the earliest', () => {
    expect(queuedRange(3, { from: 2, end: 6 })).toEqual({ from: 4, end: 6 });
    expect(queuedCount(3, { from: 2, end: 6 })).toBe(2);
  });

  it('is empty once the current song is past the run', () => {
    expect(queuedCount(7, { from: 2, end: 6 })).toBe(0);
    expect(queuedRange(7, { from: 2, end: 6 })).toEqual({ from: 8, end: 8 });
  });
});

describe('restoreUpcoming', () => {
  const start = enqueue(songs(1, 2, 3, 4), 0, NO_QUEUED, songs(8, 9), 'last');
  // queue: 1 | 8 9 | 2 3 4

  it('restores a hand-added song back inside the queued block', () => {
    const removed = removeUpcoming(start.queue, 0, start.block, 1);
    const restored = restoreUpcoming(removed.queue, 0, removed.block, { id: 9 }, 1, true);
    expect(ids(restored.queue)).toEqual([1, 8, 9, 2, 3, 4]);
    expect(queuedSongs(restored.queue, 0, restored.block).map((s) => s.id)).toEqual([8, 9]);
  });

  it('restores a hand-added song at the head when the queued block is now empty', () => {
    const cleared = clearQueued(start.queue, 0, start.block);
    const restored = restoreUpcoming(cleared.queue, 0, cleared.block, { id: 9 }, 1, true);
    expect(ids(restored.queue)).toEqual([1, 9, 2, 3, 4]);
    expect(queuedSongs(restored.queue, 0, restored.block).map((s) => s.id)).toEqual([9]);
  });

  it('clamps a hand-added song inside the queued block when the block has shrunk', () => {
    const removed = removeUpcoming(start.queue, 0, start.block, 1);
    // Queue is [1, 8, 2, 3, 4] with block [1, 2); restoring at position 4 clamps into [1, 2].
    const restored = restoreUpcoming(removed.queue, 0, removed.block, { id: 9 }, 4, true);
    expect(ids(restored.queue)).toEqual([1, 8, 9, 2, 3, 4]);
    expect(queuedSongs(restored.queue, 0, restored.block).map((s) => s.id)).toEqual([8, 9]);
  });

  it('restores a base list song back at its position outside the queued block', () => {
    const removed = removeUpcoming(start.queue, 0, start.block, 3);
    const restored = restoreUpcoming(removed.queue, 0, removed.block, { id: 3 }, 3, false);
    expect(ids(restored.queue)).toEqual([1, 8, 9, 2, 3, 4]);
    expect(queuedSongs(restored.queue, 0, restored.block).map((s) => s.id)).toEqual([8, 9]);
  });

  it('keeps a base list song outside the queued block when more songs were added before Undo', () => {
    const removed = removeUpcoming(start.queue, 0, start.block, 2);
    // Adding two more hand-added songs expands the block over position 2.
    const expanded = enqueue(removed.queue, 0, removed.block, songs(10, 11), 'last');
    const restored = restoreUpcoming(expanded.queue, 0, expanded.block, { id: 2 }, 2, false);
    expect(ids(restored.queue)).toEqual([1, 8, 9, 10, 11, 2, 3, 4]);
    expect(queuedSongs(restored.queue, 0, restored.block).map((s) => s.id)).toEqual([8, 9, 10, 11]);
  });

  it('shifts the queued block when restoring a list song before a leading gap', () => {
    const queue = songs(1, 2, 3, 8, 9, 4);
    const removed = removeUpcoming(queue, 0, { from: 3, end: 5 }, 0);
    const restored = restoreUpcoming(removed.queue, 0, removed.block, { id: 2 }, 0, false);
    expect(ids(restored.queue)).toEqual([1, 2, 3, 8, 9, 4]);
    expect(queuedSongs(restored.queue, 0, restored.block).map((s) => s.id)).toEqual([8, 9]);
  });

  it('clamps positions past the end or below zero safely', () => {
    const base = songs(1, 2, 3);
    const pastEnd = restoreUpcoming(base, 0, NO_QUEUED, { id: 9 }, 99, false);
    expect(ids(pastEnd.queue)).toEqual([1, 2, 3, 9]);
    expect(queuedCount(0, pastEnd.block)).toBe(0);

    const negative = restoreUpcoming(base, 0, NO_QUEUED, { id: 9 }, -5, false);
    expect(ids(negative.queue)).toEqual([1, 9, 2, 3]);
    expect(queuedCount(0, negative.block)).toBe(0);
  });
});

describe('moveUpcoming', () => {
  const start = enqueue(songs(1, 2, 3, 4), 0, NO_QUEUED, songs(7, 8, 9), 'last');
  // queue: 1 | 7 8 9 | 2 3 4

  it('keeps an added song added when it is dragged to the end of the run', () => {
    const out = moveUpcoming(start.queue, 0, start.block, 0, 2);
    expect(ids(out.queue)).toEqual([1, 8, 9, 7, 2, 3, 4]);
    expect(queuedSongs(out.queue, 0, out.block).map((s) => s.id)).toEqual([8, 9, 7]);
  });

  it('a list song dropped inside the run becomes an added one', () => {
    const out = moveUpcoming(start.queue, 0, start.block, 4, 1);
    expect(ids(out.queue)).toEqual([1, 7, 3, 8, 9, 2, 4]);
    expect(queuedSongs(out.queue, 0, out.block).map((s) => s.id)).toEqual([7, 3, 8, 9]);
  });

  it('an added song dragged past the run leaves it', () => {
    const out = moveUpcoming(start.queue, 0, start.block, 0, 4);
    expect(ids(out.queue)).toEqual([1, 8, 9, 2, 3, 7, 4]);
    expect(queuedSongs(out.queue, 0, out.block).map((s) => s.id)).toEqual([8, 9]);
  });
});
