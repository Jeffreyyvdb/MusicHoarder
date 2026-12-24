import { afterEach, describe, expect, it, vi } from 'vitest';
import { probeSession } from './session';

vi.mock('#lib/server/api-target.ts', () => ({
  getApiBaseUrl: () => 'http://api.test'
}));

function stubFetch(impl: () => Promise<Response>) {
  vi.stubGlobal('fetch', vi.fn(impl));
  return globalThis.fetch as unknown as ReturnType<typeof vi.fn>;
}

const OWNER = {
  id: 'owner-id',
  email: 'owner@example.com',
  role: 'Admin' as const,
  displayName: 'Owner'
};

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('probeSession', () => {
  it('tells a deleted account from a session that ended', async () => {
    const answers = [
      Response.json({ error: 'account_deleted' }, { status: 401 }),
      Response.json({ error: 'unauthenticated' }, { status: 401 }),
      new Response('<html>', { status: 401 }),
      Response.json({ error: 'account_deleted' }, { status: 503 })
    ];
    stubFetch(async () => answers.shift()!);

    const probe = () => probeSession('mh_session=abc');
    await expect(probe()).resolves.toEqual({ status: 'anonymous', accountDeleted: true });
    await expect(probe()).resolves.toEqual({ status: 'anonymous' });
    await expect(probe()).resolves.toEqual({ status: 'anonymous' });
    await expect(probe()).resolves.toEqual({ status: 'unavailable' });
  });

  it('forwards the cookie header and returns the user on 200', async () => {
    const fetchMock = stubFetch(async () => Response.json(OWNER));

    await expect(probeSession('theme=dark; mh_session=abc')).resolves.toEqual({
      status: 'authenticated',
      user: OWNER
    });

    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toBe('http://api.test/api/auth/me');
    expect((init.headers as Record<string, string>).cookie).toBe('theme=dark; mh_session=abc');
  });
});
