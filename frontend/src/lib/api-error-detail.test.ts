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
      'requests_need_hosted_storage',
      'This server keeps one shared music folder, so it cannot download music into your own library.'
    ]
  ])('shows the detail of a %s problem and carries its code', async (errorCode, detail) => {
    respond(409, { type: 'about:blank', title: 'Conflict', status: 409, detail, errorCode });
    const err = await fetchWishlist().catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ApiError);
    expect(err).toMatchObject({ message: detail, code: errorCode, status: 409 });
  });

  it('shows the detail of a problem that names no code', async () => {
    respond(409, { title: 'Conflict', status: 409, detail: 'Not now.' });
    const err = await fetchWishlist().catch((e: unknown) => e);
    expect(err).toMatchObject({ message: 'Not now.', code: null, status: 409 });
  });

  it('keeps reading an error code before a detail, as before', async () => {
    respond(400, { error: 'verification_failed', detail: 'stack trace' });
    const err = await fetchWishlist().catch((e: unknown) => e);
    expect((err as ApiError).message).toBe('verification failed');
  });
});
