import * as fc from 'fast-check';
import { describe, expect, it, vi } from 'vitest';
import { noteAppSignInRequested, takeAppSignInRequest } from './app-sign-in.ts';

const WAIT_MS = 20 * 60 * 1000;

const event = fc.record({
  kind: fc.constantFrom('ask' as const, 'link' as const),
  after: fc.oneof(
    fc.integer({ min: 0, max: 60 * 1000 }),
    fc.integer({ min: 60 * 1000, max: 30 * 60 * 1000 }),
    fc.constantFrom(WAIT_MS - 1, WAIT_MS, WAIT_MS + 1)
  )
});

describe('sign-in hand-off into the app (8a79ffb6)', () => {
  it('a link is taken only once per request made here, and only while that request is under twenty minutes old', async () => {
    await fc.assert(
      fc.property(
        fc.integer({ min: 1, max: 2e12 }),
        fc.array(event, { maxLength: 20 }),
        (t0, events) => {
          const items = new Map<string, string>();
          vi.stubGlobal('localStorage', {
            getItem: (key: string) => items.get(key) ?? null,
            setItem: (key: string, value: string) => void items.set(key, value),
            removeItem: (key: string) => void items.delete(key)
          });
          let now = t0;
          let askedAt: number | null = null;
          for (const { kind, after } of events) {
            now += after;
            if (kind === 'ask') {
              noteAppSignInRequested(now);
              askedAt = now;
            } else {
              const fresh = askedAt !== null && now - askedAt <= WAIT_MS;
              expect(takeAppSignInRequest(now)).toBe(fresh);
              askedAt = null;
            }
          }
        }
      )
    );
  });
});
