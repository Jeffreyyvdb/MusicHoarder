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
