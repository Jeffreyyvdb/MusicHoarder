import { describe, expect, it } from 'vitest';
import {
  can,
  canEditLibrary,
  canRequestMusic,
  canStreamCatalog,
  isAdmin,
  isDemo
} from '#lib/auth/capabilities.ts';

describe('canEditLibrary', () => {
  it('is everyone signed in but the shared demo', () => {
    expect(canEditLibrary({ role: 'Admin' })).toBe(true);
    expect(canEditLibrary({ role: 'Member' })).toBe(true);
    expect(canEditLibrary({ role: 'Demo' })).toBe(false);
    expect(canEditLibrary(null)).toBe(false);
  });
});

type Audience = Parameters<typeof can>[0];

describe('can, isAdmin and isDemo', () => {
  it.each<[string, Audience, { admin: boolean; demo: boolean; can: boolean }]>([
    [
      'isAdmin false beats role Admin',
      { role: 'Admin', isAdmin: false, capabilities: [] },
      { admin: false, demo: false, can: false }
    ],
    ['role Admin without isAdmin', { role: 'Admin' }, { admin: true, demo: false, can: true }],
    ['role Member without isAdmin', { role: 'Member' }, { admin: false, demo: false, can: false }],
    [
      'admin with an empty list',
      { role: 'Member', isAdmin: true, capabilities: [] },
      { admin: true, demo: false, can: true }
    ],
    [
      'member with the capability',
      { role: 'Member', isAdmin: false, capabilities: ['ManageOwnShares'] },
      { admin: false, demo: false, can: true }
    ],
    [
      'member without the capability',
      { role: 'Member', isAdmin: false, capabilities: ['TrackListening'] },
      { admin: false, demo: false, can: false }
    ],
    [
      'demo',
      { role: 'Demo', isAdmin: false, capabilities: [] },
      { admin: false, demo: true, can: false }
    ],
    ['no account', null, { admin: false, demo: false, can: false }]
  ])('%s', (_name, user, expected) => {
    expect(isAdmin(user)).toBe(expected.admin);
    expect(isDemo(user)).toBe(expected.demo);
    expect(can(user, 'ManageOwnShares')).toBe(expected.can);
  });
});

describe('canRequestMusic', () => {
  it('is never true for the demo or for no account, always true for an admin, else exactly DownloadMusic', () => {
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

describe('canStreamCatalog', () => {
  it('is true for every signed-in account but the demo, whatever it may request', () => {
    expect(canStreamCatalog(null)).toBe(false);
    expect(canStreamCatalog({ role: 'Demo' })).toBe(false);
    expect(canStreamCatalog({ role: 'Member' })).toBe(true);
    expect(canStreamCatalog({ role: 'Admin' })).toBe(true);
  });
});
