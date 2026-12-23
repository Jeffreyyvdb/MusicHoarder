import { getApiBaseUrl } from '#lib/server/api-target.ts';
import type { RequestHandler } from './$types';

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
  let errorMessage: string | null = null;
  try {
    const response = await fetch(`${apiBase}/api/scrobbling/lastfm/callback${url.search}`, {
      headers
    });
    const body = (await response.json()) as { connected?: boolean; error?: string | null };
    connected = body.connected === true;
    errorMessage = body.error ?? null;
  } catch {
    errorMessage = 'Could not complete Last.fm connection.';
  }

  const location = connected
    ? '/settings?tab=preferences&lastfm_connected=1'
    : `/settings?tab=preferences&lastfm_error=${encodeURIComponent(errorMessage ?? 'Could not complete Last.fm connection.')}`;

  return new Response(null, { status: 303, headers: { Location: location } });
};
