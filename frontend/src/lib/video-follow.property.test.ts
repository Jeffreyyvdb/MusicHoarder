import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';
import { BACKDROP_GIVE_UP_S, DRIFT_TOLERANCE_S, createVideoFollower } from './video-follow.ts';

const TICK_MS = 100;

/** Ticks of a follower at 10 Hz: the audio advances `played` seconds of its own per tick. */
const ticks = fc.array(
  fc.record({
    played: fc.constantFrom(0, 0.05, 0.1, 0.1, 0.1),
    videoOffset: fc.double({ min: -3, max: 3, noNaN: true }),
    seeking: fc.boolean()
  }),
  { minLength: 1, maxLength: 80 }
);

describe('music video follower', () => {
  it('never sends a second seek while one is still on its way (#748)', async () => {
    await fc.assert(
      fc.property(ticks, (steps) => {
        const follower = createVideoFollower();
        let mapped = 10;
        let now = 0;
        for (const { played, videoOffset, seeking } of steps) {
          mapped += played;
          now += TICK_MS;
          const step = follower.step({ videoTime: mapped + videoOffset, seeking, mapped, now });
          expect(seeking && step.kind === 'seek').toBe(false);
        }
      })
    );
  });

  it('a backdrop gives up once its video has been out of step for the give-up span of audio played, stalls not counted (#748, #765)', async () => {
    // Play runs of 10 Hz ticks, each followed by a stall: wall time passes, the audio does not move.
    const runs = fc.array(
      fc.record({
        ticks: fc.integer({ min: 1, max: 45 }),
        stallMs: fc.oneof(fc.constant(0), fc.integer({ min: 1100, max: 6000 }))
      }),
      { minLength: 1, maxLength: 12 }
    );
    const lag = fc.double({ min: DRIFT_TOLERANCE_S + 0.05, max: 5, noNaN: true });
    await fc.assert(
      fc.property(runs, lag, fc.boolean(), (plan, behind, seeking) => {
        const follower = createVideoFollower({ giveUpAfterS: BACKDROP_GIVE_UP_S });
        let mapped = 30;
        let now = 0;
        let outOfStep: number | null = null;
        const tick = (played: number, elapsedMs: number) => {
          const previous = mapped;
          mapped += played;
          now += elapsedMs;
          outOfStep = outOfStep === null ? 0 : outOfStep + (mapped - previous);
          const step = follower.step({ videoTime: mapped - behind, seeking, mapped, now });
          expect(step.kind === 'give-up').toBe(outOfStep >= BACKDROP_GIVE_UP_S);
          return step.kind === 'give-up';
        };
        for (const run of plan) {
          for (let i = 0; i < run.ticks; i++) if (tick(0.1, TICK_MS)) return;
          if (run.stallMs > 0 && tick(0, run.stallMs)) return;
        }
      })
    );
  });
});
