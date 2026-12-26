import { apiFetch, authRequest, type AuthRefusal } from '#lib/api/core.ts';
import { throwIfServerDown } from '#lib/auth/login-client.ts';

export type PairingCreateResult =
  | {
      ok: true;
      token: string;
      origin: string;
      pairUrl: string;
      expiresAtUtc: string;
      ttlSeconds: number;
    }
  | AuthRefusal;

export type PairingExchangeResult = { ok: true } | AuthRefusal;

export type QuickConnectInitiateResult =
  | {
      ok: true;
      code: string;
      secret: string;
      expiresAtUtc: string;
      ttlSeconds: number;
    }
  | AuthRefusal;

export type QuickConnectPollResult =
  | { status: 'pending'; expiresAtUtc?: string }
  | { status: 'approved' }
  | { status: 'denied' }
  | { status: 'rate_limited'; retryAfterSeconds?: number }
  | { status: 'expired'; code: string };

export type QuickConnectRespondResult = { ok: true; status: 'approved' | 'denied' } | AuthRefusal;

export async function createPairingToken(): Promise<PairingCreateResult> {
  const { response, body, refusal } = await authRequest<{
    token: string;
    origin: string;
    pairUrl: string;
    expiresAtUtc: string;
    ttlSeconds: number;
  }>('/api/auth/pairing/create', 'pairing_create_failed');
  if (response.ok && body.token && body.origin && body.pairUrl && body.expiresAtUtc) {
    return {
      ok: true,
      token: body.token,
      origin: body.origin,
      pairUrl: body.pairUrl,
      expiresAtUtc: body.expiresAtUtc,
      ttlSeconds: body.ttlSeconds ?? 300
    };
  }
  return refusal;
}

export async function exchangePairingToken(token: string): Promise<PairingExchangeResult> {
  const { response, refusal } = await authRequest('/api/auth/pairing/exchange', 'invalid_token', {
    token
  });
  if (response.ok) return { ok: true };
  throwIfServerDown(response);
  return refusal;
}

export async function initiateQuickConnect(): Promise<QuickConnectInitiateResult> {
  const { response, body, refusal } = await authRequest<{
    code: string;
    secret: string;
    expiresAtUtc: string;
    ttlSeconds: number;
  }>('/api/auth/quick-connect/initiate', 'quick_connect_failed');
  if (response.ok && body.code && body.secret && body.expiresAtUtc) {
    return {
      ok: true,
      code: body.code,
      secret: body.secret,
      expiresAtUtc: body.expiresAtUtc,
      ttlSeconds: body.ttlSeconds ?? 300
    };
  }
  return refusal;
}

export async function pollQuickConnect(secret: string): Promise<QuickConnectPollResult> {
  const response = await apiFetch('/api/auth/quick-connect/poll', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ secret }),
    cache: 'no-store'
  });
  const body = (await response.json().catch(() => ({}))) as {
    status?: string;
    expiresAtUtc?: string;
    error?: string;
  };
  if (response.status === 429) {
    const retryAfter = Number(response.headers.get('retry-after'));
    return {
      status: 'rate_limited',
      retryAfterSeconds: Number.isFinite(retryAfter) && retryAfter > 0 ? retryAfter : undefined
    };
  }
  if (response.ok && body.status === 'approved') {
    return { status: 'approved' };
  }
  if (response.ok && body.status === 'pending') {
    return { status: 'pending', expiresAtUtc: body.expiresAtUtc };
  }
  // The server is restarting or stalled: the code may still be good, so the caller asks again.
  if (response.status >= 500) throw new Error(`Quick Connect poll failed (${response.status}).`);
  if (response.status === 403 || body.status === 'denied') {
    return { status: 'denied' };
  }
  return { status: 'expired', code: body.error ?? 'invalid_or_expired_code' };
}

export async function respondQuickConnect(
  code: string,
  approve: boolean
): Promise<QuickConnectRespondResult> {
  const { response, body, refusal } = await authRequest<{ status: 'approved' | 'denied' }>(
    '/api/auth/quick-connect/approve',
    'invalid_or_expired_code',
    { code, approve }
  );
  if (response.ok && (body.status === 'approved' || body.status === 'denied')) {
    return { ok: true, status: body.status };
  }
  return refusal;
}
