import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';
import { createWakeGuard, SLEEP_GAP_MS, WAKE_GUARD_MS } from './wake-guard.ts';

const event = fc.oneof(
  fc.record({ kind: fc.constant('pass' as const), ms: fc.integer({ min: 0, max: 20_000 }) }),
  fc.record({
    kind: fc.constant('sleep' as const),
    ms: fc.oneof(
      fc.integer({ min: 0, max: SLEEP_GAP_MS }),
      fc.integer({ min: SLEEP_GAP_MS + 1, max: 8 * 60 * 60 * 1000 }),
      fc.integer({ min: -60 * 60 * 1000, max: 0 })
    )
  }),
  fc.constant({ kind: 'hint' as const }),
  fc.constant({ kind: 'play' as const })
);

describe('wake guard (f50d89cb)', () => {
  it('a play is put down to a wake exactly when the machine slept since the clocks were last read, under five seconds ago', async () => {
    await fc.assert(
      fc.property(fc.array(event, { maxLength: 30 }), (events) => {
        let wall = 1_700_000_000_000;
        let mono = 1_000;
        const guard = createWakeGuard({ wall: () => wall, mono: () => mono });

        let sleptSinceRead = 0;
        let wokeAt = Number.NEGATIVE_INFINITY;
        const read = () => {
          if (sleptSinceRead > SLEEP_GAP_MS) wokeAt = mono;
          sleptSinceRead = 0;
        };
        for (const e of events) {
          if (e.kind === 'pass') {
            wall += e.ms;
            mono += e.ms;
          } else if (e.kind === 'sleep') {
            wall += e.ms;
            sleptSinceRead += e.ms;
          } else if (e.kind === 'hint') {
            guard.check();
            read();
          } else {
            read();
            expect(guard.justWoke()).toBe(mono < wokeAt + WAKE_GUARD_MS);
          }
        }
      })
    );
  });
});
