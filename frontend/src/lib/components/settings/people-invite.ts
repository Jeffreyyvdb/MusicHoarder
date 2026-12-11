import { ApiError, knownErrorMessage, type FriendInviteView } from '#lib/api-client.ts';

export type InviteToastOutcome = {
  tone: 'warning' | 'success' | 'info';
  message: string;
};

/** Validates the People invite email input before sending the request. */
export function validateInviteEmail(rawEmail: string): string | null {
  const email = rawEmail.trim();
  if (!email) return 'Enter an email address.';
  if (!email.includes('@')) return 'Enter a valid email address.';
  return null;
}

/**
 * Resolves a plain-language message for People settings errors by matching structured
 * {@link ApiError.code} values rather than searching formatted text.
 */
export function describePeopleError(err: unknown, fallback: string): string {
  if (err instanceof ApiError) {
    const mapped = knownErrorMessage(err.code);
    if (mapped) return mapped;
    return err.message || fallback;
  }
  if (err instanceof Error) return err.message || fallback;
  return fallback;
}

/** Picks the toast tone and message after creating or rotating a friend invite. */
export function describeInviteCreatedOutcome(
  created: Pick<FriendInviteView, 'email' | 'emailSent' | 'emailInLogs' | 'emailSendFailed'>,
  rotate: boolean
): InviteToastOutcome {
  if (created.emailSendFailed) {
    return {
      tone: 'warning',
      message: rotate
        ? 'Could not email the new invite link — copy it below and share it manually.'
        : 'Invite created, but the email could not be sent — copy the link below and share it manually.'
    };
  }
  if (created.emailSent) {
    return { tone: 'success', message: `Invite emailed to ${created.email}.` };
  }
  if (created.emailInLogs) {
    return { tone: 'info', message: 'No email service configured — copy the link instead.' };
  }
  if (rotate) {
    return { tone: 'success', message: 'New link created — the old one stopped working.' };
  }
  return { tone: 'success', message: 'Invite link created — copy it and send it over.' };
}
