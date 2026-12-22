import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { APP_HOME } from '#lib/app-home.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import {
  classifyInviteLoadError,
  INVITE_RETRY_OUTAGE_ANNOUNCEMENT,
  INVITE_RETRY_START_ANNOUNCEMENT,
  runInviteRetry
} from './invite-error.ts';
import { load, type InvitePeek } from './+page.ts';
import { POST as acceptPost } from './accept/+server.ts';

const pageState = vi.hoisted(() => ({
  url: new URL('http://localhost/invite/tok-1'),
  state: {}
}));

vi.mock('$app/state', () => ({
  page: pageState
}));

vi.mock('$app/navigation', () => ({
  goto: vi.fn(),
  invalidateAll: vi.fn()
}));

import InvitePage from './+page.svelte';

const sampleInvite: InvitePeek = {
  inviterName: 'Alex',
  email: 'friend@example.com'
};

function makeLoadEvent(token: string, fetchMock: typeof fetch) {
  return {
    params: { token },
    fetch: fetchMock
  } as unknown as Parameters<typeof load>[0];
}

function makeAcceptEvent(token: string, fetchMock: typeof fetch, cookie = '') {
  return {
    params: { token },
    fetch: fetchMock,
    request: new Request(`http://localhost/invite/${encodeURIComponent(token)}/accept`, {
      method: 'POST',
      headers: cookie ? { cookie } : undefined
    })
  } as unknown as Parameters<typeof acceptPost>[0];
}

describe('invite peek load and error classification', () => {
  it('returns the invite with null errorKind on HTTP 200', async () => {
    const fetchFn = vi.fn(async () => new Response(JSON.stringify(sampleInvite), { status: 200 }));
    await expect(
      load(makeLoadEvent('tok-200', fetchFn as unknown as typeof fetch))
    ).resolves.toEqual({
      token: 'tok-200',
      invite: sampleInvite,
      errorKind: null
    });
  });

  it('classifies HTTP 404 and 410 as not_found', async () => {
    for (const status of [404, 410]) {
      expect(classifyInviteLoadError(status)).toBe('not_found');
      const fetchFn = vi.fn(async () => new Response(null, { status }));
      await expect(
        load(makeLoadEvent('gone', fetchFn as unknown as typeof fetch))
      ).resolves.toEqual({
        token: 'gone',
        invite: null,
        errorKind: 'not_found'
      });
    }
  });

  it('classifies HTTP 400, 429, 5xx, network rejections, and malformed JSON as transient', async () => {
    for (const status of [400, 429, 500, 502, 503]) {
      expect(classifyInviteLoadError(status)).toBe('transient');
      const fetchFn = vi.fn(async () => new Response(null, { status }));
      await expect(
        load(makeLoadEvent('outage', fetchFn as unknown as typeof fetch))
      ).resolves.toEqual({
        token: 'outage',
        invite: null,
        errorKind: 'transient'
      });
    }

    const offlineFetch = vi.fn(async () => {
      throw new TypeError('Failed to fetch');
    });
    await expect(
      load(makeLoadEvent('offline', offlineFetch as unknown as typeof fetch))
    ).resolves.toEqual({
      token: 'offline',
      invite: null,
      errorKind: 'transient'
    });

    const badJsonFetch = vi.fn(async () => new Response('<html>502</html>', { status: 200 }));
    await expect(
      load(makeLoadEvent('bad-json', badJsonFetch as unknown as typeof fetch))
    ).resolves.toEqual({
      token: 'bad-json',
      invite: null,
      errorKind: 'transient'
    });
  });
});

describe('invite accept POST handler and error classification', () => {
  it('redirects to APP_HOME and mirrors Set-Cookie headers on HTTP 200', async () => {
    const fetchFn = vi.fn(async () => {
      const headers = new Headers();
      headers.append('set-cookie', 'mh_session=abc; Path=/; HttpOnly');
      headers.append('set-cookie', 'mh_other=xyz; Path=/');
      return new Response(JSON.stringify({ ok: true }), { status: 200, headers });
    });

    const response = await acceptPost(
      makeAcceptEvent('valid-token', fetchFn as unknown as typeof fetch, 'mh_session=old')
    );
    expect(response.status).toBe(303);
    expect(response.headers.get('location')).toBe(APP_HOME);
    expect(response.headers.getSetCookie()).toEqual([
      'mh_session=abc; Path=/; HttpOnly',
      'mh_other=xyz; Path=/'
    ]);
  });

  it('redirects HTTP 400, 404, and 410 to ?error=1', async () => {
    for (const status of [400, 404, 410]) {
      const fetchFn = vi.fn(async () => new Response(null, { status }));
      const response = await acceptPost(
        makeAcceptEvent('bad/token', fetchFn as unknown as typeof fetch)
      );
      expect(response.status).toBe(303);
      expect(response.headers.get('location')).toBe('/invite/bad%2Ftoken?error=1');
    }
  });

  it('redirects HTTP 429, 5xx, and network rejections to ?error=transient', async () => {
    for (const status of [429, 500, 502, 503]) {
      const fetchFn = vi.fn(async () => new Response(null, { status }));
      const response = await acceptPost(
        makeAcceptEvent('outage-token', fetchFn as unknown as typeof fetch)
      );
      expect(response.status).toBe(303);
      expect(response.headers.get('location')).toBe('/invite/outage-token?error=transient');
    }

    const offlineFetch = vi.fn(async () => {
      throw new TypeError('connect ECONNREFUSED');
    });
    const response = await acceptPost(
      makeAcceptEvent('offline-token', offlineFetch as unknown as typeof fetch)
    );
    expect(response.status).toBe(303);
    expect(response.headers.get('location')).toBe('/invite/offline-token?error=transient');
  });
});

describe('invite page rendering', () => {
  it('renders a retryable outage screen on transient peek failures', () => {
    pageState.url = new URL('http://localhost/invite/tok-1');
    const { body } = render(InvitePage, {
      props: {
        data: { appVersion: null, token: 'tok-1', invite: null, errorKind: 'transient' }
      }
    });
    expect(body).toContain('Couldn’t load this invite');
    expect(body).toContain('Retry');
    expect(body).toContain('Go to sign in');
    expect(body).not.toContain('This invite isn’t valid anymore');
  });

  it('keeps the invite form visible with an inline alert when ?error=transient is present', () => {
    pageState.url = new URL('http://localhost/invite/tok-1?error=transient');
    const { body } = render(InvitePage, {
      props: {
        data: { appVersion: null, token: 'tok-1', invite: sampleInvite, errorKind: null }
      }
    });
    expect(body).toContain('You’re invited');
    expect(body).toContain('Accept invite');
    expect(body).toContain('role="alert"');
    expect(body).toContain('Couldn’t accept this invite right now.');
  });

  it('gives ?error=1 precedence over transient load errors and valid peeks', () => {
    pageState.url = new URL('http://localhost/invite/tok-1?error=1');
    const transientRender = render(InvitePage, {
      props: {
        data: { appVersion: null, token: 'tok-1', invite: null, errorKind: 'transient' }
      }
    });
    expect(transientRender.body).toContain('This invite isn’t valid anymore');
    expect(transientRender.body).not.toContain('Retry');

    const loadedRender = render(InvitePage, {
      props: {
        data: { appVersion: null, token: 'tok-1', invite: sampleInvite, errorKind: null }
      }
    });
    expect(loadedRender.body).toContain('This invite isn’t valid anymore');
    expect(loadedRender.body).not.toContain('Accept invite');
  });
});

describe('invite outage retry announcements', () => {
  beforeEach(() => {
    liveAnnouncer.reset();
  });

  afterEach(() => {
    vi.restoreAllMocks();
    liveAnnouncer.reset();
  });

  it('announces retry start politely and persistent outage failure assertively', async () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');
    let retrying = false;
    const clearTransientQueryParam = vi.fn(async () => {});

    await runInviteRetry({
      isRetrying: () => retrying,
      setRetrying: (value) => {
        retrying = value;
      },
      reload: async () => {
        expect(retrying).toBe(true);
      },
      hasRecoveredInvite: () => false,
      isTransientOutage: () => true,
      clearTransientQueryParam
    });

    expect(retrying).toBe(false);
    expect(clearTransientQueryParam).not.toHaveBeenCalled();
    expect(spy).toHaveBeenNthCalledWith(1, INVITE_RETRY_START_ANNOUNCEMENT, {
      politeness: 'polite',
      channel: 'invite-retry'
    });
    expect(spy).toHaveBeenNthCalledWith(2, INVITE_RETRY_OUTAGE_ANNOUNCEMENT, {
      politeness: 'assertive',
      channel: 'invite-retry-error'
    });
    expect(liveAnnouncer.assertiveMessage).toBe(INVITE_RETRY_OUTAGE_ANNOUNCEMENT);
  });

  it('does not announce outage failure when retry recovers the invite', async () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');
    let retrying = false;
    let recovered = false;
    const clearTransientQueryParam = vi.fn(async () => {});

    await runInviteRetry({
      isRetrying: () => retrying,
      setRetrying: (value) => {
        retrying = value;
      },
      reload: async () => {
        recovered = true;
      },
      hasRecoveredInvite: () => recovered,
      isTransientOutage: () => !recovered,
      clearTransientQueryParam
    });

    expect(retrying).toBe(false);
    expect(clearTransientQueryParam).toHaveBeenCalledTimes(1);
    expect(spy).toHaveBeenCalledExactlyOnceWith(INVITE_RETRY_START_ANNOUNCEMENT, {
      politeness: 'polite',
      channel: 'invite-retry'
    });
    expect(liveAnnouncer.assertiveMessage).toBe('');
  });

  it('resets retrying and announces persistent outage even if reload rejects', async () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');
    let retrying = false;

    await expect(
      runInviteRetry({
        isRetrying: () => retrying,
        setRetrying: (value) => {
          retrying = value;
        },
        reload: async () => {
          throw new Error('Network offline');
        },
        hasRecoveredInvite: () => false,
        isTransientOutage: () => true,
        clearTransientQueryParam: async () => {}
      })
    ).rejects.toThrow('Network offline');

    expect(retrying).toBe(false);
    expect(spy).toHaveBeenNthCalledWith(1, INVITE_RETRY_START_ANNOUNCEMENT, {
      politeness: 'polite',
      channel: 'invite-retry'
    });
    expect(spy).toHaveBeenNthCalledWith(2, INVITE_RETRY_OUTAGE_ANNOUNCEMENT, {
      politeness: 'assertive',
      channel: 'invite-retry-error'
    });
  });
});
