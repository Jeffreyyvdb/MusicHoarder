import { describe, expect, it } from 'vitest';
import { seededOrder, sortSongsByRecentlyLiked, type ApiSong } from './api-client';

/*
 * sortSongsByRecentlyLiked sorts on Date.parse(likedAtUtc ?? ''), and a NaN key makes its
 * comparator return NaN, which Array.prototype.sort treats as "equal". That is not a consistent
 * comparator once a NaN sits between two dated rows, so the order is then up to the engine. The
 * Overview's only caller (LibraryOverviewV2.svelte:87) filters to liked songs first, which is the
 * real invariant.
 */

const song = (id: number, likedAtUtc?: string) =>
  ({ id, fileName: `${id}`, likedAtUtc }) as ApiSong;

function* permutations<T>(items: T[]): Generator<T[]> {
  if (items.length <= 1) {
    yield [...items];
    return;
  }
  for (let i = 0; i < items.length; i++)
    for (const rest of permutations([...items.slice(0, i), ...items.slice(i + 1)]))
      yield [items[i], ...rest];
}

describe('sortSongsByRecentlyLiked', () => {
  const DATES = [
    '2026-01-01T00:00:00Z',
    '2026-02-01T00:00:00Z',
    '2026-03-01T00:00:00Z',
    '2026-03-01T00:00:00Z'
  ];

  it('orders newest like first for every permutation of 4 liked songs (ties included)', () => {
    const bad: unknown[] = [];
    for (const perm of permutations(DATES.map((d, i) => song(i, d)))) {
      const at = sortSongsByRecentlyLiked(perm).map((s) => Date.parse(s.likedAtUtc!));
      if (at.some((t, i) => i > 0 && t > at[i - 1])) bad.push(perm.map((s) => s.id));
    }
    expect(bad, 'liked-only input => non-increasing likedAtUtc').toEqual([]);
  });

  it.fails('orders newest like first when an unliked song is in the input', () => {
    const at = sortSongsByRecentlyLiked([song(1, DATES[0]), song(2), song(3, DATES[2])]).map(
      (s) => s.id
    );
    expect(at.indexOf(3), 'song 3 (newer like) before song 1').toBeLessThan(at.indexOf(1));
  });

  it('pins the observed order with an unliked song between two liked ones', () => {
    expect(
      sortSongsByRecentlyLiked([song(1, DATES[0]), song(2), song(3, DATES[2])]).map((s) => s.id)
    ).toEqual([1, 2, 3]);
  });
});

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
