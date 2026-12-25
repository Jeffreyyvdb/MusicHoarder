import { tick } from 'svelte';
import type { FriendGrantView, FriendInviteView, FriendView } from '#lib/api-client.ts';
import { describePeopleError } from '#lib/components/settings/people-invite.ts';

export type RevocationDialogCopy = {
  title: string;
  description: string;
  cancelLabel: 'Cancel';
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
    cancelLabel: 'Cancel',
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
    cancelLabel: 'Cancel',
    confirmLabel: 'Revoke invite'
  };
}

export type GrantRevocationDeps = {
  getRevokingId(): number | null;
  setRevokingId(id: number | null): void;
  closeDialog(): void;
  captureHandoff(friend: FriendView, grant: FriendGrantView): RevocationFocusHandoff;
  restoreOnError?(grantId: number): void;
  revokeGrant(friendId: string, grantId: number): Promise<void>;
  refresh(): Promise<void>;
  toast: RevocationToast;
};

/**
 * Executes a confirmed friend grant revocation with a per-item busy guard, immediate dialog
 * closure before the network request starts, a success toast, focus handoff, and plain-language
 * error formatting via `describePeopleError`.
 */
export async function executeGrantRevocation(
  pending: PendingGrantRevocation,
  deps: GrantRevocationDeps
): Promise<boolean> {
  const { friend, grant } = pending;
  if (deps.getRevokingId() === grant.id) return false;

  const handoff = deps.captureHandoff(friend, grant);
  deps.closeDialog();
  deps.setRevokingId(grant.id);

  let succeeded = false;
  try {
    await deps.revokeGrant(friend.id, grant.id);
    succeeded = true;
    deps.toast.success(
      `Stopped sharing ${formatGrantLabel(grant)} with ${formatFriendName(friend)}.`
    );
    await deps.refresh();
    await handoff.complete();
  } catch (err) {
    deps.toast.error(describePeopleError(err, 'Could not revoke that grant.'));
  } finally {
    if (deps.getRevokingId() === grant.id) {
      deps.setRevokingId(null);
    }
    if (!succeeded && deps.restoreOnError && handoff.shouldMove()) {
      await tick();
      if (handoff.shouldMove()) {
        deps.restoreOnError(grant.id);
      }
    }
  }
  return succeeded;
}

export type InviteRevocationDeps = {
  getRevokingId(): string | null;
  setRevokingId(id: string | null): void;
  closeDialog(): void;
  captureHandoff(invite: FriendInviteView): RevocationFocusHandoff;
  restoreOnError?(inviteId: string): void;
  revokeInvite(inviteId: string): Promise<void>;
  refresh(): Promise<void>;
  toast: RevocationToast;
};

/**
 * Executes a confirmed pending invite revocation with a per-item busy guard, immediate dialog
 * closure before the network request starts, a success toast, focus handoff, and plain-language
 * error formatting via `describePeopleError`.
 */
export async function executeInviteRevocation(
  invite: FriendInviteView,
  deps: InviteRevocationDeps
): Promise<boolean> {
  if (deps.getRevokingId() === invite.id) return false;

  const handoff = deps.captureHandoff(invite);
  deps.closeDialog();
  deps.setRevokingId(invite.id);

  let succeeded = false;
  try {
    await deps.revokeInvite(invite.id);
    succeeded = true;
    deps.toast.success(`Invite for ${invite.email} revoked.`);
    await deps.refresh();
    await handoff.complete();
  } catch (err) {
    deps.toast.error(describePeopleError(err, 'Could not revoke the invite.'));
  } finally {
    if (deps.getRevokingId() === invite.id) {
      deps.setRevokingId(null);
    }
    if (!succeeded && deps.restoreOnError && handoff.shouldMove()) {
      await tick();
      if (handoff.shouldMove()) {
        deps.restoreOnError(invite.id);
      }
    }
  }
  return succeeded;
}
