import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ApiError, createFriendInvite, type FriendInviteView } from '#lib/api-client.ts';
import {
  describeInviteCreatedOutcome,
  describePeopleError,
  validateInviteEmail
} from '#lib/components/settings/people-invite.ts';

const HERE = dirname(fileURLToPath(import.meta.url));

afterEach(() => vi.unstubAllGlobals());

describe('validateInviteEmail', () => {
  it('rejects empty and whitespace-only values', () => {
    expect(validateInviteEmail('')).toBe('Enter an email address.');
    expect(validateInviteEmail('   ')).toBe('Enter an email address.');
  });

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
    ['unknown_capability', 'That permission is not recognized by this server.']
  ])('matches structured ApiError.code %s even when message is unformatted', (code, expected) => {
    const err = new ApiError(code.replaceAll('_', ' '), code, 400);
    expect(describePeopleError(err, 'Fallback')).toBe(expected);
  });

  it('falls back to ApiError.message, Error.message, or fallback string for unknown errors', () => {
    expect(describePeopleError(new ApiError('Custom server message', null, 500), 'Fallback')).toBe(
      'Custom server message'
    );
    expect(describePeopleError(new Error('Network down'), 'Fallback')).toBe('Network down');
    expect(describePeopleError('unexpected', 'Fallback')).toBe('Fallback');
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

describe('createFriendInvite partial email failure recovery', () => {
  it('resolves with full invite metadata and inviteUrl when emailSendFailed is true', async () => {
    const payload: FriendInviteView = {
      id: 'inv-42',
      email: 'friend@example.com',
      inviteUrl: 'https://app.test/invite/raw-token',
      expiresAtUtc: '2026-12-18T00:00:00Z',
      emailSent: false,
      emailInLogs: false,
      emailSendFailed: true
    };
    vi.stubGlobal(
      'fetch',
      vi.fn(
        async () =>
          new Response(JSON.stringify(payload), {
            status: 200,
            headers: { 'content-type': 'application/json' }
          })
      )
    );

    const created = await createFriendInvite('friend@example.com', true);
    expect(created).toEqual(payload);
    expect(created.emailSendFailed).toBe(true);
    expect(created.inviteUrl).toBe('https://app.test/invite/raw-token');
  });

  it('wires PeopleCard to structured error matching and warning toast on emailSendFailed', () => {
    const src = readFileSync(resolve(HERE, 'PeopleCard.svelte'), 'utf8');
    expect(src).not.toContain("raw.includes('400')");
    expect(src).not.toContain("message.includes('last_admin')");
    expect(src).not.toContain("message.includes('cannot_change_own_capabilities')");
    expect(src).toContain('validateInviteEmail(inviteEmail)');
    expect(src).toContain('describePeopleError(');
    expect(src).toContain('describeInviteCreatedOutcome(');
    expect(src).toContain("if (outcome.tone === 'warning') toast.warning(outcome.message);");
    expect(src).toContain('mintedUrls = { ...mintedUrls, [created.id]: created.inviteUrl }');
  });
});
