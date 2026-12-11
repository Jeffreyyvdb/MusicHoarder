import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  ApiError,
  copyAlbumDossier,
  copyQualitySongDossier,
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
  removePushDevice,
  removePushSubscription,
  revokeFriendGrant,
  revokeFriendInvite,
  revokeSongShare,
  savePushDevice,
  savePushSubscription,
  signInAsDemo,
  signOut,
  switchAccount,
  unfollowArtist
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

  it.each([
    [400, 'email_required', 'Enter a valid email address.'],
    [
      400,
      'email_is_owner_or_demo',
      'That email belongs to the server owner or demo account and cannot be invited.'
    ],
    [
      500,
      'frontend_base_url_not_configured',
      'The server does not have a public web address configured for invite links.'
    ],
    [
      409,
      'invite_state_changed',
      'This invite was already accepted, revoked, or replaced. Refresh and try again.'
    ],
    [503, 'send_failed', 'Could not send the email. Check your email configuration and try again.'],
    [400, 'last_admin', 'Someone has to stay an administrator.'],
    [400, 'cannot_change_own_capabilities', 'You cannot change your own access.'],
    [400, 'cannot_promote_disabled_account', 'A removed account cannot be made an administrator.'],
    [400, 'unknown_capability', 'That permission is not recognized by this server.']
  ])(
    'maps People API error code %s to plain-language guidance while preserving ApiError.code',
    async (status, code, expectedMessage) => {
      stubResponse(status, JSON.stringify({ error: code }));
      const err = await catchApiError(() => fetchWishlist());
      expect(err.status).toBe(status);
      expect(err.code).toBe(code);
      expect(err.message).toBe(expectedMessage);
      expect(err.message).not.toContain('_');
    }
  );
});

describe('auth and client helpers throw user-safe ApiErrors', () => {
  it.each([
    ['listAccounts', () => listAccounts(), '/api/auth/accounts'],
    ['switchAccount', () => switchAccount('user-1'), '/api/auth/switch'],
    ['signOut', () => signOut(), '/api/auth/logout'],
    ['signOut (all sessions)', () => signOut(true), '/api/auth/logout'],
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

  it('signOut maps 403 demo_read_only to a plain-language ApiError', async () => {
    stubResponse(403, JSON.stringify({ error: 'demo_read_only' }));
    const err = await catchApiError(() => signOut(true));
    expect(err.status).toBe(403);
    expect(err.path).toBe('/api/auth/logout');
    expect(err.code).toBe('demo_read_only');
    expect(err.message).toBe('This action is disabled — the demo account is read-only.');
  });

  it.each([
    ['revokeSongShare', () => revokeSongShare(7)],
    ['revokeFriendInvite', () => revokeFriendInvite('inv-1')],
    ['removeFriend', () => removeFriend('u-1')],
    ['revokeFriendGrant', () => revokeFriendGrant('u-1', 2)],
    ['listPasskeys', () => listPasskeys()],
    ['deletePasskey', () => deletePasskey('pk-1')],
    [
      'savePushSubscription',
      () => savePushSubscription({ endpoint: 'https://push.example/sub' }, 'u-1')
    ],
    ['removePushSubscription', () => removePushSubscription('https://push.example/sub')],
    [
      'savePushDevice',
      () =>
        savePushDevice({
          token: 'tok-1',
          environment: 'production',
          bundleId: 'com.example.mh',
          userId: 'u-1'
        })
    ],
    ['removePushDevice', () => removePushDevice('tok-1')],
    ['unfollowArtist', () => unfollowArtist(42)]
  ])('%s throws ApiError without HTTP status codes in the message', async (_name, call) => {
    stubResponse(500, '');
    const err = await catchApiError(call);
    expect(err.status).toBe(500);
    expect(err.message).not.toMatch(/\(\d{3}\)/);
    expect(err.message).not.toContain('500');
  });

  it('sends expected request options and fallback messages for void endpoints', async () => {
    const fetchMock = vi.fn(async () => new Response(null, { status: 204 }));
    vi.stubGlobal('fetch', fetchMock);

    await savePushSubscription({ endpoint: 'https://push.example/sub' }, 'u-1');
    expect(fetchMock).toHaveBeenLastCalledWith('/api/mh/api/push/subscriptions', {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ endpoint: 'https://push.example/sub', userId: 'u-1' }),
      cache: 'no-store'
    });

    await removePushSubscription('https://push.example/sub');
    expect(fetchMock).toHaveBeenLastCalledWith('/api/mh/api/push/unsubscribe', {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ endpoint: 'https://push.example/sub' }),
      keepalive: true,
      cache: 'no-store'
    });

    const device = {
      token: 'tok-1',
      environment: 'production' as const,
      bundleId: 'com.example.mh',
      userId: 'u-1'
    };
    await savePushDevice(device);
    expect(fetchMock).toHaveBeenLastCalledWith('/api/mh/api/push/devices', {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify(device),
      cache: 'no-store'
    });

    await removePushDevice('tok-1');
    expect(fetchMock).toHaveBeenLastCalledWith('/api/mh/api/push/devices/remove', {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ token: 'tok-1' }),
      keepalive: true,
      cache: 'no-store'
    });

    await unfollowArtist(42);
    expect(fetchMock).toHaveBeenLastCalledWith('/api/mh/api/artists/following/42', {
      method: 'DELETE',
      cache: 'no-store'
    });

    await signInAsDemo();
    expect(fetchMock).toHaveBeenLastCalledWith('/api/mh/api/auth/demo-login', {
      method: 'POST',
      cache: 'no-store'
    });

    await deletePasskey('a/b+c');
    expect(fetchMock).toHaveBeenLastCalledWith('/api/mh/api/auth/webauthn/credentials/a%2Fb%2Bc', {
      method: 'DELETE',
      cache: 'no-store'
    });

    stubResponse(500, '');
    const saveSubErr = await catchApiError(() =>
      savePushSubscription({ endpoint: 'https://push.example/sub' }, 'u-1')
    );
    expect(saveSubErr.path).toBe('/api/push/subscriptions');
    expect(saveSubErr.message).toBe('Could not turn on notifications. Try again in a moment.');

    const removeSubErr = await catchApiError(() =>
      removePushSubscription('https://push.example/sub')
    );
    expect(removeSubErr.path).toBe('/api/push/unsubscribe');
    expect(removeSubErr.message).toBe('Could not turn off notifications. Try again in a moment.');

    const saveDevErr = await catchApiError(() => savePushDevice(device));
    expect(saveDevErr.path).toBe('/api/push/devices');
    expect(saveDevErr.message).toBe('Could not turn on notifications. Try again in a moment.');

    const removeDevErr = await catchApiError(() => removePushDevice('tok-1'));
    expect(removeDevErr.path).toBe('/api/push/devices/remove');
    expect(removeDevErr.message).toBe('Could not turn off notifications. Try again in a moment.');

    const unfollowErr = await catchApiError(() => unfollowArtist(42));
    expect(unfollowErr.path).toBe('/api/artists/following/42');
    expect(unfollowErr.message).toBe(
      'The server could not complete this request. Try again in a moment.'
    );

    const deletePasskeyErr = await catchApiError(() => deletePasskey('a/b+c'));
    expect(deletePasskeyErr.path).toBe('/api/auth/webauthn/credentials/a%2Fb%2Bc');
    expect(deletePasskeyErr.message).toBe('Could not remove this passkey. Try again in a moment.');
  });
});

describe('dossier clipboard helpers', () => {
  it.each([
    [
      'copyAlbumDossier',
      () => copyAlbumDossier('M83', 'Hurry Up'),
      '/api/mh/api/albums/quality/export?artist=M83&album=Hurry+Up',
      { artist: 'M83', album: 'Hurry Up', grade: 'A' }
    ],
    [
      'copyQualitySongDossier',
      () => copyQualitySongDossier(99),
      '/api/mh/api/quality/export/songs/99',
      { songId: 99, verdict: 'excellent' }
    ]
  ])(
    '%s initiates ClipboardItem write synchronously and formats pretty JSON',
    async (_name, call, expectedUrl, payload) => {
      let resolveFetch!: (res: Response) => void;
      const fetchMock = vi.fn(
        () =>
          new Promise<Response>((resolve) => {
            resolveFetch = resolve;
          })
      );
      vi.stubGlobal('fetch', fetchMock);

      class FakeClipboardItem {
        constructor(public items: Record<string, Promise<Blob>>) {}
      }
      const write = vi.fn(async (items: FakeClipboardItem[]) => {
        const blob = await items[0].items['text/plain'];
        expect(blob.type).toBe('text/plain');
        expect(await blob.text()).toBe(JSON.stringify(payload, null, 2));
      });
      vi.stubGlobal('ClipboardItem', FakeClipboardItem);
      vi.stubGlobal('navigator', { clipboard: { write } });

      const pending = call();
      expect(fetchMock).toHaveBeenCalledWith(
        expectedUrl,
        expect.objectContaining({ cache: 'no-store' })
      );
      expect(write).toHaveBeenCalledTimes(1);

      resolveFetch(new Response(JSON.stringify(payload), { status: 200 }));
      await pending;
    }
  );

  it.each([
    [
      'copyAlbumDossier',
      () => copyAlbumDossier('M83', 'Hurry Up'),
      '/api/mh/api/albums/quality/export?artist=M83&album=Hurry+Up',
      { artist: 'M83', album: 'Hurry Up', grade: 'A' }
    ],
    [
      'copyQualitySongDossier',
      () => copyQualitySongDossier(99),
      '/api/mh/api/quality/export/songs/99',
      { songId: 99, verdict: 'excellent' }
    ]
  ])(
    '%s falls back to navigator.clipboard.writeText when ClipboardItem is unavailable',
    async (_name, call, expectedUrl, payload) => {
      const fetchMock = vi.fn(async () => new Response(JSON.stringify(payload), { status: 200 }));
      vi.stubGlobal('fetch', fetchMock);

      const writeText = vi.fn(async () => {});
      vi.stubGlobal('ClipboardItem', undefined);
      vi.stubGlobal('navigator', { clipboard: { writeText } });

      await call();
      expect(fetchMock).toHaveBeenCalledWith(
        expectedUrl,
        expect.objectContaining({ cache: 'no-store' })
      );
      expect(writeText).toHaveBeenCalledWith(JSON.stringify(payload, null, 2));
    }
  );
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
