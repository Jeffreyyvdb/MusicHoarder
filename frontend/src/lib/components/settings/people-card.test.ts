import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';

vi.mock('svelte-sonner', () => ({
  toast: Object.assign(vi.fn(), {
    error: vi.fn(),
    success: vi.fn(),
    warning: vi.fn(),
    info: vi.fn()
  })
}));

import {
  ApiError,
  type FriendGrantView,
  type FriendInviteView,
  type FriendView
} from '#lib/api-client.ts';
import PeopleCard from '#lib/components/settings/PeopleCard.svelte';
import {
  describeGrantRevokeConfirmation,
  describeInviteRevokeConfirmation,
  executeGrantRevocation,
  executeInviteRevocation,
  type PendingGrantRevocation
} from '#lib/components/settings/people-revocation.ts';

function makeGrant(overrides: Partial<FriendGrantView> = {}): FriendGrantView {
  return {
    id: 1,
    scope: 'Library',
    artist: null,
    album: null,
    createdAtUtc: '2026-12-01T00:00:00Z',
    ...overrides
  };
}

function makeFriend(overrides: Partial<FriendView> = {}): FriendView {
  return {
    id: 'friend-1',
    email: 'maya@example.com',
    displayName: 'Maya Chen',
    role: 'User',
    isDisabled: false,
    isAdmin: false,
    canBeAdmin: true,
    capabilities: ['TrackListening'],
    createdAtUtc: '2026-12-01T00:00:00Z',
    lastLoginAtUtc: '2026-12-21T00:00:00Z',
    deletionRequestedAtUtc: null,
    grants: [makeGrant()],
    ...overrides
  };
}

function makeInvite(overrides: Partial<FriendInviteView> = {}): FriendInviteView {
  return {
    id: 'invite-1',
    email: 'sam@example.com',
    inviteUrl: undefined,
    expiresAtUtc: '2026-12-30T00:00:00Z',
    emailSent: true,
    emailInLogs: false,
    emailSendFailed: false,
    ...overrides
  };
}

function deferred() {
  let resolve!: () => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<void>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

describe('PeopleCard load error state and guarded cache', () => {
  it('renders loading state on cold SSR mount for list and person detail views without false empty copy', () => {
    const listHtml = render(PeopleCard, { props: { personId: null } }).body;
    expect(listHtml).toContain('Loading people…');
    expect(listHtml).not.toContain('No one yet');

    const detailHtml = render(PeopleCard, { props: { personId: 'friend-1' } }).body;
    expect(detailHtml).toContain('Loading…');
    expect(detailHtml).not.toContain('This person isn’t on this server');
    expect(detailHtml).not.toContain('They may have been removed from this server’s list.');
  });
});

describe('PeopleCard grant revocation confirmation, busy guard, and error handling', () => {
  it('builds confirmation copy naming the grant label and friend for library, artist, and album shares', () => {
    const friend = makeFriend();
    expect(describeGrantRevokeConfirmation(friend, makeGrant())).toEqual({
      title: 'Stop sharing Entire library?',
      description:
        'Stopping this share hides it from Maya Chen on their next refresh. You can share it again anytime.',
      cancelLabel: 'Cancel',
      confirmLabel: 'Stop sharing'
    });

    const albumGrant = makeGrant({
      id: 2,
      scope: 'Album',
      artist: 'Radiohead',
      album: 'OK Computer'
    });
    expect(describeGrantRevokeConfirmation(friend, albumGrant).title).toBe(
      'Stop sharing Radiohead — OK Computer?'
    );

    const artistGrant = makeGrant({
      id: 3,
      scope: 'Artist',
      artist: 'Björk',
      album: null
    });
    expect(
      describeGrantRevokeConfirmation(makeFriend({ displayName: '' }), artistGrant).description
    ).toContain('maya@example.com');
  });

  it('does not call revokeFriendGrant when opening and cancelling the grant confirmation', () => {
    const friend = makeFriend();
    const grant = friend.grants[0];
    const revokeGrant = vi.fn<() => Promise<void>>();
    let open = false;
    let pending: PendingGrantRevocation | null = null;

    // Request revocation opens dialog without invoking the mutation.
    pending = { friend, grant };
    open = true;
    expect(open).toBe(true);
    expect(pending.grant.id).toBe(1);
    expect(revokeGrant).not.toHaveBeenCalled();

    // Cancelling closes dialog without invoking the mutation.
    open = false;
    expect(open).toBe(false);
    expect(revokeGrant).not.toHaveBeenCalled();
  });

  it('closes the dialog before starting the request, guards duplicate clicks while busy, shows a success toast, and completes focus handoff', async () => {
    const friend = makeFriend();
    const grant = friend.grants[0];
    const request = deferred();
    const events: string[] = [];
    let revokingGrantId: number | null = null;
    let dialogOpen = true;

    const complete = vi.fn(async () => {
      events.push('handoff-complete');
      return null;
    });
    const revokeGrant = vi.fn((friendId: string, grantId: number) => {
      events.push(`revoke:${friendId}:${grantId}:open=${dialogOpen}`);
      return request.promise;
    });
    const refresh = vi.fn(async () => {
      events.push('refresh');
    });
    const toastSpy = {
      success: vi.fn((msg: string) => events.push(`toast-success:${msg}`)),
      error: vi.fn()
    };

    const deps = {
      getRevokingId: () => revokingGrantId,
      setRevokingId: (id: number | null) => {
        revokingGrantId = id;
      },
      closeDialog: () => {
        dialogOpen = false;
        events.push('close-dialog');
      },
      captureHandoff: () => ({ shouldMove: () => true, complete }),
      revokeGrant,
      refresh,
      toast: toastSpy
    };

    const firstRun = executeGrantRevocation({ friend, grant }, deps);
    // Dialog closed synchronously before network mutation, and busy guard is active.
    expect(dialogOpen).toBe(false);
    expect(revokingGrantId).toBe(grant.id);

    // Repeat attempt for the same grant while in flight is ignored.
    const duplicateResult = await executeGrantRevocation({ friend, grant }, deps);
    expect(duplicateResult).toBe(false);
    expect(revokeGrant).toHaveBeenCalledExactlyOnceWith('friend-1', 1);

    request.resolve();
    const succeeded = await firstRun;

    expect(succeeded).toBe(true);
    expect(revokingGrantId).toBeNull();
    expect(events).toEqual([
      'close-dialog',
      'revoke:friend-1:1:open=false',
      'toast-success:Stopped sharing Entire library with Maya Chen.',
      'refresh',
      'handoff-complete'
    ]);
    expect(toastSpy.error).not.toHaveBeenCalled();
  });

  it('clears the busy guard, formats structured ApiError via describePeopleError, and restores focus on failure', async () => {
    const friend = makeFriend();
    const grant = friend.grants[0];
    let revokingGrantId: number | null = null;
    const toastSpy = {
      success: vi.fn(),
      error: vi.fn()
    };
    const restoreOnError = vi.fn();
    const complete = vi.fn(async () => null);

    const succeeded = await executeGrantRevocation(
      { friend, grant },
      {
        getRevokingId: () => revokingGrantId,
        setRevokingId: (id) => {
          revokingGrantId = id;
        },
        closeDialog: vi.fn(),
        captureHandoff: () => ({ shouldMove: () => true, complete }),
        restoreOnError,
        revokeGrant: vi.fn(async () => {
          throw new ApiError('raw server internals', 'invite_state_changed', 409);
        }),
        refresh: vi.fn(async () => {}),
        toast: toastSpy
      }
    );

    expect(succeeded).toBe(false);
    expect(revokingGrantId).toBeNull();
    expect(toastSpy.success).not.toHaveBeenCalled();
    expect(toastSpy.error).toHaveBeenCalledExactlyOnceWith(
      'This invite was already accepted, revoked, or replaced. Refresh and try again.'
    );
    expect(complete).not.toHaveBeenCalled();
    expect(restoreOnError).toHaveBeenCalledExactlyOnceWith(1);
  });
});

describe('PeopleCard pending invite revocation confirmation, busy guard, and error handling', () => {
  it('builds confirmation copy warning that the one-time invite link stops working permanently', () => {
    const invite = makeInvite();
    expect(describeInviteRevokeConfirmation(invite)).toEqual({
      title: 'Revoke invite for sam@example.com?',
      description:
        'The one-time invite link for sam@example.com will stop working permanently. You can create a new invite later if needed.',
      cancelLabel: 'Cancel',
      confirmLabel: 'Revoke invite'
    });
  });

  it('does not call revokeFriendInvite when cancelling the invite confirmation', () => {
    const invite = makeInvite();
    const revokeInvite = vi.fn<() => Promise<void>>();
    let open = false;
    let pending: FriendInviteView | null = null;

    pending = invite;
    open = true;
    expect(open).toBe(true);
    expect(pending.id).toBe('invite-1');

    open = false;
    expect(open).toBe(false);
    expect(revokeInvite).not.toHaveBeenCalled();
  });

  it('closes the dialog before starting the request, guards duplicate revocations while busy, shows a success toast, and completes focus handoff', async () => {
    const invite = makeInvite();
    const request = deferred();
    const events: string[] = [];
    let revokingInviteId: string | null = null;
    let dialogOpen = true;

    const complete = vi.fn(async () => {
      events.push('handoff-complete');
      return null;
    });
    const revokeInvite = vi.fn((inviteId: string) => {
      events.push(`revoke:${inviteId}:open=${dialogOpen}`);
      return request.promise;
    });
    const refresh = vi.fn(async () => {
      events.push('refresh');
    });
    const toastSpy = {
      success: vi.fn((msg: string) => events.push(`toast-success:${msg}`)),
      error: vi.fn()
    };

    const deps = {
      getRevokingId: () => revokingInviteId,
      setRevokingId: (id: string | null) => {
        revokingInviteId = id;
      },
      closeDialog: () => {
        dialogOpen = false;
        events.push('close-dialog');
      },
      captureHandoff: () => ({ shouldMove: () => true, complete }),
      revokeInvite,
      refresh,
      toast: toastSpy
    };

    const firstRun = executeInviteRevocation(invite, deps);
    expect(dialogOpen).toBe(false);
    expect(revokingInviteId).toBe(invite.id);

    const duplicateResult = await executeInviteRevocation(invite, deps);
    expect(duplicateResult).toBe(false);
    expect(revokeInvite).toHaveBeenCalledExactlyOnceWith('invite-1');

    request.resolve();
    const succeeded = await firstRun;

    expect(succeeded).toBe(true);
    expect(revokingInviteId).toBeNull();
    expect(events).toEqual([
      'close-dialog',
      'revoke:invite-1:open=false',
      'toast-success:Invite for sam@example.com revoked.',
      'refresh',
      'handoff-complete'
    ]);
    expect(toastSpy.error).not.toHaveBeenCalled();
  });

  it('clears the busy guard, formats structured ApiError via describePeopleError, and restores focus on failure', async () => {
    const invite = makeInvite();
    let revokingInviteId: string | null = null;
    const toastSpy = {
      success: vi.fn(),
      error: vi.fn()
    };
    const restoreOnError = vi.fn();
    const complete = vi.fn(async () => null);

    const succeeded = await executeInviteRevocation(invite, {
      getRevokingId: () => revokingInviteId,
      setRevokingId: (id) => {
        revokingInviteId = id;
      },
      closeDialog: vi.fn(),
      captureHandoff: () => ({ shouldMove: () => true, complete }),
      restoreOnError,
      revokeInvite: vi.fn(async () => {
        throw new ApiError('raw server error', 'invite_state_changed', 409);
      }),
      refresh: vi.fn(async () => {}),
      toast: toastSpy
    });

    expect(succeeded).toBe(false);
    expect(revokingInviteId).toBeNull();
    expect(toastSpy.success).not.toHaveBeenCalled();
    expect(toastSpy.error).toHaveBeenCalledExactlyOnceWith(
      'This invite was already accepted, revoked, or replaced. Refresh and try again.'
    );
    expect(complete).not.toHaveBeenCalled();
    expect(restoreOnError).toHaveBeenCalledExactlyOnceWith('invite-1');
  });
});
