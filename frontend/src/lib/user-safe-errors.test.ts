import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  ApiError,
  deletePasskey,
  fetchAlbumDetail,
  fetchCurrentUser,
  fetchLatestVersion,
  fetchWishlist,
  formatEnrichmentStatusLabel,
  getVersion,
  listAccounts,
  listPasskeys,
  removeFriend,
  revokeFriendGrant,
  revokeFriendInvite,
  revokeSongShare,
  signInAsDemo,
  switchAccount
} from '#lib/api-client.ts';
import { SPOTIFY_CALLBACK_ERROR_FALLBACK, mapSpotifyCallbackError } from '#lib/spotify-errors.ts';

afterEach(() => vi.unstubAllGlobals());

function stubResponse(status: number, body: BodyInit | null = null) {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response(body, { status }))
  );
}

async function catchApiError(run: () => Promise<unknown>): Promise<ApiError> {
  const err = await run().catch((e: unknown) => e);
  expect(err).toBeInstanceOf(ApiError);
  return err as ApiError;
}

describe('user-safe ApiError formatting in throwIfFailed', () => {
  it('returns plain-language sentences for 4xx, 5xx, empty JSON, and malformed JSON while keeping diagnostics', async () => {
    stubResponse(500, JSON.stringify({ traceId: 'abc-123', stack: 'System.Exception' }));
    const serverErr = await catchApiError(() => fetchWishlist());
    expect(serverErr.status).toBe(500);
    expect(serverErr.path).toBe('/api/wishlist?offset=0&limit=50');
    expect(serverErr.detail).toContain('traceId');
    expect(serverErr.message).toBe(
      'The server could not complete this request. Try again in a moment.'
    );
    expect(serverErr.message).not.toMatch(/[{}"/]|500|traceId/);

    stubResponse(502, '<html><body>502 Bad Gateway</body></html>');
    const htmlErr = await catchApiError(() => fetchWishlist());
    expect(htmlErr.status).toBe(502);
    expect(htmlErr.path).toBe('/api/wishlist?offset=0&limit=50');
    expect(htmlErr.detail).toContain('502 Bad Gateway');
    expect(htmlErr.message).toBe('The server is temporarily unavailable. Try again in a moment.');
    expect(htmlErr.message).not.toMatch(/<|>|502|\//);

    stubResponse(404, '');
    const notFoundErr = await catchApiError(() => fetchWishlist());
    expect(notFoundErr.status).toBe(404);
    expect(notFoundErr.path).toBe('/api/wishlist?offset=0&limit=50');
    expect(notFoundErr.detail).toBeNull();
    expect(notFoundErr.message).toBe('The requested item could not be found.');

    stubResponse(400, '{invalid-json');
    const badReqErr = await catchApiError(() => fetchWishlist());
    expect(badReqErr.status).toBe(400);
    expect(badReqErr.detail).toBe('{invalid-json');
    expect(badReqErr.message).toBe(
      'The request could not be completed. Check your input and try again.'
    );
  });

  it('maps known error codes to plain-language sentences', async () => {
    stubResponse(403, JSON.stringify({ error: 'demo_read_only' }));
    const demoErr = await catchApiError(() => fetchWishlist());
    expect(demoErr.code).toBe('demo_read_only');
    expect(demoErr.message).toBe('This action is disabled — the demo account is read-only.');

    stubResponse(401, JSON.stringify({ error: 'unauthenticated' }));
    const authErr = await catchApiError(() => fetchWishlist());
    expect(authErr.code).toBe('unauthenticated');
    expect(authErr.message).toBe('Please sign in to continue.');

    stubResponse(429, JSON.stringify({ error: 'rate_limited' }));
    const rateErr = await catchApiError(() => fetchWishlist());
    expect(rateErr.code).toBe('rate_limited');
    expect(rateErr.message).toBe('Too many requests. Please wait a moment and try again.');
  });
});

describe('auth and client helpers throw user-safe ApiErrors', () => {
  it.each([
    ['listAccounts', () => listAccounts(), '/api/auth/accounts'],
    ['switchAccount', () => switchAccount('user-1'), '/api/auth/switch'],
    ['signInAsDemo', () => signInAsDemo(), '/api/auth/demo-login'],
    ['fetchCurrentUser', () => fetchCurrentUser(), '/api/auth/me'],
    ['getVersion', () => getVersion(), '/api/version'],
    ['fetchLatestVersion', () => fetchLatestVersion(), '/api/version/latest'],
    ['fetchAlbumDetail', () => fetchAlbumDetail('M83', 'Hurry Up'), '/api/albums/detail']
  ])(
    '%s formats 4xx, 5xx, and malformed JSON as plain-language ApiError',
    async (_name, call, expectedPath) => {
      stubResponse(500, '');
      const err500 = await catchApiError(call);
      expect(err500.status).toBe(500);
      expect(err500.path).toBe(expectedPath);
      expect(err500.message).toBe(
        'The server could not complete this request. Try again in a moment.'
      );
      expect(err500.message).not.toMatch(/failed:|500|\/api\//i);

      stubResponse(403, 'not-json');
      const err403 = await catchApiError(call);
      expect(err403.status).toBe(403);
      expect(err403.detail).toBe('not-json');
      expect(err403.message).toBe('You do not have permission to do that.');

      stubResponse(503, JSON.stringify({ unexpected: true }));
      const err503 = await catchApiError(call);
      expect(err503.status).toBe(503);
      expect(err503.message).toBe('The server is temporarily unavailable. Try again in a moment.');
      expect(err503.message).not.toContain('unexpected');
    }
  );

  it.each([
    ['revokeSongShare', () => revokeSongShare(7)],
    ['revokeFriendInvite', () => revokeFriendInvite('inv-1')],
    ['removeFriend', () => removeFriend('u-1')],
    ['revokeFriendGrant', () => revokeFriendGrant('u-1', 2)],
    ['listPasskeys', () => listPasskeys()],
    ['deletePasskey', () => deletePasskey('pk-1')]
  ])('%s throws ApiError without HTTP status codes in the message', async (_name, call) => {
    stubResponse(500, '');
    const err = await catchApiError(call);
    expect(err.status).toBe(500);
    expect(err.message).not.toMatch(/\(\d{3}\)/);
    expect(err.message).not.toContain('500');
  });
});

describe('formatEnrichmentStatusLabel', () => {
  it('formats raw backend enums and numeric codes into plain labels', () => {
    expect(formatEnrichmentStatusLabel('NeedsReview')).toBe('Needs review');
    expect(formatEnrichmentStatusLabel('needsreview')).toBe('Needs review');
    expect(formatEnrichmentStatusLabel(2)).toBe('Needs review');
    expect(formatEnrichmentStatusLabel('Matched')).toBe('Matched');
    expect(formatEnrichmentStatusLabel('Complete')).toBe('Matched');
    expect(formatEnrichmentStatusLabel(1)).toBe('Matched');
    expect(formatEnrichmentStatusLabel('Failed')).toBe('Failed');
    expect(formatEnrichmentStatusLabel(3)).toBe('Failed');
    expect(formatEnrichmentStatusLabel('Running')).toBe('Processing');
    expect(formatEnrichmentStatusLabel('Pending')).toBe('Pending');
    expect(formatEnrichmentStatusLabel(0)).toBe('Pending');
    expect(formatEnrichmentStatusLabel(null)).toBe('—');
    expect(formatEnrichmentStatusLabel(undefined)).toBe('—');
    expect(formatEnrichmentStatusLabel('')).toBe('—');
  });
});

describe('mapSpotifyCallbackError', () => {
  it('maps known callback codes to plain-language messages', () => {
    expect(mapSpotifyCallbackError('access_denied')).toContain('cancelled');
    expect(mapSpotifyCallbackError('Invalid or expired OAuth state.')).toContain('expired');
    expect(mapSpotifyCallbackError('Authorization code missing.')).toContain('authorization code');
  });

  it('returns the safe fallback for arbitrary or tampered query values', () => {
    expect(mapSpotifyCallbackError('raw_injected_text')).toBe(SPOTIFY_CALLBACK_ERROR_FALLBACK);
    expect(mapSpotifyCallbackError('<script>alert(1)</script>')).toBe(
      SPOTIFY_CALLBACK_ERROR_FALLBACK
    );
    expect(mapSpotifyCallbackError('__proto__')).toBe(SPOTIFY_CALLBACK_ERROR_FALLBACK);
    expect(mapSpotifyCallbackError('toString')).toBe(SPOTIFY_CALLBACK_ERROR_FALLBACK);
    expect(mapSpotifyCallbackError(null)).toBe(SPOTIFY_CALLBACK_ERROR_FALLBACK);
    expect(mapSpotifyCallbackError('')).toBe(SPOTIFY_CALLBACK_ERROR_FALLBACK);
  });
});
