import { beforeEach, describe, expect, it, vi } from 'vitest';
import { MAX_RECENT, recentSearches } from './recent-searches.svelte';

const store = new Map<string, string>();
beforeEach(() => {
  store.clear();
  vi.stubGlobal('localStorage', {
    getItem: (key: string) => store.get(key) ?? null,
    setItem: (key: string, value: string) => void store.set(key, value)
  });
  return () => vi.unstubAllGlobals();
});

describe('recentSearches', () => {
  it('keeps the latest searches of one account, newest first and once each', () => {
    for (const q of ['a', 'b', 'c', 'd', 'e', 'f', 'C ']) recentSearches.remember('u1', q);
    expect(recentSearches.of('u1')).toEqual(['C', 'f', 'e', 'd', 'b']);
    expect(recentSearches.of('u1')).toHaveLength(MAX_RECENT);
    expect(recentSearches.of('u2')).toEqual([]);
  });

  it('reads what an earlier visit stored, and forgets it on clear', () => {
    store.set('mh:palette-recent:u3', JSON.stringify(['drake', 7]));
    expect(recentSearches.of('u3')).toEqual(['drake']);
    recentSearches.clear('u3');
    expect(recentSearches.of('u3')).toEqual([]);
    expect(store.get('mh:palette-recent:u3')).toBe('[]');
  });
});
