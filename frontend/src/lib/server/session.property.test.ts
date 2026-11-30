import * as fc from 'fast-check';
import { afterEach, describe, expect, it, vi } from 'vitest';

import { probeSession } from './session.ts';

vi.mock('#lib/server/api-target.ts', () => ({
  getApiBaseUrl: () => 'http://api.test'
}));

afterEach(() => vi.unstubAllGlobals());

const cookieName = fc.stringMatching(/^[a-z_]{1,10}$/).filter((name) => name !== 'mh_session');
const cookies = fc.array(fc.tuple(cookieName, fc.stringMatching(/^[a-z0-9]{0,6}$/)), {
  maxLength: 3
});
const withSession = fc
  .tuple(cookies, cookies, fc.stringMatching(/^[a-z0-9]{1,8}$/))
  .map(([before, after, token]) =>
    [...before, ['mh_session', token], ...after].map(([k, v]) => `${k}=${v}`).join('; ')
  );

describe('session probe (#374)', () => {
  it('only a 401 signs the caller out; any other failed answer leaves the session standing', async () => {
    const failure = fc.oneof(
      fc.integer({ min: 300, max: 599 }).filter((status) => status !== 401),
      fc.constant('network' as const),
      fc.constant('bad-json' as const)
    );
    await fc.assert(
      fc.asyncProperty(withSession, failure, async (cookie, answer) => {
        vi.stubGlobal(
          'fetch',
          vi.fn(async () => {
            if (answer === 'network') throw new TypeError('fetch failed');
            if (answer === 'bad-json') return new Response('<html>', { status: 200 });
            return new Response(null, { status: answer });
          })
        );
        await expect(probeSession(cookie)).resolves.toEqual({ status: 'unavailable' });
      })
    );
  });

  it('a 401 is anonymous, and a header without the session cookie never asks the API', async () => {
    const lookalike = fc
      .tuple(cookies, fc.constantFrom('x_mh_session', 'mh_session_alts', 'other_mh_session'))
      .map(([rest, name]) => [...rest, [name, 'v']].map(([k, v]) => `${k}=${v}`).join('; '));
    await fc.assert(
      fc.asyncProperty(withSession, lookalike, async (cookie, noSession) => {
        const fetchMock = vi.fn(async () => new Response(null, { status: 401 }));
        vi.stubGlobal('fetch', fetchMock);
        await expect(probeSession(cookie)).resolves.toEqual({ status: 'anonymous' });
        expect(fetchMock).toHaveBeenCalledOnce();
        await expect(probeSession(noSession)).resolves.toEqual({ status: 'anonymous' });
        expect(fetchMock).toHaveBeenCalledOnce();
      })
    );
  });
});
