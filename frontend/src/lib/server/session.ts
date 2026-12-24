import { getApiBaseUrl } from '#lib/server/api-target.ts';
import type { SessionRole, SessionUser } from '#lib/auth/session-types.ts';

export type { SessionRole, SessionUser };

export const SESSION_COOKIE = 'mh_session';

/** Matches the session cookie in a raw `Cookie` header without matching `x_mh_session=` etc. */
const SESSION_COOKIE_PATTERN = new RegExp(`(?:^|;\\s*)${SESSION_COOKIE}=`);

/** Whether a raw `Cookie` header carries a session cookie at all (valid or not). */
export function hasSessionCookie(cookieHeader: string | null | undefined): cookieHeader is string {
  return !!cookieHeader && SESSION_COOKIE_PATTERN.test(cookieHeader);
}

/**
 * The three genuinely different answers to "is this request signed in?".
 *
 * `unavailable` is the one that matters: it means we could not reach the API to ask, which is
 * *not* the same as being signed out. Collapsing it into `anonymous` is what made a slow or
 * restarting API look like a logged-out user and bounce people to /login with a perfectly valid
 * session cookie still in their browser.
 */
export type SessionProbe =
  /** `accountDeleted`: this browser held a session of an account that has been deleted since. */
  | { status: 'anonymous'; accountDeleted?: true }
  | { status: 'authenticated'; user: SessionUser }
  | { status: 'unavailable' };

export interface ProbeSessionOptions {
  userAgent?: string | null;
  /** Time-box the API call. Keep it short on public pages, longer on the app's auth gate. */
  timeoutMs?: number;
}

/**
 * Asks the API who the caller is, by forwarding their cookie header.
 *
 * Returns `anonymous` without any network call when no session cookie is present, so anonymous
 * traffic on the marketing page never pays for an API round-trip.
 */
export async function probeSession(
  cookieHeader: string | null | undefined,
  { userAgent = null, timeoutMs = 8000 }: ProbeSessionOptions = {}
): Promise<SessionProbe> {
  if (!hasSessionCookie(cookieHeader)) {
    return { status: 'anonymous' };
  }

  const apiBase = getApiBaseUrl().replace(/\/$/, '');

  let response: Response;
  try {
    response = await fetch(`${apiBase}/api/auth/me`, {
      headers: { cookie: cookieHeader, 'user-agent': userAgent ?? '' },
      signal: AbortSignal.timeout(timeoutMs)
    });
  } catch {
    // Timeout or network error — the session may well still be valid.
    return { status: 'unavailable' };
  }

  // Only a 401 is the API telling us the session is genuinely no good.
  if (response.status === 401) {
    const body = (await response.json().catch(() => null)) as { error?: unknown } | null;
    return body?.error === 'account_deleted'
      ? { status: 'anonymous', accountDeleted: true }
      : { status: 'anonymous' };
  }
  if (!response.ok) return { status: 'unavailable' };

  try {
    return { status: 'authenticated', user: (await response.json()) as SessionUser };
  } catch {
    return { status: 'unavailable' };
  }
}

export interface SetupStatus {
  setupRequired: boolean;
  passwordLoginEnabled: boolean;
}

const DEFAULT_SETUP_STATUS: SetupStatus = {
  setupRequired: false,
  passwordLoginEnabled: false
};

/**
 * Queries `GET /api/auth/setup-status` on the API to determine whether `/login` should present
 * first-run admin account creation or include local password sign-in. Falls back to the
 * non-setup passwordless defaults if the API cannot be reached.
 */
export async function probeSetupStatus({
  timeoutMs = 4000
}: { timeoutMs?: number } = {}): Promise<SetupStatus> {
  const apiBase = getApiBaseUrl().replace(/\/$/, '');

  let response: Response;
  try {
    response = await fetch(`${apiBase}/api/auth/setup-status`, {
      signal: AbortSignal.timeout(timeoutMs)
    });
  } catch {
    return DEFAULT_SETUP_STATUS;
  }

  if (!response.ok) return DEFAULT_SETUP_STATUS;

  try {
    const body = (await response.json()) as {
      setupRequired?: unknown;
      passwordLoginEnabled?: unknown;
    };
    return {
      setupRequired: body.setupRequired === true,
      passwordLoginEnabled: body.passwordLoginEnabled === true
    };
  } catch {
    return DEFAULT_SETUP_STATUS;
  }
}
