import { describe, expect, it } from 'vitest';
import {
  MAX_REMEMBERED,
  isShuffleOn,
  parseShufflePrefs,
  withShuffle,
  type ShufflePrefs,
  type ShuffleScope
} from './shuffle-prefs.ts';

/**
 * Exhaustive checks of the remembered-shuffle list over a universe of four scopes (one of each
 * kind, plus a second album): every duplicate-free list of them (every order, 65 lists), every
 * scope, on and off. `withShuffle` only compares scopes for equality and appends or filters, so
 * four distinct scopes realise every case shape (absent, present and last, present not last).
 * The cap is checked at its own size, MAX_REMEMBERED, separately.
 */

const UNIVERSE: ShuffleScope[] = ['library', 'album:a', 'album:b', 'playlist:7'];

function* lists(pool: ShuffleScope[]): Generator<ShuffleScope[]> {
  yield [];
  for (const [k, s] of pool.entries()) {
    for (const rest of lists([...pool.slice(0, k), ...pool.slice(k + 1)])) yield [s, ...rest];
  }
}

describe('shuffle-prefs, exhaustive over a four-scope universe', () => {
  it('withShuffle sets exactly that scope, leaves every other one alone, and stays duplicate-free', () => {
    let n = 0;
    for (const prefs of lists(UNIVERSE)) {
      for (const scope of UNIVERSE) {
        for (const on of [true, false]) {
          const out = withShuffle(prefs, scope, on);
          const ctx = `[${prefs.join(' ')}] ${scope}=${on}`;
          expect(isShuffleOn(out, scope), `${ctx}: set`).toBe(on);
          for (const other of UNIVERSE.filter((s) => s !== scope)) {
            expect(isShuffleOn(out, other), `${ctx}: ${other} untouched`).toBe(
              isShuffleOn(prefs, other)
            );
          }
          expect(new Set(out).size, `${ctx}: no duplicates`).toBe(out.length);
          if (on) expect(out.at(-1), `${ctx}: most recent last`).toBe(scope);
          if (isShuffleOn(prefs, scope) === on && (!on || prefs.at(-1) === scope)) {
            expect(out, `${ctx}: the same array when nothing changes`).toBe(prefs);
          }
          expect(parseShufflePrefs(JSON.stringify(out)), `${ctx}: storage round trip`).toEqual(out);
          n++;
        }
      }
    }
    expect(n).toBe(65 * 4 * 2);
  });

  it('at the cap, turning one on forgets exactly the oldest, and never the one just set', () => {
    const full: ShufflePrefs = Array.from(
      { length: MAX_REMEMBERED },
      (_, k): ShuffleScope => `playlist:${k}`
    );
    const fresh = withShuffle(full, 'library', true);
    expect(fresh.length).toBe(MAX_REMEMBERED);
    expect(isShuffleOn(fresh, 'playlist:0')).toBe(false);
    expect(isShuffleOn(fresh, 'library')).toBe(true);
    for (const k of [0, 1, 250, MAX_REMEMBERED - 1]) {
      const again = withShuffle(full, `playlist:${k}`, true);
      expect(again.length, `re-setting playlist:${k} forgets nothing`).toBe(MAX_REMEMBERED);
      expect(again.at(-1)).toBe(`playlist:${k}`);
    }
    expect(parseShufflePrefs(JSON.stringify(fresh))).toEqual(fresh);
  });
});
