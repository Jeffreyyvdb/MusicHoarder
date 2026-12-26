import { describe, expect, it } from 'vitest';
import { buildOwnedIndex, isInLibrary } from '#lib/catalog-match.ts';

const index = buildOwnedIndex([
  { title: 'Beyoncé’s Song', artist: 'Beyoncé' },
  { title: 'Best Friend', artist: 'Saweetie; Doja Cat', artists: 'Saweetie; Doja Cat' },
  { title: 'Not Mine', artist: 'Someone', sharedByUserId: 'u1' },
  { title: null, artist: 'Nobody' }
]);

describe('isInLibrary', () => {
  it('matches across case, accents and punctuation', () => {
    expect(isInLibrary(index, { title: 'BEYONCES SONG!', artist: 'beyonce' })).toBe(true);
  });

  it('matches a result by the lead of a multi-artist credit', () => {
    expect(isInLibrary(index, { title: 'Best Friend', artist: 'Saweetie' })).toBe(true);
  });

  it('does not match a different artist with the same title', () => {
    expect(isInLibrary(index, { title: 'Best Friend', artist: 'Negative Approach' })).toBe(false);
  });

  it('does not count a song shared by someone else', () => {
    expect(isInLibrary(index, { title: 'Not Mine', artist: 'Someone' })).toBe(false);
  });

  it('never matches a result whose title or artist folds to nothing', () => {
    expect(isInLibrary(index, { title: '???', artist: 'Beyoncé' })).toBe(false);
  });

  it('memoizes the index per songs array reference and rebuilds for a new array', () => {
    const rows = [
      { title: 'Song A', artist: 'Artist One', artists: 'Artist One' },
      { title: 'Song B', artist: 'Artist One & Artist Two', artists: 'Artist One; Artist Two' }
    ];
    const first = buildOwnedIndex(rows);
    const second = buildOwnedIndex(rows);
    expect(second).toBe(first);
    expect(isInLibrary(first, { title: 'Song A', artist: 'Artist One' })).toBe(true);
    expect(isInLibrary(first, { title: 'Song B', artist: 'Artist One' })).toBe(true);
    expect(isInLibrary(first, { title: 'Song B', artist: 'Artist One & Artist Two' })).toBe(true);

    const rebuilt = buildOwnedIndex([...rows]);
    expect(rebuilt).not.toBe(first);
    expect(isInLibrary(rebuilt, { title: 'Song A', artist: 'Artist One' })).toBe(true);
  });
});
