import { getApiBaseUrl } from '#lib/server/api-target.ts';
import type { RequestHandler } from './$types';

const ALLOWED_ERROR_CODES = new Set([
  'missing_token',
  'invalid_state',
  'session_failed',
  'callback_failed'
]);

/**
 * Last.fm OAuth callback handler. Last.fm redirects the browser here with `?state=...&token=...`.
 * We forward the query and session cookie to the API server-side with `X-Scrobble-Callback-Mode: json`,
 * then 303-redirect the browser back to Preferences settings.
 */
export const GET: RequestHandler = async ({ url, fetch, request }) => {
  const apiBase = getApiBaseUrl().replace(/\/$/, '');

  const headers: Record<string, string> = { 'X-Scrobble-Callback-Mode': 'json' };
  const cookie = request.headers.get('cookie');
  if (cookie) headers.cookie = cookie;

  let connected = false;
  let errorCode = 'callback_failed';
  try {
    const response = await fetch(`${apiBase}/api/scrobbling/lastfm/callback${url.search}`, {
      headers
    });
    if (response.ok) {
      const body = (await response.json()) as { connected?: boolean; error?: string | null };
      connected = body.connected === true;
      if (typeof body.error === 'string' && ALLOWED_ERROR_CODES.has(body.error)) {
        errorCode = body.error;
      }
    }
  } catch {
    errorCode = 'callback_failed';
  }

  const location = connected
    ? '/settings?tab=preferences&lastfm_connected=1'
    : `/settings?tab=preferences&lastfm_error=${errorCode}`;

  return new Response(null, { status: 303, headers: { Location: location } });
};
