import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const { getPasskeyAssertionMock, signalUnknownPasskeyMock } = vi.hoisted(() => ({
  getPasskeyAssertionMock: vi.fn(),
  signalUnknownPasskeyMock: vi.fn()
}));

vi.mock('#lib/webauthn-client.ts', () => ({
  getPasskeyAssertion: getPasskeyAssertionMock,
  signalUnknownPasskey: signalUnknownPasskeyMock
}));

import {
  loginWithPasskey,
  PasskeyRefusedError,
  requestMagicLink,
  UnknownPasskeyError
} from './login-client.ts';

function jsonResponse(status: number, body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'content-type': 'application/json' }
  });
}

describe('requestMagicLink', () => {
  const fetchMock = vi.fn<typeof fetch>();

  beforeEach(() => {
    vi.stubGlobal('fetch', fetchMock);
    fetchMock.mockReset();
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('returns magicLinkUrl and magicLinkInLogs on 200', async () => {
    fetchMock.mockResolvedValueOnce(
      jsonResponse(200, {
        magicLinkUrl: 'https://example.test/auth/verify?token=abc',
        magicLinkInLogs: true
      })
    );

    const result = await requestMagicLink('user@example.test');

    expect(result).toEqual({
      ok: true,
      magicLinkUrl: 'https://example.test/auth/verify?token=abc',
      magicLinkInLogs: true
    });
    expect(fetchMock).toHaveBeenCalledWith('/api/mh/api/auth/request-link', {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ email: 'user@example.test' }),
      cache: 'no-store'
    });
  });

  it('defaults magicLinkUrl to null and magicLinkInLogs to false when omitted', async () => {
    fetchMock.mockResolvedValueOnce(new Response('', { status: 200 }));

    const result = await requestMagicLink('user@example.test');

    expect(result).toEqual({
      ok: true,
      magicLinkUrl: null,
      magicLinkInLogs: false
    });
  });

  it('returns { ok: false } when the server responds with 503', async () => {
    fetchMock.mockResolvedValueOnce(new Response('Mail provider unavailable', { status: 503 }));

    const result = await requestMagicLink('user@example.test');

    expect(result).toEqual({ ok: false });
  });

  it('returns { ok: false } for any other refusal', async () => {
    fetchMock.mockResolvedValueOnce(
      jsonResponse(500, { error: 'frontend_base_url_not_configured' })
    );

    expect(await requestMagicLink('user@example.test')).toEqual({ ok: false });
  });

  it('throws when only the proxy answered', async () => {
    fetchMock.mockResolvedValueOnce(new Response('', { status: 504 }));

    await expect(requestMagicLink('user@example.test')).rejects.toThrow('504');
  });

  it('sends client: "app" when fromApp is true', async () => {
    fetchMock.mockResolvedValueOnce(jsonResponse(200, {}));

    const result = await requestMagicLink('user@example.test', { fromApp: true });

    expect(result).toEqual({
      ok: true,
      magicLinkUrl: null,
      magicLinkInLogs: false
    });
    expect(fetchMock).toHaveBeenCalledWith('/api/mh/api/auth/request-link', {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ email: 'user@example.test', client: 'app' }),
      cache: 'no-store'
    });
  });
});

describe('loginWithPasskey', () => {
  const fetchMock = vi.fn<typeof fetch>();

  beforeEach(() => {
    vi.stubGlobal('fetch', fetchMock);
    fetchMock.mockReset();
    getPasskeyAssertionMock.mockReset();
    signalUnknownPasskeyMock.mockReset();
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('forwards AbortSignal through begin and getPasskeyAssertion and completes sign-in', async () => {
    const controller = new AbortController();
    const beginOptions = { challenge: 'abc', rpId: 'music.example.test' };
    const assertion = { id: 'cred-123', rawId: 'cred-123', type: 'public-key' };

    fetchMock
      .mockResolvedValueOnce(jsonResponse(200, beginOptions))
      .mockResolvedValueOnce(new Response(null, { status: 200 }));
    getPasskeyAssertionMock.mockResolvedValueOnce(assertion);

    await loginWithPasskey({ mediation: 'conditional', signal: controller.signal });

    expect(fetchMock).toHaveBeenNthCalledWith(1, '/api/mh/api/auth/webauthn/authenticate/begin', {
      method: 'POST',
      cache: 'no-store',
      signal: controller.signal
    });
    expect(getPasskeyAssertionMock).toHaveBeenCalledWith(beginOptions, {
      mediation: 'conditional',
      signal: controller.signal
    });
    expect(fetchMock).toHaveBeenNthCalledWith(
      2,
      '/api/mh/api/auth/webauthn/authenticate/complete',
      {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify(assertion),
        cache: 'no-store'
      }
    );
    expect(signalUnknownPasskeyMock).not.toHaveBeenCalled();
  });

  it('signals the password manager and throws UnknownPasskeyError on unknown_credential', async () => {
    const beginOptions = { challenge: 'abc', rpId: 'music.example.test' };
    const assertion = { id: 'cred-removed', rawId: 'cred-removed', type: 'public-key' };

    fetchMock
      .mockResolvedValueOnce(jsonResponse(200, beginOptions))
      .mockResolvedValueOnce(jsonResponse(401, { error: 'unknown_credential' }));
    getPasskeyAssertionMock.mockResolvedValueOnce(assertion);
    signalUnknownPasskeyMock.mockResolvedValueOnce(undefined);

    const err = await loginWithPasskey().catch((e: unknown) => e);

    expect(signalUnknownPasskeyMock).toHaveBeenCalledWith('music.example.test', 'cred-removed');
    expect(err).toBeInstanceOf(UnknownPasskeyError);
    expect(err).toBeInstanceOf(PasskeyRefusedError);
    expect((err as Error).message).toBe(
      'That passkey was removed from its account. Sign in another way, then add a new one.'
    );
  });

  it('throws PasskeyRefusedError (not UnknownPasskeyError) on other complete failures', async () => {
    const beginOptions = { challenge: 'abc', rpId: 'music.example.test' };
    const assertion = { id: 'cred-123', rawId: 'cred-123', type: 'public-key' };

    fetchMock
      .mockResolvedValueOnce(jsonResponse(200, beginOptions))
      .mockResolvedValueOnce(jsonResponse(401, { error: 'invalid_assertion' }));
    getPasskeyAssertionMock.mockResolvedValueOnce(assertion);

    const err = await loginWithPasskey().catch((e: unknown) => e);

    expect(signalUnknownPasskeyMock).not.toHaveBeenCalled();
    expect(err).toBeInstanceOf(PasskeyRefusedError);
    expect(err).not.toBeInstanceOf(UnknownPasskeyError);
    expect((err as Error).message).toBe('Passkey sign-in failed.');
  });
});
