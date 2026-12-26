import { afterEach, describe, expect, it, vi } from 'vitest';
import { createFriendInvite, type FriendInviteView } from '#lib/api-client.ts';
import {
  describeInviteCreatedOutcome,
  describePeopleError,
  validateInviteEmail
} from '#lib/components/settings/people-invite.ts';

describe('validateInviteEmail', () => {
  it('rejects values without an @ character', () => {
    expect(validateInviteEmail('not-an-email')).toBe('Enter a valid email address.');
    expect(validateInviteEmail('  friend.example.com  ')).toBe('Enter a valid email address.');
  });

  it('accepts non-empty emails containing @', () => {
    expect(validateInviteEmail('friend@example.com')).toBeNull();
    expect(validateInviteEmail('  friend@example.com  ')).toBeNull();
  });
});

describe('describePeopleError', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it.each([
    [
      'email_is_owner_or_demo',
      'That email belongs to the server owner or demo account and cannot be invited.'
    ],
    ['email_required', 'Enter a valid email address.'],
    [
      'frontend_base_url_not_configured',
      'The server does not have a public web address configured for invite links.'
    ],
    [
      'invite_state_changed',
      'This invite was already accepted, revoked, or replaced. Refresh and try again.'
    ],
    ['send_failed', 'Could not send the email. Check your email configuration and try again.'],
    ['last_admin', 'Someone has to stay an administrator.'],
    ['cannot_change_own_capabilities', 'You cannot change your own access.'],
    ['cannot_promote_disabled_account', 'A removed account cannot be made an administrator.'],
    ['cannot_grant_administer', 'Accounts on this server cannot be made administrators.'],
    ['unknown_capability', 'That permission is not recognized by this server.']
  ])('uses the mapped sentence from createFriendInvite for %s', async (code, expected) => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => new Response(JSON.stringify({ error: code }), { status: 400 }))
    );
    await expect(createFriendInvite('friend@example.com')).rejects.toSatisfy((err: unknown) => {
      expect(describePeopleError(err, 'Fallback')).toBe(expected);
      return true;
    });
  });
});

describe('describeInviteCreatedOutcome', () => {
  it('returns a warning toast when emailSendFailed is true for new and rotated invites', () => {
    const created: FriendInviteView = {
      id: 'inv-1',
      email: 'friend@example.com',
      inviteUrl: 'https://app.test/invite/token-123',
      expiresAtUtc: '2026-12-18T00:00:00Z',
      emailSent: false,
      emailInLogs: false,
      emailSendFailed: true
    };

    const createdOutcome = describeInviteCreatedOutcome(created, false);
    expect(createdOutcome.tone).toBe('warning');
    expect(createdOutcome.message).toContain('copy the link');

    const rotatedOutcome = describeInviteCreatedOutcome(created, true);
    expect(rotatedOutcome.tone).toBe('warning');
    expect(rotatedOutcome.message).toContain('copy it below');
  });

  it('returns success or info for normal delivery modes', () => {
    expect(
      describeInviteCreatedOutcome(
        { email: 'a@example.com', emailSent: true, emailInLogs: false, emailSendFailed: false },
        false
      )
    ).toEqual({ tone: 'success', message: 'Invite emailed to a@example.com.' });

    expect(
      describeInviteCreatedOutcome(
        { email: 'a@example.com', emailSent: false, emailInLogs: true, emailSendFailed: false },
        false
      )
    ).toEqual({
      tone: 'info',
      message: 'No email service configured — copy the link instead.'
    });

    expect(
      describeInviteCreatedOutcome(
        { email: 'a@example.com', emailSent: false, emailInLogs: false, emailSendFailed: false },
        true
      )
    ).toEqual({
      tone: 'success',
      message: 'New link created — the old one stopped working.'
    });

    expect(
      describeInviteCreatedOutcome(
        { email: 'a@example.com', emailSent: false, emailInLogs: false, emailSendFailed: false },
        false
      )
    ).toEqual({
      tone: 'success',
      message: 'Invite link created — copy it and send it over.'
    });
  });
});
