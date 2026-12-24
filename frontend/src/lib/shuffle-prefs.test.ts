import { describe, expect, it } from 'vitest';
import { isShuffleScope, parseShufflePrefs, shuffleScopes, withShuffle } from './shuffle-prefs';

describe('shuffle prefs', () => {
  it('names one scope per album and per playlist, and one for everything else', () => {
    expect(shuffleScopes.album('Artist|Album')).toBe('album:Artist|Album');
    expect(shuffleScopes.playlist(12)).toBe('playlist:12');
    for (const scope of ['library', 'album:x', 'playlist:3'])
      expect(isShuffleScope(scope)).toBe(true);
    for (const bad of ['', 'album:', 'playlist:x', 'artist:y', 3, null]) {
      expect(isShuffleScope(bad)).toBe(false);
    }
  });

  it('reads back what it stored and drops what it could not have written', () => {
    const prefs = withShuffle(withShuffle([], 'library', true), 'playlist:4', true);
    expect(parseShufflePrefs(JSON.stringify(prefs))).toEqual(['library', 'playlist:4']);
    expect(parseShufflePrefs('{"library":true}')).toEqual([]);
    expect(parseShufflePrefs('not json')).toEqual([]);
    expect(parseShufflePrefs('["library", 5, "artist:x", "library"]')).toEqual(['library']);
  });
});
