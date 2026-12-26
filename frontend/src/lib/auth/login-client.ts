// Standalone auth helpers for the unauthenticated `/login` route. Kept separate from
// `api-client.ts` so signed-out visitors only download the magic-link and passkey sign-in flow
// instead of the full authenticated API client.

import { apiFetch } from '#lib/api/core.ts';
import {
  getPasskeyAssertion,
  signalUnknownPasskey,
  type AssertionMode
} from '#lib/webauthn-client.ts';

/** The proxy's answer when the server behind it is down: the same as never reaching it. */
export function throwIfServerDown(response: Response): void {
  if (response.status === 502 || response.status === 504) {
    throw new Error(`The server did not answer (${response.status}).`);
  }
}

export interface RequestLinkResult {
  ok: boolean;
  /** Present only in dev / Console-fallback mode so devs can click without email. */
  magicLinkUrl?: string | null;
  /** True when the server has no email service — the link was written to the server logs instead. */
  magicLinkInLogs?: boolean;
}

export async function requestMagicLink(
  email: string,
  options: { fromApp?: boolean } = {}
): Promise<RequestLinkResult> {
  const response = await apiFetch('/api/auth/request-link', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    // `client: "app"` makes the emailed link open a page that hands the token to the app
    // (`musichoarder://auth`) instead of signing in the browser the mail app opened.
    body: JSON.stringify(options.fromApp ? { email, client: 'app' } : { email }),
    cache: 'no-store'
  });
  throwIfServerDown(response);
  if (!response.ok) return { ok: false };
  const body = (await response.json().catch(() => ({}))) as {
    magicLinkUrl?: string | null;
    magicLinkInLogs?: boolean;
  };
  return {
    ok: true,
    magicLinkUrl: body.magicLinkUrl ?? null,
    magicLinkInLogs: body.magicLinkInLogs ?? false
  };
}

export type SetupAccountResult = { ok: true } | { ok: false; code: string; status: number };

export async function completeAdminSetup(input: {
  email: string;
  displayName?: string | null;
  password: string;
}): Promise<SetupAccountResult> {
  const response = await apiFetch('/api/auth/setup', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({
      email: input.email,
      displayName: input.displayName?.trim() || null,
      password: input.password
    }),
    cache: 'no-store'
  });
  if (response.ok) return { ok: true };
  const body = (await response.json().catch(() => ({}))) as { error?: string };
  return {
    ok: false,
    code: body.error ?? 'setup_failed',
    status: response.status
  };
}

export type PasswordLoginResult = { ok: true } | { ok: false; code: string; status: number };

export async function loginWithPassword(input: {
  email: string;
  password: string;
}): Promise<PasswordLoginResult> {
  const response = await apiFetch('/api/auth/login-password', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({
      email: input.email,
      password: input.password
    }),
    cache: 'no-store'
  });
  if (response.ok) return { ok: true };
  throwIfServerDown(response);
  const body = (await response.json().catch(() => ({}))) as { error?: string };
  return {
    ok: false,
    code: body.error ?? 'invalid_credentials',
    status: response.status
  };
}

/** The server refused the passkey that was picked (as opposed to a cancelled or failed request). */
export class PasskeyRefusedError extends Error {
  constructor(message = 'Passkey sign-in failed.') {
    super(message);
    this.name = 'PasskeyRefusedError';
  }
}

/** The passkey this sign-in used is not on any account (it was removed here). */
export class UnknownPasskeyError extends PasskeyRefusedError {
  constructor() {
    super('That passkey was removed from its account. Sign in another way, then add a new one.');
    this.name = 'UnknownPasskeyError';
  }
}

/**
 * Signs in with an existing passkey. On success the session cookie is set; caller should navigate.
 * `mode.mediation: "conditional"` waits for the person to pick a passkey from the email field's
 * autofill instead of opening a sheet; abort it through `mode.signal` before starting another.
 */
export async function loginWithPasskey(mode: AssertionMode = {}): Promise<void> {
  const beginRes = await apiFetch('/api/auth/webauthn/authenticate/begin', {
    method: 'POST',
    cache: 'no-store',
    signal: mode.signal
  });
  if (!beginRes.ok) {
    throw new Error('Could not start passkey sign-in. Try again in a moment.');
  }
  const options = (await beginRes.json()) as Record<string, unknown>;

  const assertion = await getPasskeyAssertion(options, mode);

  const completeRes = await apiFetch('/api/auth/webauthn/authenticate/complete', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify(assertion),
    cache: 'no-store'
  });
  if (!completeRes.ok) {
    const body = (await completeRes.json().catch(() => ({}))) as { error?: string };
    if (body.error === 'unknown_credential') {
      // Tell the password manager, so it stops offering a passkey that can never work.
      await signalUnknownPasskey(
        typeof options.rpId === 'string' ? options.rpId : '',
        assertion.id
      );
      throw new UnknownPasskeyError();
    }
    throw new PasskeyRefusedError();
  }
}
