import { beforeEach, describe, expect, it, vi } from 'vitest';
import { APP_HOME } from '#lib/app-home.ts';

const nav = vi.hoisted(() => ({
  goto: vi.fn<(url: string) => Promise<void>>(async () => {})
}));

const pageState = vi.hoisted(() => ({
  data: { sessionRole: null as 'Admin' | 'Member' | 'Demo' | null }
}));

vi.mock('$app/navigation', () => ({ goto: nav.goto }));
vi.mock('$app/state', () => ({ page: pageState }));

import { createPrimaryCta } from '#lib/components/landing/cta.svelte.ts';

describe('createPrimaryCta', () => {
  beforeEach(() => {
    nav.goto.mockClear();
    pageState.data.sessionRole = null;
  });

  it('signs in as demo via POST /api/mh/api/auth/demo-login with cache no-store when signed out', async () => {
    const fetchMock = vi.fn(async () => new Response(null, { status: 204 }));
    vi.stubGlobal('fetch', fetchMock);

    const cta = createPrimaryCta({
      signedOutLabel: 'Try the live demo',
      shortSignedOutLabel: 'Live demo'
    });

    expect(cta.label).toBe('Try the live demo');
    expect(cta.shortLabel).toBe('Live demo');
    expect(cta.busy).toBe(false);

    await cta.activate();

    expect(fetchMock).toHaveBeenCalledExactlyOnceWith('/api/mh/api/auth/demo-login', {
      method: 'POST',
      cache: 'no-store'
    });
    expect(nav.goto).toHaveBeenCalledWith(APP_HOME);
    expect(cta.busy).toBe(false);
  });

  it('redirects to /login when demo login fails', async () => {
    const fetchMock = vi.fn(async () => new Response(null, { status: 503 }));
    vi.stubGlobal('fetch', fetchMock);

    const cta = createPrimaryCta({ signedOutLabel: 'Try the live demo' });
    await cta.activate();

    expect(fetchMock).toHaveBeenCalledOnce();
    expect(nav.goto).toHaveBeenCalledWith('/login');
    expect(cta.busy).toBe(false);
  });

  it.each([
    ['Admin', 'Open your library'],
    ['Member', 'Open shared music'],
    ['Demo', 'Continue the demo']
  ] as const)(
    'navigates straight to APP_HOME without calling demo-login when already signed in as %s',
    async (role, expectedLabel) => {
      pageState.data.sessionRole = role;
      const fetchMock = vi.fn(async () => new Response(null, { status: 204 }));
      vi.stubGlobal('fetch', fetchMock);

      const cta = createPrimaryCta({
        signedOutLabel: 'Try the live demo',
        shortSignedInLabel: 'Open app'
      });

      expect(cta.label).toBe(expectedLabel);
      expect(cta.shortLabel).toBe('Open app');

      await cta.activate();

      expect(fetchMock).not.toHaveBeenCalled();
      expect(nav.goto).toHaveBeenCalledWith(APP_HOME);
    }
  );
});
