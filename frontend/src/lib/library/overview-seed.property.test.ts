import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';
import { seededOrder } from '#lib/api-client.ts';
import { overviewDailySeed } from './overview-seed.ts';

const day = fc
  .date({ min: new Date(2020, 0, 1), max: new Date(2035, 11, 31), noInvalidDate: true })
  .map((d) => new Date(d.getFullYear(), d.getMonth(), d.getDate()));
const msIntoDay = fc.integer({ min: 0, max: 24 * 60 * 60 * 1000 - 1 });
const userId = fc.option(fc.uuid(), { nil: null });
const shelf = fc.constantFrom('discover', 'new-to-you', 'artists', 'shelves');

/** A local time `ms` into the local day `d`, DST included. */
const at = (d: Date, ms: number) => {
  const t = new Date(d);
  t.setHours(0, 0, 0, ms);
  return t.getDate() === d.getDate()
    ? t
    : new Date(d.getFullYear(), d.getMonth(), d.getDate(), 23, 59);
};

const isRotation = <T>(a: readonly T[], b: readonly T[]) =>
  a.length === b.length && a.some((_, k) => a.every((x, i) => x === b[(i + k) % b.length]));

describe('Overview shelves (#793)', () => {
  it('the seed holds all day for an account and changes the next day', async () => {
    await fc.assert(
      fc.property(userId, day, msIntoDay, msIntoDay, (user, d, a, b) => {
        expect(overviewDailySeed(user, at(d, a))).toBe(overviewDailySeed(user, at(d, b)));
        const next = new Date(d.getFullYear(), d.getMonth(), d.getDate() + 1);
        expect(overviewDailySeed(user, at(next, a))).not.toBe(overviewDailySeed(user, at(d, b)));
      })
    );
  });

  it('the next day’s shelf is a new shuffle, not the same order rotated', async () => {
    await fc.assert(
      fc.property(
        userId,
        day,
        shelf,
        // Ids, not arbitrary strings: keys built from djb2-colliding pairs ("Aa", "B@") hash
        // alike under every seed, so no seed can reorder them.
        fc.uniqueArray(fc.uuid(), { minLength: 12, maxLength: 40 }),
        (user, d, salt, keys) => {
          const next = new Date(d.getFullYear(), d.getMonth(), d.getDate() + 1);
          const today = seededOrder(keys, (k) => k, `${overviewDailySeed(user, d)}:${salt}`);
          const tomorrow = seededOrder(keys, (k) => k, `${overviewDailySeed(user, next)}:${salt}`);
          expect(isRotation(today, tomorrow)).toBe(false);
        }
      )
    );
  });
});
