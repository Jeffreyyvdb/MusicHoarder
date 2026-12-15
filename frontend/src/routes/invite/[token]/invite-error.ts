export type InviteLoadErrorKind = 'not_found' | 'transient';

/**
 * Separate permanent missing/expired invites (`404`/`410`) from transient server or network
 * outages (`5xx`, `429`, other unexpected statuses, and thrown fetch/JSON errors).
 */
export function classifyInviteLoadError(statusOrError: unknown): InviteLoadErrorKind {
  const status =
    typeof statusOrError === 'number'
      ? statusOrError
      : typeof statusOrError === 'object' &&
          statusOrError !== null &&
          'status' in statusOrError &&
          typeof statusOrError.status === 'number'
        ? statusOrError.status
        : null;
  if (status === 404 || status === 410) return 'not_found';
  return 'transient';
}
