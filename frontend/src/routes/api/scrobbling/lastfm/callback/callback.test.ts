import { describe, expect, it, vi } from 'vitest';

vi.mock('#lib/server/api-target.ts', () => ({
  getApiBaseUrl: () => 'http://api.internal:5142/'
}));

const { GET: handleGet } = await import('./+server.ts');

describe('Last.fm OAuth callback redirect', () => {
  it('redirects to /settings?tab=preferences&lastfm_connected=1 on success', async () => {
    const fetchMock = vi.fn().mockResolvedValue(
      new Response(JSON.stringify({ connected: true }), {
        status: 200,
        headers: { 'content-type': 'application/json' }
      })
    );

    const response = await handleGet({
      url: new URL('http://localhost/api/scrobbling/lastfm/callback?state=abc&token=xyz'),
      fetch: fetchMock,
      request: new Request('http://localhost/api/scrobbling/lastfm/callback?state=abc&token=xyz', {
        headers: { cookie: 'mh_session=test' }
      })
    } as never);

    expect(fetchMock).toHaveBeenCalledWith(
      'http://api.internal:5142/api/scrobbling/lastfm/callback?state=abc&token=xyz',
      {
        headers: {
          'X-Scrobble-Callback-Mode': 'json',
          cookie: 'mh_session=test'
        }
      }
    );
    expect(response.status).toBe(303);
    expect(response.headers.get('Location')).toBe('/settings?tab=preferences&lastfm_connected=1');
  });

  it('redirects to /settings?tab=preferences&lastfm_error=<code> for allowlisted error codes', async () => {
    const fetchMock = vi.fn().mockResolvedValue(
      new Response(JSON.stringify({ connected: false, error: 'invalid_state' }), {
        status: 200,
        headers: { 'content-type': 'application/json' }
      })
    );

    const response = await handleGet({
      url: new URL('http://localhost/api/scrobbling/lastfm/callback?state=bad&token=abc'),
      fetch: fetchMock,
      request: new Request('http://localhost/api/scrobbling/lastfm/callback?state=bad&token=abc')
    } as never);

    expect(response.status).toBe(303);
    expect(response.headers.get('Location')).toBe(
      '/settings?tab=preferences&lastfm_error=invalid_state'
    );
  });

  it('falls back to callback_failed for non-allowlisted errors or non-OK responses', async () => {
    const fetchMock = vi.fn().mockResolvedValue(
      new Response(JSON.stringify({ connected: false, error: 'Invalid token' }), {
        status: 400,
        headers: { 'content-type': 'application/json' }
      })
    );

    const response = await handleGet({
      url: new URL('http://localhost/api/scrobbling/lastfm/callback?state=abc&token=bad'),
      fetch: fetchMock,
      request: new Request('http://localhost/api/scrobbling/lastfm/callback?state=abc&token=bad')
    } as never);

    expect(response.status).toBe(303);
    expect(response.headers.get('Location')).toBe(
      '/settings?tab=preferences&lastfm_error=callback_failed'
    );
  });
});
