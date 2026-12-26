import { apiFetch } from '#lib/api/core.ts';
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
  | { ok: false; code: string; status: number };

export type PairingExchangeResult = { ok: true } | { ok: false; code: string; status: number };

export type QuickConnectInitiateResult =
  | {
      ok: true;
      code: string;
      secret: string;
      expiresAtUtc: string;
      ttlSeconds: number;
    }
  | { ok: false; code: string; status: number };

export type QuickConnectPollResult =
  | { status: 'pending'; expiresAtUtc?: string }
  | { status: 'approved' }
  | { status: 'denied' }
  | { status: 'rate_limited'; retryAfterSeconds?: number }
  | { status: 'expired'; code: string };

export type QuickConnectRespondResult =
  | { ok: true; status: 'approved' | 'denied' }
  | { ok: false; code: string; status: number };

export async function createPairingToken(): Promise<PairingCreateResult> {
  const response = await apiFetch('/api/auth/pairing/create', {
    method: 'POST',
    cache: 'no-store'
  });
  const body = (await response.json().catch(() => ({}))) as {
    token?: string;
    origin?: string;
    pairUrl?: string;
    expiresAtUtc?: string;
    ttlSeconds?: number;
    error?: string;
  };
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
  return {
    ok: false,
    code: body.error ?? 'pairing_create_failed',
    status: response.status
  };
}

export async function exchangePairingToken(token: string): Promise<PairingExchangeResult> {
  const response = await apiFetch('/api/auth/pairing/exchange', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ token }),
    cache: 'no-store'
  });
  if (response.ok) return { ok: true };
  throwIfServerDown(response);
  const body = (await response.json().catch(() => ({}))) as { error?: string };
  return {
    ok: false,
    code: body.error ?? 'invalid_token',
    status: response.status
  };
}

export async function initiateQuickConnect(): Promise<QuickConnectInitiateResult> {
  const response = await apiFetch('/api/auth/quick-connect/initiate', {
    method: 'POST',
    cache: 'no-store'
  });
  const body = (await response.json().catch(() => ({}))) as {
    code?: string;
    secret?: string;
    expiresAtUtc?: string;
    ttlSeconds?: number;
    error?: string;
  };
  if (response.ok && body.code && body.secret && body.expiresAtUtc) {
    return {
      ok: true,
      code: body.code,
      secret: body.secret,
      expiresAtUtc: body.expiresAtUtc,
      ttlSeconds: body.ttlSeconds ?? 300
    };
  }
  return {
    ok: false,
    code: body.error ?? 'quick_connect_failed',
    status: response.status
  };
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
  const response = await apiFetch('/api/auth/quick-connect/approve', {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ code, approve }),
    cache: 'no-store'
  });
  const body = (await response.json().catch(() => ({}))) as {
    status?: 'approved' | 'denied';
    error?: string;
  };
  if (response.ok && (body.status === 'approved' || body.status === 'denied')) {
    return { ok: true, status: body.status };
  }
  return {
    ok: false,
    code: body.error ?? 'invalid_or_expired_code',
    status: response.status
  };
}
