import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import { isRefusal } from './refusal.ts';

describe('isRefusal (c1efcc25)', () => {
  it('is a refusal exactly for a 4xx other than a timeout or a rate limit', async () => {
    await fc.assert(
      fc.property(
        fc.oneof(fc.integer({ min: 0, max: 999 }), fc.constantFrom(399, 400, 408, 429, 499, 500)),
        (status) => {
          const expected = status >= 400 && status < 500 && status !== 408 && status !== 429;
          expect(isRefusal({ status })).toBe(expected);
        }
      )
    );
  });

  it('a request that never got an answer is never a refusal', async () => {
    await fc.assert(
      fc.property(
        fc.oneof(
          fc.constant(null),
          fc.constant(undefined),
          fc.string(),
          fc.record({ message: fc.string() }),
          fc.record({ status: fc.oneof(fc.string(), fc.constant(null), fc.constant(Number.NaN)) })
        ),
        (err) => {
          expect(isRefusal(err)).toBe(false);
        }
      )
    );
  });
});
