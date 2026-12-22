import { describe, expect, it } from 'vitest';
import { seededOrder } from './api-client';

function* permutations<T>(items: T[]): Generator<T[]> {
  if (items.length <= 1) {
    yield [...items];
    return;
  }
  for (let i = 0; i < items.length; i++)
    for (const rest of permutations([...items.slice(0, i), ...items.slice(i + 1)]))
      yield [items[i], ...rest];
}

describe('seededOrder', () => {
  it('is a permutation that does not depend on input order, for every permutation of 6 keys and 5 seeds', () => {
    const items = ['a', 'b', 'c', 'd', 'e', 'f'];
    const bad: unknown[] = [];
    for (const seed of ['', '0', '2026-11-30:discover', '2026-12-01:discover', 'x\0y']) {
      const reference = seededOrder(items, (k) => k, seed).join(',');
      for (const perm of permutations(items)) {
        const got = seededOrder(perm, (k) => k, seed);
        if (got.join(',') !== reference) bad.push({ seed, perm });
      }
    }
    expect(bad, 'seededOrder(perm(xs)) == seededOrder(xs) for distinct keys').toEqual([]);
  });
});
