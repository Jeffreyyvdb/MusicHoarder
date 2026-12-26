import { getApiBaseUrl } from '#lib/server/api-target.ts';
import { APP_HOME } from '#lib/app-home.ts';
import type { RequestHandler } from './$types';

type InviteAcceptErrorKind = 'invalid' | 'transient';

/**
 * The API returns 400 for missing/invalid/expired/consumed tokens (and 404/410 would also be
 * permanent). Everything else (5xx, 429, network errors) is a transient outage the user can retry.
 */
function classifyInviteAcceptStatus(status: number): InviteAcceptErrorKind {
  if (status === 400 || status === 404 || status === 410) return 'invalid';
  return 'transient';
}

/**
 * Invite-accept handler. The page POSTs here (a real form navigation); we forward the token to
 * the API, mirror the resulting Set-Cookie onto the browser, and 303 into the friend surface.
 */
export const POST: RequestHandler = async ({ params, fetch, request }) => {
  const apiBase = getApiBaseUrl().replace(/\/$/, '');
  const invitePath = `/invite/${encodeURIComponent(params.token)}`;

  let response: Response;
  try {
    response = await fetch(`${apiBase}/api/invite/accept`, {
      method: 'POST',
      headers: {
        'content-type': 'application/json',
        // Forward the browser's cookies so a still-signed-in session gets parked by the account
        // switcher instead of silently discarded.
        cookie: request.headers.get('cookie') ?? ''
      },
      body: JSON.stringify({ token: params.token })
    });
  } catch {
    return new Response(null, {
      status: 303,
      headers: { Location: `${invitePath}?error=transient` }
    });
  }

  if (response.status !== 200) {
    const errorParam =
      classifyInviteAcceptStatus(response.status) === 'invalid' ? '1' : 'transient';
    return new Response(null, {
      status: 303,
      headers: { Location: `${invitePath}?error=${errorParam}` }
    });
  }

  const headers = new Headers({ Location: APP_HOME });
  for (const value of response.headers.getSetCookie?.() ?? []) {
    headers.append('set-cookie', value);
  }
  return new Response(null, { status: 303, headers });
};
