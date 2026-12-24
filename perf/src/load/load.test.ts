import { describe, expect, test } from 'bun:test';
import { differingFields, maskedHash, movedWithTheClock } from './contract.ts';
import { regressions, type Duel } from './versus.ts';

const answer = (at: number, total: number) => maskedHash({ at, total }, ['$.at']);
const side = (p95: number, p99: number) => ({
  p50: 1,
  p95,
  p99,
  requests: 1,
  errors: 0,
  dropped: 0
});
const duel = (p99: [number, number], p95: [number, number]): Duel => ({
  route: 'r',
  before: side(p95[0], p99[0]),
  after: side(p95[1], p99[1]),
  p99Ratio: p99[1] / p99[0],
  p95Ratio: p95[1] / p95[0],
  p99Range: [1, 1],
  rounds: 3,
  noisy: false,
  foreignCores: 0
});

test('an endpoint that answers far fewer requests has regressed, however fast those were', () => {
  const starved = duel([10, 5], [8, 4]);
  starved.before.requests = 60;
  starved.after.requests = 1;
  expect(regressions([starved])).toEqual(['r']);
});

describe('the contract lock', () => {
  test('calls a difference drift only when the original build moved as well', () => {
    expect(movedWithTheClock('A', 'B', 'B')).toBe(true);
    // Wrong once under load and right when asked again: the original never moved.
    expect(movedWithTheClock('A', 'A', 'A')).toBe(false);
    expect(movedWithTheClock('A', 'B', 'C')).toBe(false);
    expect(movedWithTheClock('A', undefined, 'A')).toBe(false);
  });

  test('names the fields two answers differ in, whatever their place in a list', () => {
    const a = {
      at: 1,
      rows: [
        { id: 1, seen: 'x' },
        { id: 2, seen: 'y' }
      ]
    };
    const b = {
      at: 2,
      rows: [
        { id: 1, seen: 'z' },
        { id: 2, seen: 'y' }
      ]
    };
    expect(differingFields(a, b)).toEqual(['$.at', '$.rows[].seen']);
  });

  test('sees a missing field, a reordered one and a shorter list', () => {
    expect(differingFields({ a: 1 }, { a: 1, b: 2 })).toEqual(['$']);
    expect(differingFields({ a: 1, b: 2 }, { b: 2, a: 1 })).toEqual(['$']);
    expect(differingFields({ rows: [1, 2] }, { rows: [1] })).toEqual(['$.rows']);
  });

  test('leaves out only the fields that differ by themselves', () => {
    expect(answer(1, 5)).toBe(answer(2, 5));
    expect(answer(1, 5)).not.toBe(answer(1, 6));
  });
});

describe('the load gate', () => {
  test('flags an endpoint whose p99 or p95 is worse by more than the noise', () => {
    expect(regressions([duel([20, 40], [10, 10])])).toEqual(['r']);
    expect(regressions([duel([20, 20], [5, 15])])).toEqual(['r']);
  });

  test('passes one that is faster, a few percent slower, or slower by a hair', () => {
    expect(regressions([duel([40, 20], [15, 5])])).toEqual([]);
    expect(regressions([duel([20, 23], [10, 11])])).toEqual([]);
    expect(regressions([duel([0.5, 1.2], [0.3, 0.9])])).toEqual([]);
  });
});
