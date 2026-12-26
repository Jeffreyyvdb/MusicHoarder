import { describe, expect, it } from 'vitest';
import { startShuffled, unshuffle } from './player-shuffle';

const songs = (...ids: number[]) => ids.map((id) => ({ id }));
const ids = (list: readonly { id: number }[]) => list.map((s) => s.id);

describe('startShuffled', () => {
  it('places the chosen track first, preserves every track once, and never mutates input', () => {
    const list = songs(1, 2, 3, 4, 5, 6);
    const before = ids(list);

    for (const at of [0, 3, 5, undefined]) {
      const out = startShuffled(list, at, () => 0.42);
      expect(out).not.toBe(list);
      expect(ids(list)).toEqual(before);
      expect(out).toHaveLength(list.length);
      if (at !== undefined) expect(out[0].id).toBe(list[at].id);
      expect([...ids(out)].sort((a, b) => a - b)).toEqual(before);
    }

    expect(startShuffled([], 0)).toEqual([]);
    expect(ids(startShuffled(songs(9), 0))).toEqual([9]);
    expect(ids(startShuffled(songs(9, 10), 1))).toEqual([10, 9]);
  });
});

describe('unshuffle', () => {
  const album = songs(1, 2, 3, 4, 5, 6);

  it('carries on in the list order from the playing song, keeping the history', () => {
    // Shuffled 1 → 5 → 3, now on 3: back in order means 4, 5, 6 next.
    const queue = songs(1, 5, 3, 6, 2, 4);
    expect(ids(unshuffle(queue, 2, album))).toEqual([1, 5, 3, 4, 5, 6]);
  });

  it('leaves the queue alone when the playing song is not in the list', () => {
    const queue = songs(90, 2, 1);
    expect(ids(unshuffle(queue, 0, album))).toEqual([90, 2, 1]);
  });
});
