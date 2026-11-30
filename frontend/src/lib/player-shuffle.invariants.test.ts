import { describe, expect, it } from 'vitest';
import { shuffleUpcoming, shuffled, startShuffled, unshuffle, type Rng } from './player-shuffle.ts';

/**
 * Exhaustive checks of `#lib/player-shuffle` over every draw sequence the shuffle can make. For a
 * list of n items Fisher–Yates draws j in [0, i] for i = n-1..1; an rng that returns
 * (j + 0.5) / (i + 1) makes it draw exactly j, so enumerating every j-vector enumerates every
 * execution of the real function. Lists up to 6 items (720 executions each); the code only swaps
 * by index, so no larger list has a different shape. That `Math.floor(r * (i + 1))` lies in
 * [0, i] for every double r in [0, 1) is proved separately (invariants/sliceA/floor_draw.py).
 */

interface Song {
  id: number;
}

const MAX = 6;
const list = (n: number): Song[] => Array.from({ length: n }, (_, k) => ({ id: k + 1 }));

function* drawVectors(n: number): Generator<number[]> {
  if (n <= 1) {
    yield [];
    return;
  }
  const bounds = Array.from({ length: n - 1 }, (_, k) => n - k);
  const v = new Array<number>(bounds.length).fill(0);
  while (true) {
    yield [...v];
    let k = v.length - 1;
    while (k >= 0 && ++v[k] === bounds[k]) v[k--] = 0;
    if (k < 0) return;
  }
}

function scripted(draws: number[], bounds: number[]): Rng {
  let k = 0;
  return () => {
    const r = (draws[k] + 0.5) / bounds[k];
    k++;
    return r;
  };
}

const key = (xs: readonly Song[]) => xs.map((s) => s.id).join(',');

describe('player-shuffle, exhaustive over every draw sequence', () => {
  it('shuffled is a bijection from draw sequences onto permutations (uniform given a uniform rng)', () => {
    for (let n = 0; n <= MAX; n++) {
      const items = list(n);
      const bounds = Array.from({ length: Math.max(0, n - 1) }, (_, k) => n - k);
      const seen = new Map<string, number>();
      for (const v of drawVectors(n)) {
        const out = shuffled(items, scripted(v, bounds));
        expect(
          [...out].sort((a, b) => a.id - b.id),
          `n=${n} draws=${v.join(',')}: a permutation`
        ).toEqual(items);
        seen.set(key(out), (seen.get(key(out)) ?? 0) + 1);
      }
      const factorial = [1, 1, 2, 6, 24, 120, 720][n];
      expect(seen.size, `n=${n}: every permutation is reachable`).toBe(factorial);
      expect(
        [...seen.values()].every((c) => c === 1),
        `n=${n}: each exactly once`
      ).toBe(true);
      expect(key(items), `n=${n}: the input is left alone`).toBe(key(list(n)));
    }
  });

  it('shuffleUpcoming keeps the history and the current song, and permutes only what follows', () => {
    for (let n = 1; n <= MAX; n++) {
      const queue = list(n);
      for (let index = -1; index < n; index++) {
        const rest = n - index - 1;
        const bounds = Array.from({ length: Math.max(0, rest - 1) }, (_, k) => rest - k);
        for (const v of drawVectors(index < 0 ? 0 : rest)) {
          const out = shuffleUpcoming(queue, index, scripted(v, bounds));
          const ctx = `n=${n} index=${index} draws=${v.join(',')}`;
          if (index < 0) {
            expect(out, `${ctx}: nothing loaded, nothing moves`).toEqual(queue);
            continue;
          }
          expect(out.slice(0, index + 1), `${ctx}: history kept`).toEqual(
            queue.slice(0, index + 1)
          );
          expect(
            out.slice(index + 1).sort((a, b) => a.id - b.id),
            `${ctx}: the rest is a permutation`
          ).toEqual(queue.slice(index + 1));
        }
      }
    }
  });

  it('startShuffled starts at the tapped song (or a drawn one) and holds every song once', () => {
    for (let n = 0; n <= MAX; n++) {
      const items = list(n);
      for (const index of [undefined, ...Array.from({ length: n }, (_, k) => k)]) {
        for (const first of [0, 0.5, 0.999999]) {
          const out = startShuffled(items, index, () => first);
          const ctx = `n=${n} index=${index} rng=${first}`;
          if (n === 0) {
            expect(out, ctx).toEqual([]);
            continue;
          }
          const at = index ?? Math.floor(first * n);
          expect(out[0], `${ctx}: starts at the chosen song`).toBe(items[at]);
          expect(
            [...out].sort((a, b) => a.id - b.id),
            `${ctx}: every song once`
          ).toEqual(items);
        }
      }
    }
  });

  it('unshuffle after shuffleUpcoming gives back the list, with station additions after it, for every permutation', () => {
    for (let n = 1; n <= MAX; n++) {
      const original = list(n);
      for (let index = 0; index < n; index++) {
        const rest = n - index - 1;
        const bounds = Array.from({ length: Math.max(0, rest - 1) }, (_, k) => rest - k);
        for (const v of drawVectors(rest)) {
          for (const extra of [0, 1, 2]) {
            const station = Array.from({ length: extra }, (_, k) => ({ id: 50 + k }));
            const queue = [...shuffleUpcoming(original, index, scripted(v, bounds)), ...station];
            const out = unshuffle(queue, index, original);
            expect(out, `n=${n} index=${index} draws=${v.join(',')} station=${extra}`).toEqual([
              ...original,
              ...station
            ]);
          }
        }
      }
    }
  });
});
