import { tick } from 'svelte';
import type { FriendGrantView, FriendInviteView, FriendView } from '#lib/api-client.ts';
import { describePeopleError } from '#lib/components/settings/people-invite.ts';

export type RevocationDialogCopy = {
  title: string;
  description: string;
  confirmLabel: string;
};

export type PendingGrantRevocation = {
  friend: FriendView;
  grant: FriendGrantView;
};

export type RevocationFocusHandoff = {
  shouldMove(): boolean;
  complete(): Promise<HTMLElement | null>;
};

export type RevocationToast = {
  success(message: string): unknown;
  error(message: string): unknown;
};

const ALERT_DIALOG_SELECTOR = '[data-slot="alert-dialog-content"], [role="alertdialog"]';

/**
 * Returns the closest open portaled AlertDialog container holding `document.activeElement`,
 * or `null` when focus is not inside one (or during SSR).
 */
export function activeAlertDialogContainer(): HTMLElement | null {
  if (typeof document === 'undefined') return null;
  const active = document.activeElement;
  if (!active || typeof (active as Element).closest !== 'function') return null;
  return (active as Element).closest<HTMLElement>(ALERT_DIALOG_SELECTOR);
}

/** Formats a friend grant into the concise label shown in rows, dialogs, and toasts. */
export function formatGrantLabel(grant: FriendGrantView): string {
  if (grant.scope === 'Library') return 'Entire library';
  if (grant.scope === 'Artist') return `Artist · ${grant.artist ?? '?'}`;
  return `${grant.artist ?? '?'} — ${grant.album ?? '?'}`;
}

/** Formats the display name (falling back to email) for a friend. */
export function formatFriendName(friend: Pick<FriendView, 'displayName' | 'email'>): string {
  return friend.displayName?.trim() || friend.email;
}

/** Confirmation dialog copy for stopping a friend's shared library grant. */
export function describeGrantRevokeConfirmation(
  friend: Pick<FriendView, 'displayName' | 'email'>,
  grant: FriendGrantView
): RevocationDialogCopy {
  const label = formatGrantLabel(grant);
  const friendName = formatFriendName(friend);
  return {
    title: `Stop sharing ${label}?`,
    description: `Stopping this share hides it from ${friendName} on their next refresh. You can share it again anytime.`,
    confirmLabel: 'Stop sharing'
  };
}

/** Confirmation dialog copy for revoking a pending one-time friend invite link. */
export function describeInviteRevokeConfirmation(
  invite: Pick<FriendInviteView, 'email'>
): RevocationDialogCopy {
  return {
    title: `Revoke invite for ${invite.email}?`,
    description: `The one-time invite link for ${invite.email} will stop working permanently. You can create a new invite later if needed.`,
    confirmLabel: 'Revoke invite'
  };
}

type RevocationDeps<Id> = {
  getRevokingId(): Id | null;
  setRevokingId(id: Id | null): void;
  closeDialog(): void;
  restoreOnError?(id: Id): void;
  refresh(): Promise<void>;
  toast: RevocationToast;
};

export type GrantRevocationDeps = RevocationDeps<number> & {
  captureHandoff(friend: FriendView, grant: FriendGrantView): RevocationFocusHandoff;
  revokeGrant(friendId: string, grantId: number): Promise<void>;
};

export type InviteRevocationDeps = RevocationDeps<string> & {
  captureHandoff(invite: FriendInviteView): RevocationFocusHandoff;
  revokeInvite(inviteId: string): Promise<void>;
};

/**
 * Executes a confirmed revocation with a per-item busy guard, immediate dialog closure before the
 * network request starts, a success toast, focus handoff, and plain-language error formatting via
 * `describePeopleError`.
 */
async function executeRevocation<Id>(
  id: Id,
  deps: RevocationDeps<Id>,
  action: {
    captureHandoff(): RevocationFocusHandoff;
    revoke(): Promise<void>;
    successMessage: string;
    errorMessage: string;
  }
): Promise<boolean> {
  if (deps.getRevokingId() === id) return false;

  const handoff = action.captureHandoff();
  deps.closeDialog();
  deps.setRevokingId(id);

  let succeeded = false;
  try {
    await action.revoke();
    succeeded = true;
    deps.toast.success(action.successMessage);
    await deps.refresh();
    await handoff.complete();
  } catch (err) {
    deps.toast.error(describePeopleError(err, action.errorMessage));
  } finally {
    if (deps.getRevokingId() === id) {
      deps.setRevokingId(null);
    }
    if (!succeeded && deps.restoreOnError && handoff.shouldMove()) {
      await tick();
      if (handoff.shouldMove()) {
        deps.restoreOnError(id);
      }
    }
  }
  return succeeded;
}

/** Stops one of a friend's shares. */
export function executeGrantRevocation(
  { friend, grant }: PendingGrantRevocation,
  deps: GrantRevocationDeps
): Promise<boolean> {
  return executeRevocation(grant.id, deps, {
    captureHandoff: () => deps.captureHandoff(friend, grant),
    revoke: () => deps.revokeGrant(friend.id, grant.id),
    successMessage: `Stopped sharing ${formatGrantLabel(grant)} with ${formatFriendName(friend)}.`,
    errorMessage: 'Could not revoke that grant.'
  });
}

/** Revokes a pending invite. */
export function executeInviteRevocation(
  invite: FriendInviteView,
  deps: InviteRevocationDeps
): Promise<boolean> {
  return executeRevocation(invite.id, deps, {
    captureHandoff: () => deps.captureHandoff(invite),
    revoke: () => deps.revokeInvite(invite.id),
    successMessage: `Invite for ${invite.email} revoked.`,
    errorMessage: 'Could not revoke the invite.'
  });
}
