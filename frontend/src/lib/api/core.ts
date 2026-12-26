import { API_PREFIX } from '#lib/library-requests.ts';

export interface ApiErrorDiagnostics {
  /** API path that failed, kept for developer diagnostics rather than user-facing copy. */
  path?: string | null;
  /** Raw response payload or technical detail, kept for developer diagnostics. */
  detail?: string | null;
}

/**
 * Error thrown by {@link requestJson} for any non-2xx response. Carries the machine-readable
 * `code` from the API's `{ error, message }` body (e.g. "spotify_editorial_blocked",
 * "invalid_url", "demo_read_only"), or a problem body's `errorCode` (e.g.
 * "request_quota_exceeded"), so callers can branch on the failure kind, while `.message` stays the
 * human-readable text for banners. `code` is null when the body named neither.
 */
export class ApiError extends Error {
  readonly code: string | null;
  readonly status: number;
  readonly path: string | null;
  readonly detail: string | null;
  constructor(
    message: string,
    code: string | null,
    status: number,
    diagnostics?: ApiErrorDiagnostics
  ) {
    super(message);
    this.name = 'ApiError';
    this.code = code;
    this.status = status;
    this.path = diagnostics?.path ?? null;
    this.detail = diagnostics?.detail ?? null;
  }
}

const PERMISSION_CODES = new Set([
  'demo_read_only',
  'member_write_denied',
  'capability_required',
  'admin_required'
]);

/**
 * True when the request failed because this account may not do it at all — a 403 or one of the
 * API's permission codes. Retrying cannot succeed, so a screen should explain instead of offering
 * a Retry. 401 (signed out) is deliberately not included: signing in again does fix that one.
 */
export function isPermissionError(err: unknown): boolean {
  if (!(err instanceof ApiError)) return false;
  return err.status === 403 || (err.code != null && PERMISSION_CODES.has(err.code));
}

export interface ApiMutation {
  method: string;
  /** The API path, without the proxy prefix. */
  path: string;
  ok: boolean;
  status: number;
}

let mutationListener: ((mutation: ApiMutation) => void) | null = null;

/** Hear about every call that changes something, once the server has answered it. One listener. */
export function onApiMutation(listener: (mutation: ApiMutation) => void): () => void {
  mutationListener = listener;
  return () => {
    if (mutationListener === listener) mutationListener = null;
  };
}

/** `fetch` for an API path. Every call to the API that changes something goes through here. */
let keepalive = false;

/** Requests `send` starts are finished by the browser even when the page is on its way out. */
export function sendWithKeepalive(send: () => void): void {
  keepalive = true;
  try {
    send();
  } finally {
    keepalive = false;
  }
}

export async function apiFetch(path: string, init?: RequestInit): Promise<Response> {
  const response = await fetch(`${API_PREFIX}${path}`, keepalive ? { ...init, keepalive } : init);
  const method = (init?.method ?? 'GET').toUpperCase();
  if (mutationListener && method !== 'GET' && method !== 'HEAD') {
    mutationListener({ method, path, ok: response.ok, status: response.status });
  }
  return response;
}

/** What an auth call answers when the server refuses it: its own error code, or the caller's. */
export type AuthRefusal = { ok: false; code: string; status: number };

/**
 * An uncached auth call whose refusal is data rather than an exception. The body is `{}` when there is
 * none; `refusal` is what to return when `response` is not the answer the caller wanted.
 */
export async function authRequest<T>(
  path: string,
  fallbackCode: string,
  payload?: unknown,
  method = 'POST'
): Promise<{ response: Response; body: Partial<T>; refusal: AuthRefusal }> {
  const response = await apiFetch(path, {
    method,
    ...(payload === undefined
      ? {}
      : { headers: { 'content-type': 'application/json' }, body: JSON.stringify(payload) }),
    cache: 'no-store'
  });
  const body = (await response.json().catch(() => ({}))) as Partial<T> & { error?: string };
  return {
    response,
    body,
    refusal: { ok: false, code: body.error ?? fallbackCode, status: response.status }
  };
}

type JobRefusal = { ok: false; status: number; message: string };

/** Starts a server job. `refusal` is what to return when it was not started. */
export async function startJob(
  path: string
): Promise<{ response: Response; body: Record<string, unknown>; refusal: JobRefusal }> {
  const response = await apiFetch(path, { method: 'POST', cache: 'no-store' });
  const body = (await response.json().catch(() => ({}))) as Record<string, unknown>;
  return {
    response,
    body,
    refusal: {
      ok: false,
      status: response.status,
      message: (body.message as string) ?? `Request failed: ${response.status}`
    }
  };
}

export async function requestJson<T>(path: string, init?: RequestInit): Promise<T> {
  const method = (init?.method ?? 'GET').toUpperCase();
  const isBodyMethod = method !== 'GET' && method !== 'HEAD';
  const isFormData = typeof FormData !== 'undefined' && init?.body instanceof FormData;

  const response = await apiFetch(path, {
    ...init,
    headers:
      isBodyMethod && !isFormData
        ? {
            'content-type': 'application/json',
            ...(init?.headers ?? {})
          }
        : init?.headers,
    cache: 'no-store'
  });

  await throwIfFailed(path, response);
  return (await response.json()) as T;
}

export async function requestVoid(
  path: string,
  init?: RequestInit,
  fallbackMessage?: string
): Promise<void> {
  const response = await apiFetch(path, {
    ...init,
    ...(init?.body !== undefined
      ? {
          headers: {
            'content-type': 'application/json',
            ...(init.headers ?? {})
          }
        }
      : {}),
    cache: 'no-store'
  });

  await throwIfFailed(path, response, fallbackMessage);
}

const KNOWN_ERROR_MESSAGES: Record<string, string> = {
  // The demo account is read-only: every mutation is rejected with this code by the API's
  // DemoReadOnlyMiddleware. Surface a human message instead of the raw error code.
  demo_read_only: 'This action is disabled — the demo account is read-only.',
  // A member tried something their account is not allowed to do at all.
  member_write_denied: 'This action is only available to an administrator.',
  // A capability the admin has not granted (or has since revoked).
  capability_required:
    'Your account does not have access to that. Ask an administrator to enable it.',
  admin_required: 'Only an administrator can do that.',
  unauthenticated: 'Please sign in to continue.',
  rate_limited: 'Too many requests. Please wait a moment and try again.',
  // People invites and capability management (FriendsEndpoints).
  email_required: 'Enter a valid email address.',
  email_is_owner_or_demo:
    'That email belongs to the server owner or demo account and cannot be invited.',
  frontend_base_url_not_configured:
    'The server does not have a public web address configured for invite links.',
  invite_state_changed:
    'This invite was already accepted, revoked, or replaced. Refresh and try again.',
  send_failed: 'Could not send the email. Check your email configuration and try again.',
  last_admin: 'Someone has to stay an administrator.',
  not_admin: 'You are no longer an administrator.',
  cannot_delete_own_account: 'You cannot delete your own account.',
  library_owner: 'This account owns the library and cannot be deleted.',
  demo_account: 'The demo account cannot be deleted.',
  cannot_change_own_capabilities: 'You cannot change your own access.',
  cannot_grant_administer: 'Accounts on this server cannot be made administrators.',
  cannot_promote_disabled_account: 'A removed account cannot be made an administrator.',
  unknown_capability: 'That permission is not recognized by this server.',
  invalid_scope: 'Choose a valid share scope.',
  artist_required: 'Enter the artist name.',
  album_required: 'Enter the album title.'
};

function statusFallbackMessage(status: number): string {
  switch (status) {
    case 400:
      return 'The request could not be completed. Check your input and try again.';
    case 401:
      return 'Please sign in to continue.';
    case 403:
      return 'You do not have permission to do that.';
    case 404:
      return 'The requested item could not be found.';
    case 408:
      return 'The request timed out. Try again in a moment.';
    case 409:
      return 'This action could not be completed because of a conflict. Refresh and try again.';
    case 429:
      return 'Too many requests. Please wait a moment and try again.';
    case 502:
    case 503:
    case 504:
      return 'The server is temporarily unavailable. Try again in a moment.';
    default:
      if (status >= 500) {
        return 'The server could not complete this request. Try again in a moment.';
      }
      if (status >= 400) {
        return 'The request could not be completed. Try again.';
      }
      return 'Could not complete this request. Try again in a moment.';
  }
}

/** Turn a non-2xx response into the {@link ApiError} every caller expects. */
export async function throwIfFailed(
  path: string,
  response: Response,
  fallbackMessage?: string
): Promise<void> {
  if (!response.ok) {
    let userMessage = '';
    let code: string | null = null;
    let rawDetail: string | null = null;

    try {
      const rawText = await response.text();
      if (rawText.trim().length > 0) {
        rawDetail = rawText;
        const parsed: unknown = JSON.parse(rawText);
        if (parsed !== null && typeof parsed === 'object' && !Array.isArray(parsed)) {
          const body = parsed as Record<string, unknown>;
          if (typeof body.error === 'string') code = body.error;
          if (code === null && typeof body.errorCode === 'string') code = body.errorCode;

          if (code !== null && Object.hasOwn(KNOWN_ERROR_MESSAGES, code)) {
            throw new ApiError(KNOWN_ERROR_MESSAGES[code], code, response.status, {
              path,
              detail: rawDetail
            });
          }

          // A problem-details body (a refused request: 409 for no hosted storage, for a full quota,
          // for a Spotify source) names its kind in `errorCode` instead of `error`, and its `detail`
          // is the sentence to show.
          const problemDetail =
            typeof body.error !== 'string' &&
            typeof body.detail === 'string' &&
            body.detail.trim().length > 0
              ? body.detail.trim()
              : null;
          const bodyMessage =
            typeof body.message === 'string' && body.message.trim().length > 0
              ? body.message.trim()
              : null;

          userMessage =
            bodyMessage ??
            problemDetail ??
            (typeof body.error === 'string' && body.error.trim().length > 0
              ? body.error.replaceAll('_', ' ')
              : '');
        }
      }
    } catch (err) {
      if (err instanceof ApiError) throw err;
      // Ignore parse errors — fall through to the plain-language status message while keeping rawDetail.
    }

    throw new ApiError(
      userMessage || fallbackMessage || statusFallbackMessage(response.status),
      code,
      response.status,
      { path, detail: rawDetail }
    );
  }
}

/**
 * The answer to a request that offered the server the validator of a copy already held: either the
 * rows again with the validator they now carry, or word that the held copy is still current.
 */
export type Revalidated<T> =
  | { notModified: false; data: T; etag: string | null }
  /** `etag` is the validator that was sent — the copy this answer is about. */
  | { notModified: true; etag: string };

/**
 * GET a list, saying which copy of it is already held. The API answers the two library lists with
 * `304` and no body when that copy is current, which spares downloading and parsing the whole
 * library to learn that nothing changed.
 *
 * With an `etag`, `cache: "no-store"`: the browser then hands the bare 304 to this code instead of
 * answering from its HTTP cache, so the validator can never outlive the rows the caller holds.
 *
 * With `null` no copy is held, as on every app open, and `cache: "no-cache"` lets the browser offer
 * the copy in its HTTP cache. It asks the server every time and turns the 304 into the stored rows
 * itself, so an unchanged library is not downloaded again. The API's validator names the account,
 * so another account's stored copy is never confirmed. A 304 that still gets here is an error
 * rather than "keep what you have".
 */
export async function requestJsonIfChanged<T>(
  path: string,
  etag: string | null
): Promise<Revalidated<T>> {
  const response = await fetch(`${API_PREFIX}${path}`, {
    headers: etag ? { 'if-none-match': etag } : undefined,
    cache: etag ? 'no-store' : 'no-cache'
  });

  if (response.status === 304) {
    if (etag) return { notModified: true, etag };
    throw new ApiError('Could not refresh this view right now. Try again in a moment.', null, 304, {
      path,
      detail: '304 to a request that named no copy'
    });
  }
  await throwIfFailed(path, response);
  return {
    notModified: false,
    data: (await response.json()) as T,
    etag: response.headers.get('etag')
  };
}

export const PLAYBACK_STREAM_MIN_BACKOFF_MS = 1_000;
export const PLAYBACK_STREAM_MAX_BACKOFF_MS = 30_000;

/** 1 s, 2 s, 4 s … 30 s: the wait before reopening a stream the browser closed. */
export function nextStreamBackoff(previousMs: number): number {
  if (previousMs <= 0) return PLAYBACK_STREAM_MIN_BACKOFF_MS;
  return Math.min(PLAYBACK_STREAM_MAX_BACKOFF_MS, previousMs * 2);
}

/** `EventSource.CLOSED`, spelled out so this module never needs the global at import time. */
const EVENT_SOURCE_CLOSED = 2;

export interface ReconnectingEventSourceOptions {
  createEventSource?: (url: string) => EventSource;
  setTimer?: (fn: () => void, ms: number) => ReturnType<typeof setTimeout>;
  clearTimer?: (timer: ReturnType<typeof setTimeout>) => void;
}

export function openReconnectingEventSource(
  url: string,
  attach: (es: EventSource, resetBackoff: () => void) => void,
  options: ReconnectingEventSourceOptions & {
    onDown?: (retryInMs: number) => void;
  } = {}
): () => void {
  const create = options.createEventSource ?? ((u: string) => new EventSource(u));
  const setTimer = options.setTimer ?? ((fn: () => void, ms: number) => setTimeout(fn, ms));
  const clearTimer =
    options.clearTimer ?? ((timer: ReturnType<typeof setTimeout>) => clearTimeout(timer));
  let source: EventSource | null = null;
  let retryTimer: ReturnType<typeof setTimeout> | null = null;
  let backoff = 0;
  let closed = false;

  const resetBackoff = () => {
    backoff = 0;
  };

  const connect = () => {
    retryTimer = null;
    if (closed) return;
    const es = create(url);
    source = es;
    attach(es, resetBackoff);
    es.onerror = () => {
      // Still CONNECTING: the browser is already retrying on its own.
      if (es.readyState !== EVENT_SOURCE_CLOSED) return;
      es.close();
      if (closed || source !== es) return;
      source = null;
      backoff = nextStreamBackoff(backoff);
      options.onDown?.(backoff);
      retryTimer = setTimer(connect, backoff);
    };
  };

  connect();
  return () => {
    closed = true;
    if (retryTimer) clearTimer(retryTimer);
    retryTimer = null;
    source?.close();
    source = null;
  };
}
