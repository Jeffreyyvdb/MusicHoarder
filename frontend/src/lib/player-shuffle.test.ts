import { describe, expect, it } from 'vitest';
import { unshuffle } from './player-shuffle';

const songs = (...ids: number[]) => ids.map((id) => ({ id }));
const ids = (list: readonly { id: number }[]) => list.map((s) => s.id);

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
