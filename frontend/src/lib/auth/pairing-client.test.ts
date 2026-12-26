import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  createPairingToken,
  exchangePairingToken,
  initiateQuickConnect,
  pollQuickConnect,
  respondQuickConnect
} from './pairing-client.ts';

describe('pairing-client', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  const post = (body?: unknown) =>
    expect.objectContaining({
      method: 'POST',
      ...(body ? { body: JSON.stringify(body) } : {})
    });

  it('creates a pairing token and returns pairUrl and expiry', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          ok: true,
          token: 'raw-token-123',
          origin: 'https://music.example.com',
          pairUrl: 'musichoarder://pair?url=https%3A%2F%2Fmusic.example.com&token=raw-token-123',
          expiresAtUtc: '2026-12-24T21:15:00Z',
          ttlSeconds: 300
        }),
        { status: 200, headers: { 'content-type': 'application/json' } }
      )
    );

    const res = await createPairingToken();
    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(fetchMock).toHaveBeenCalledWith(
      expect.stringContaining('/api/auth/pairing/create'),
      post()
    );
    expect(res).toEqual({
      ok: true,
      token: 'raw-token-123',
      origin: 'https://music.example.com',
      pairUrl: 'musichoarder://pair?url=https%3A%2F%2Fmusic.example.com&token=raw-token-123',
      expiresAtUtc: '2026-12-24T21:15:00Z',
      ttlSeconds: 300
    });
  });

  it('exchanges a pairing token and surfaces error codes on failure', async () => {
    const fetchMock = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(new Response(JSON.stringify({ ok: true }), { status: 200 }))
      .mockResolvedValueOnce(
        new Response(JSON.stringify({ error: 'invalid_token' }), { status: 400 })
      );

    expect(await exchangePairingToken('valid-token')).toEqual({ ok: true });
    expect(await exchangePairingToken('replayed-token')).toEqual({
      ok: false,
      code: 'invalid_token',
      status: 400
    });
    expect(fetchMock).toHaveBeenNthCalledWith(
      1,
      expect.stringContaining('/api/auth/pairing/exchange'),
      post({ token: 'valid-token' })
    );
  });

  it('initiates, approves, and polls Quick Connect states', async () => {
    const fetchMock = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(
        new Response(
          JSON.stringify({
            ok: true,
            code: '482915',
            secret: 'secret-abc',
            expiresAtUtc: '2026-12-24T21:15:00Z',
            ttlSeconds: 300
          }),
          { status: 200 }
        )
      )
      .mockResolvedValueOnce(
        new Response(JSON.stringify({ status: 'pending', expiresAtUtc: '2026-12-24T21:15:00Z' }), {
          status: 200
        })
      )
      .mockResolvedValueOnce(
        new Response(JSON.stringify({ ok: true, status: 'approved' }), { status: 200 })
      )
      .mockResolvedValueOnce(
        new Response(JSON.stringify({ status: 'approved', ok: true }), { status: 200 })
      );

    const init = await initiateQuickConnect();
    expect(init.ok).toBe(true);
    if (!init.ok) return;
    expect(init.code).toBe('482915');

    const pending = await pollQuickConnect(init.secret);
    expect(pending.status).toBe('pending');

    const approved = await respondQuickConnect('482915', true);
    expect(approved).toEqual({ ok: true, status: 'approved' });

    const done = await pollQuickConnect(init.secret);
    expect(done).toEqual({ status: 'approved' });

    const sent: [string, unknown?][] = [
      ['initiate'],
      ['poll', { secret: 'secret-abc' }],
      ['approve', { code: '482915', approve: true }]
    ];
    sent.forEach(([path, body], i) =>
      expect(fetchMock).toHaveBeenNthCalledWith(
        i + 1,
        expect.stringContaining(`/api/auth/quick-connect/${path}`),
        post(body)
      )
    );
  });
});
