import { describe, expect, it } from 'vitest';
import { hasReviewQueue } from '#lib/auth/capabilities.ts';
import { navGroupsFor } from '#lib/nav.ts';
import type { Capability } from '#lib/auth/session-types.ts';

const accounts = {
  admin: { role: 'Admin' as const, isAdmin: true },
  demo: { role: 'Demo' as const, isAdmin: false, capabilities: [] as Capability[] },
  member: { role: 'Member' as const, isAdmin: false, capabilities: [] as Capability[] },
  requester: {
    role: 'Member' as const,
    isAdmin: false,
    capabilities: ['DownloadMusic', 'TrackListening'] as Capability[]
  }
};

describe('hasReviewQueue', () => {
  it.each(Object.entries(accounts))('agrees with whether the %s has the Inbox', (_, user) => {
    expect(hasReviewQueue(user)).toBe(navGroupsFor(user).some((group) => group.id === 'inbox'));
  });

  it('marks songs for review for the admin and the demo only', () => {
    expect(hasReviewQueue(accounts.admin)).toBe(true);
    expect(hasReviewQueue(accounts.demo)).toBe(true);
    expect(hasReviewQueue(accounts.requester)).toBe(false);
    expect(hasReviewQueue(null)).toBe(false);
  });
});
