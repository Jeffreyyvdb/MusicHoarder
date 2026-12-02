import { afterEach, describe, expect, it, vi } from 'vitest';
import { ApiError, fetchWishlist } from '#lib/api-client.ts';

afterEach(() => vi.unstubAllGlobals());

function respond(status: number, body: unknown) {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response(JSON.stringify(body), { status }))
  );
}

describe('a refused request', () => {
  it.each([
    [
      409,
      { title: 'Conflict', status: 409, detail: 'This instance does not host member libraries.' }
    ],
    [429, { title: 'Too Many Requests', status: 429, detail: 'You have 50 requests waiting.' }]
  ])('shows the problem detail of a %s', async (status, body) => {
    respond(status, body);
    const err = await fetchWishlist().catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ApiError);
    expect((err as ApiError).message).toBe(body.detail);
    expect((err as ApiError).status).toBe(status);
  });

  it('keeps reading an error code before a detail, as before', async () => {
    respond(400, { error: 'verification_failed', detail: 'stack trace' });
    const err = await fetchWishlist().catch((e: unknown) => e);
    expect((err as ApiError).message).toBe('verification failed');
  });
});
