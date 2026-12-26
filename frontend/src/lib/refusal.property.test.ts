import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import { isRefusal } from './refusal.ts';

describe('isRefusal (c1efcc25)', () => {
  it.each([400, 404, 499])('calls %i a refusal', (status) => {
    expect(isRefusal({ status })).toBe(true);
  });

  it.each([399, 408, 429, 500])('does not call %i a refusal', (status) => {
    expect(isRefusal({ status })).toBe(false);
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
