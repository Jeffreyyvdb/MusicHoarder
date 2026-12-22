import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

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

export type InviteRetryContext = {
  isRetrying: () => boolean;
  setRetrying: (value: boolean) => void;
  reload: () => Promise<void>;
  hasRecoveredInvite: () => boolean;
  isTransientOutage: () => boolean;
  clearTransientQueryParam: () => Promise<void>;
};

export const INVITE_RETRY_START_ANNOUNCEMENT = 'Retrying invite…';
export const INVITE_RETRY_OUTAGE_ANNOUNCEMENT =
  'Couldn’t load this invite. MusicHoarder couldn’t be reached right now.';

/**
 * Runs an invite outage retry while emitting a polite start announcement and, if `retrying`
 * resets to `false` while `transientOutage` persists, an assertive failure announcement through
 * `liveAnnouncer`.
 */
export async function runInviteRetry(ctx: InviteRetryContext): Promise<void> {
  if (ctx.isRetrying()) return;
  ctx.setRetrying(true);
  liveAnnouncer.announce(INVITE_RETRY_START_ANNOUNCEMENT, {
    politeness: 'polite',
    channel: 'invite-retry'
  });
  try {
    await ctx.reload();
    if (ctx.hasRecoveredInvite()) {
      await ctx.clearTransientQueryParam();
    }
  } finally {
    ctx.setRetrying(false);
    if (ctx.isTransientOutage()) {
      liveAnnouncer.announce(INVITE_RETRY_OUTAGE_ANNOUNCEMENT, {
        politeness: 'assertive',
        channel: 'invite-retry-error'
      });
    }
  }
}
