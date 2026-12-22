import { isRedirect } from '@sveltejs/kit';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { APP_HOME } from '#lib/app-home.ts';

const probeSessionMock = vi.fn();
const probeSetupStatusMock = vi.fn();

vi.mock('#lib/server/session.ts', () => ({
  probeSession: (...args: unknown[]) => probeSessionMock(...args),
  probeSetupStatus: (...args: unknown[]) => probeSetupStatusMock(...args)
}));

import { load } from './+page.server.ts';

const authenticatedAdmin = {
  status: 'authenticated' as const,
  user: {
    id: 'user-1',
    email: 'owner@example.com',
    role: 'Admin' as const,
    displayName: 'Owner',
    capabilities: ['ManageLibrary'] as const
  }
};

function callLoad(path: string) {
  return load({
    request: new Request(`https://music.example.com${path}`, {
      headers: { cookie: 'mh_session=abc', 'user-agent': 'MusicHoarderApp' }
    }),
    url: new URL(`https://music.example.com${path}`)
  } as Parameters<typeof load>[0]);
}

beforeEach(() => {
  probeSessionMock.mockReset();
  probeSetupStatusMock.mockReset();
  probeSetupStatusMock.mockResolvedValue({
    setupRequired: false,
    passwordLoginEnabled: false
  });
});

describe('login +page.server.ts', () => {
  it('redirects authenticated non-demo users to APP_HOME on normal /login visits', async () => {
    probeSessionMock.mockResolvedValue(authenticatedAdmin);

    let thrown: unknown;
    try {
      await callLoad('/login');
    } catch (err) {
      thrown = err;
    }

    expect(isRedirect(thrown)).toBe(true);
    if (isRedirect(thrown)) {
      expect(thrown.status).toBe(303);
      expect(thrown.location).toBe(APP_HOME);
    }
  });

  it('renders the login form without redirecting when ?reauth=1 is present', async () => {
    probeSessionMock.mockResolvedValue(authenticatedAdmin);

    const data = await callLoad('/login?reauth=1');

    expect(data).toEqual({
      inApp: true,
      switching: false,
      currentUser: null,
      setupRequired: false,
      passwordLoginEnabled: false
    });
  });

  it('still redirects when ?reauth has a value other than 1', async () => {
    probeSessionMock.mockResolvedValue(authenticatedAdmin);

    let thrown: unknown;
    try {
      await callLoad('/login?reauth=0');
    } catch (err) {
      thrown = err;
    }

    expect(isRedirect(thrown)).toBe(true);
  });

  it('keeps ?switch rendering add-account mode for authenticated users', async () => {
    probeSessionMock.mockResolvedValue(authenticatedAdmin);
    probeSetupStatusMock.mockResolvedValue({
      setupRequired: true,
      passwordLoginEnabled: true
    });

    const data = await callLoad('/login?switch');

    expect(data).toEqual({
      inApp: true,
      switching: true,
      currentUser: authenticatedAdmin.user,
      setupRequired: false,
      passwordLoginEnabled: true
    });
  });

  it('renders the login form for unauthenticated users on /login?reauth=1', async () => {
    probeSessionMock.mockResolvedValue({ status: 'unauthenticated' });

    const data = await callLoad('/login?reauth=1');

    expect(data).toEqual({
      inApp: true,
      switching: false,
      currentUser: null,
      setupRequired: false,
      passwordLoginEnabled: false
    });
  });

  it('forwards setupRequired and passwordLoginEnabled from setup-status for anonymous visitors', async () => {
    probeSessionMock.mockResolvedValue({ status: 'anonymous' });
    probeSetupStatusMock.mockResolvedValue({
      setupRequired: true,
      passwordLoginEnabled: false
    });

    const data = await callLoad('/login');

    expect(data).toEqual({
      inApp: true,
      switching: false,
      currentUser: null,
      setupRequired: true,
      passwordLoginEnabled: false
    });
  });
});
