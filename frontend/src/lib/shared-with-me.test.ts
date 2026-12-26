import { describe, expect, it } from 'vitest';
import type { AlbumSummary } from '#lib/api/songs.ts';
import { song } from '#lib/testing/library-fixtures.ts';
import { formatGrantorNames, summarizeSharedLibraries } from './shared-with-me.ts';

const person = (userId: string, displayName: string | null) => ({
  userId,
  displayName,
  songCount: 9
});

describe('summarizeSharedLibraries', () => {
  it('counts what each person shares, and keeps someone whose share is empty', () => {
    const a1 = song({ id: 1, sharedByUserId: 'a' });
    const a2 = song({ id: 2, sharedByUserId: 'a' });
    const own = song({ id: 3 });
    const albums = [{ songs: [a1, a2] }, { songs: [own] }] as AlbumSummary[];

    const result = summarizeSharedLibraries(
      [person('a', 'Alex'), person('b', 'Sam')],
      [a1, a2, own],
      albums
    );

    expect(result.map((r) => [r.grantor.userId, r.trackCount, r.albumCount])).toEqual([
      ['a', 2, 1],
      ['b', 0, 0]
    ]);
  });
});

describe('formatGrantorNames', () => {
  it('names one or two people and counts the rest', () => {
    const people = [person('a', 'Alex'), person('b', ' '), person('c', 'Kim')];
    expect(formatGrantorNames([])).toBe('');
    expect(formatGrantorNames(people.slice(0, 2))).toBe('Alex and someone');
    expect(formatGrantorNames(people)).toBe('Alex and 2 others');
  });
});
