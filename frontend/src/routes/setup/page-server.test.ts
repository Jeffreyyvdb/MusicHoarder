import { beforeEach, describe, expect, it, vi } from 'vitest';
import { APP_HOME } from '#lib/app-home.ts';

const { probeSession } = vi.hoisted(() => ({
  probeSession: vi.fn()
}));

vi.mock('#lib/server/session.ts', () => ({ probeSession }));

import { load } from './+page.server.ts';

function fakeEvent() {
  return {
    request: new Request('http://localhost/setup', {
      headers: { cookie: 'mh_session=test', 'user-agent': 'vitest' }
    })
  } as Parameters<typeof load>[0];
}

describe('/setup +page.server.ts', () => {
  beforeEach(() => {
    probeSession.mockReset();
  });

  it('redirects unauthenticated visitors to /login', async () => {
    probeSession.mockResolvedValue({ status: 'unauthenticated' });
    await expect(load(fakeEvent())).rejects.toMatchObject({
      status: 303,
      location: '/login'
    });
  });

  it('redirects non-admin members to APP_HOME', async () => {
    probeSession.mockResolvedValue({
      status: 'authenticated',
      user: { id: 'u-1', email: 'member@local', role: 'Member', isAdmin: false }
    });
    await expect(load(fakeEvent())).rejects.toMatchObject({
      status: 303,
      location: APP_HOME
    });
  });

  it('redirects demo users to APP_HOME', async () => {
    probeSession.mockResolvedValue({
      status: 'authenticated',
      user: { id: 'u-demo', email: 'demo@local', role: 'Demo', isAdmin: false }
    });
    await expect(load(fakeEvent())).rejects.toMatchObject({
      status: 303,
      location: APP_HOME
    });
  });

  it('allows admin users into the setup wizard', async () => {
    const admin = { id: 'u-admin', email: 'admin@local', role: 'Admin', isAdmin: true };
    probeSession.mockResolvedValue({ status: 'authenticated', user: admin });
    await expect(load(fakeEvent())).resolves.toEqual({ user: admin });
  });
});
