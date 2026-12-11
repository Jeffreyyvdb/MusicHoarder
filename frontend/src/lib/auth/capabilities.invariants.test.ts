import { describe, expect, it } from 'vitest';
import { can, canRequestMusic, isAdmin, isDemo } from './capabilities';
import type { Capability } from './session-types';

const CAPABILITIES: Capability[] = [
  'DownloadMusic',
  'TrackListening',
  'ManageOwnShares',
  'Administer'
];

function powerset<T>(items: readonly T[]): T[][] {
  const sets: T[][] = [[]];
  for (const item of items) for (const set of [...sets]) sets.push([...set, item]);
  return sets;
}

type Audience = Parameters<typeof can>[0];

const AUDIENCES: Audience[] = [
  null,
  undefined,
  ...['Admin', 'Demo', 'Member', 'Owner', undefined].flatMap((role) =>
    [true, false, undefined].flatMap((admin) =>
      [undefined, ...powerset(CAPABILITIES)].map(
        (capabilities) => ({ role, isAdmin: admin, capabilities }) as Audience
      )
    )
  )
];

describe('can() over every audience × capability', () => {
  it('is total: a boolean for every one of the 257 × 4 inputs', () => {
    for (const user of AUDIENCES)
      for (const c of CAPABILITIES)
        expect(typeof can(user, c), JSON.stringify([user, c])).toBe('boolean');
  });

  it('gives an admin every capability, whatever its stored list says', () => {
    const missing = AUDIENCES.filter((user) => isAdmin(user)).flatMap((user) =>
      CAPABILITIES.filter((c) => !can(user, c)).map((c) => JSON.stringify([user, c]))
    );
    expect(missing, 'admin audiences refused a capability').toEqual([]);
  });

  it('gives anyone else exactly the capabilities listed, and nothing without an account', () => {
    const wrong: string[] = [];
    for (const user of AUDIENCES) {
      if (isAdmin(user)) continue;
      for (const c of CAPABILITIES) {
        const expected = !!user && (user.capabilities ?? []).includes(c);
        if (can(user, c) !== expected) wrong.push(JSON.stringify([user, c]));
      }
    }
    expect(wrong, 'non-admin audiences whose can() differs from their list').toEqual([]);
  });

  it('reads isAdmin over the role whenever the payload carries it', () => {
    for (const user of AUDIENCES) {
      if (!user) continue;
      expect(isAdmin(user)).toBe(user.isAdmin ?? user.role === 'Admin');
      expect(isDemo(user)).toBe(user.role === 'Demo');
    }
  });
});

describe('canRequestMusic() over every audience', () => {
  it('is never true for the demo or for no account, always true for an admin, else exactly DownloadMusic', () => {
    const wrong: string[] = [];
    for (const user of AUDIENCES) {
      const expected = !!user && !isDemo(user) && (isAdmin(user) || can(user, 'DownloadMusic'));
      if (canRequestMusic(user) !== expected) wrong.push(JSON.stringify(user));
    }
    expect(wrong).toEqual([]);
    expect(canRequestMusic(null)).toBe(false);
    expect(canRequestMusic({ role: 'Demo', isAdmin: false, capabilities: ['DownloadMusic'] })).toBe(
      false
    );
    expect(canRequestMusic({ role: 'Member', isAdmin: false, capabilities: [] })).toBe(false);
    expect(
      canRequestMusic({ role: 'Member', isAdmin: false, capabilities: ['DownloadMusic'] })
    ).toBe(true);
    expect(canRequestMusic({ role: 'Admin', isAdmin: true, capabilities: [] })).toBe(true);
  });
});
