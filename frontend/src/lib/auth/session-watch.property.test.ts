import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import { classifySession, createSessionWatch } from './session-watch.ts';

const INTERVAL = 60_000;

describe('session watch (57f85f46)', () => {
  it('navigations ask the API at most once per interval, and always once an interval has passed', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.array(fc.integer({ min: 0, max: 90_000 }), { maxLength: 30 }),
        async (gaps) => {
          let clock = 0;
          let checks = 0;
          const watch = createSessionWatch({
            userId: () => 'me',
            check: async () => {
              checks++;
              return { id: 'me' };
            },
            onSignedOut: () => {},
            onSwitched: () => {},
            intervalMs: INTERVAL,
            now: () => clock
          });

          let lastCheck = 0;
          let expected = 0;
          for (const gap of gaps) {
            clock += gap;
            watch.poke();
            for (let i = 0; i < 10; i++) await Promise.resolve();
            if (clock - lastCheck >= INTERVAL) {
              lastCheck = clock;
              expected++;
            }
            expect(checks).toBe(expected);
          }
        }
      )
    );
  });

  it('only a 401 is signed out; a check that could not be made never is', async () => {
    const me = fc.oneof(
      fc.constant(undefined),
      fc.constant(null),
      fc.record({ id: fc.constantFrom('a', 'b', 'c') })
    );
    await fc.assert(
      fc.property(fc.option(fc.constantFrom('a', 'b'), { nil: null }), me, (loaded, answer) => {
        const outcome = classifySession(loaded, answer);
        expect(outcome === 'signed-out').toBe(answer === null);
        if (answer === undefined) expect(outcome).toBe('unknown');
      })
    );
  });
});
