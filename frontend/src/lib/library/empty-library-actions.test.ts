import { afterEach, describe, expect, it, vi } from 'vitest';
import { isPathAllowedFor } from '#lib/nav.ts';
import {
  emptyLibraryState,
  emptyListeningState,
  type EmptyLibraryAudience,
  type EmptyLibrarySurface
} from './empty-library-actions.ts';

const LIBRARY_SURFACES: EmptyLibrarySurface[] = ['overview', 'tracks', 'albums', 'artists'];
const MANAGE_SURFACES: EmptyLibrarySurface[] = ['stats', 'directories'];
const ALL_SURFACES: EmptyLibrarySurface[] = [...LIBRARY_SURFACES, ...MANAGE_SURFACES];

const ADMIN: EmptyLibraryAudience = {
  role: 'Admin',
  isAdmin: true,
  capabilities: ['DownloadMusic']
};

const REQUESTER: EmptyLibraryAudience = {
  role: 'Member',
  isAdmin: false,
  capabilities: ['DownloadMusic']
};

const MEMBER: EmptyLibraryAudience = {
  role: 'Member',
  isAdmin: false,
  capabilities: []
};

const DEMO: EmptyLibraryAudience = {
  role: 'Demo',
  isAdmin: false,
  capabilities: []
};

const ALL_USERS = [ADMIN, REQUESTER, MEMBER, DEMO];

function pathnameOf(href: string): string {
  return href.split(/[?#]/)[0];
}

function hrefsOf(state: ReturnType<typeof emptyLibraryState>): string[] {
  return [state.action, ...state.secondaryActions]
    .map((a) => a.href)
    .filter((h): h is string => typeof h === 'string');
}

function disallowedHrefs(
  state: ReturnType<typeof emptyLibraryState>,
  user: EmptyLibraryAudience,
  { ios = false } = {}
): string[] {
  return hrefsOf(state).filter((href) => {
    if (!isPathAllowedFor(pathnameOf(href), user)) return true;
    if (!ios) return false;
    return (
      href.includes('/spotify') ||
      href.includes('/discover') ||
      href.includes('/chats') ||
      href.includes('tab=sources')
    );
  });
}

function runOnIos() {
  vi.stubGlobal('window', {
    Capacitor: { isNativePlatform: () => true, getPlatform: () => 'ios' }
  });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('emptyLibraryState', () => {
  it('disables Scan library while scanning is in flight', () => {
    for (const surface of ['overview', 'stats', 'directories'] as const) {
      const state = emptyLibraryState(ADMIN, surface, {
        onScan: vi.fn(),
        scanning: true
      });
      expect(state.action.label).toBe('Scanning…');
      expect(state.action.disabled).toBe(true);
    }
  });

  it('gives Admin Scan library and manage secondary pills on Stats and Directories', () => {
    const onScan = vi.fn();
    for (const surface of MANAGE_SURFACES) {
      const withScan = emptyLibraryState(ADMIN, surface, {
        onScan,
        onAddFromLink: vi.fn()
      });
      expect(withScan.action.label).toBe('Scan library');
      expect(withScan.action.onclick).toBe(onScan);
      expect(withScan.secondaryActions.map((a) => a.label)).toEqual([
        'Check source folders',
        'Open Pipeline',
        'Connect Spotify'
      ]);

      const withoutScan = emptyLibraryState(ADMIN, surface);
      expect(withoutScan.action.label).toBe('Open Pipeline');
      expect(withoutScan.action.href).toBe('/pipeline');
      expect(withoutScan.secondaryActions.map((a) => a.label)).toEqual([
        'Check source folders',
        'Connect Spotify'
      ]);
    }
  });

  it('starts a member who can request music with search, then a list, then Discover', () => {
    const onFindMusic = vi.fn();
    const onImportList = vi.fn();
    for (const surface of ALL_SURFACES) {
      const state = emptyLibraryState(REQUESTER, surface, {
        onScan: vi.fn(),
        onFindMusic,
        onImportList,
        onAddFromLink: vi.fn()
      });

      expect(state.action.onclick).toBe(onFindMusic);
      expect(state.secondaryActions.map((a) => a.label)).toEqual([
        'Import a list',
        'Browse Discover'
      ]);
      expect(state.secondaryActions[0].onclick).toBe(onImportList);
      expect(state.hint).not.toMatch(/connect spotify/i);
    }
  });

  it('tells a member who cannot request music who to ask, and offers no way to add it', () => {
    for (const surface of ALL_SURFACES) {
      const state = emptyLibraryState(MEMBER, surface, {
        onFindMusic: vi.fn(),
        onImportList: vi.fn(),
        onAddFromLink: vi.fn()
      });
      expect(state.hint).toContain('Ask the person who invited you');
      expect([state.action, ...state.secondaryActions].every((a) => !a.onclick)).toBe(true);
    }
  });

  it('hides all mutating actions for the read-only demo user across every surface', () => {
    for (const surface of ALL_SURFACES) {
      const state = emptyLibraryState(DEMO, surface, {
        onScan: vi.fn(),
        onAddFromLink: vi.fn()
      });

      const allActions = [state.action, ...state.secondaryActions];
      expect(allActions.every((a) => a.onclick === undefined)).toBe(true);
      expect(allActions.map((a) => a.label)).not.toContain('Scan library');
      expect(allActions.map((a) => a.label)).not.toContain('Add from link');
      expect(state.hint.toLowerCase()).toContain('read-only');
    }
  });

  it('only emits hrefs allowed by isPathAllowedFor for every role and surface', () => {
    for (const user of ALL_USERS) {
      for (const surface of ALL_SURFACES) {
        const state = emptyLibraryState(user, surface, {
          onScan: vi.fn(),
          onAddFromLink: vi.fn()
        });
        expect(disallowedHrefs(state, user)).toEqual([]);
      }
    }
  });

  it('respects iOS capability gates on Stats and Directories for every role', () => {
    runOnIos();
    for (const user of ALL_USERS) {
      for (const surface of MANAGE_SURFACES) {
        const state = emptyLibraryState(user, surface, {
          onScan: vi.fn(),
          onAddFromLink: vi.fn()
        });
        expect(disallowedHrefs(state, user, { ios: true })).toEqual([]);
      }
    }

    const adminStats = emptyLibraryState(ADMIN, 'stats', { onScan: vi.fn() });
    expect(adminStats.action.label).toBe('Scan library');
    expect(adminStats.secondaryActions.map((a) => a.label)).toEqual(['Open Pipeline']);

    const adminDirsNoScan = emptyLibraryState(ADMIN, 'directories');
    expect(adminDirsNoScan.action.label).toBe('Open Pipeline');
    expect(adminDirsNoScan.secondaryActions).toEqual([]);
  });
});

describe('emptyListeningState', () => {
  it('offers Browse Library and Browse My tracks when playable tracks exist', () => {
    for (const user of ALL_USERS) {
      const state = emptyListeningState(user, true, { onScan: vi.fn() });
      expect(state.title).toBe('No streams recorded yet');
      expect(state.action.label).toBe('Browse Library');
      expect(state.action.href).toBe('/library');
      expect(state.secondaryActions.map((a) => ({ label: a.label, href: a.href }))).toEqual([
        { label: 'Browse My tracks', href: '/tracks' }
      ]);
      expect(disallowedHrefs(state, user)).toEqual([]);
    }
  });

  it('delegates to role-aware first-run actions when the library is empty', () => {
    const onScan = vi.fn();
    const admin = emptyListeningState(ADMIN, false, { onScan });
    expect(admin.title).toBe('No streams recorded yet');
    expect(admin.action.label).toBe('Scan library');
    expect(admin.action.onclick).toBe(onScan);

    const requester = emptyListeningState(REQUESTER, false, { onScan });
    expect(requester.title).toBe('No streams recorded yet');
    expect(requester.action.label).toBe('Browse Discover');
    expect(requester.action.href).toBe('/discover');

    const demo = emptyListeningState(DEMO, false, { onScan });
    expect(demo.title).toBe('No streams recorded yet');
    expect(demo.action.label).toBe('Browse Discover');
    expect(demo.action.href).toBe('/discover');
    expect([demo.action, ...demo.secondaryActions].every((a) => a.onclick === undefined)).toBe(
      true
    );

    const member = emptyListeningState(MEMBER, false, { onScan });
    expect(member.title).toBe('No streams recorded yet');
    expect(member.action.label).toBe('Open Chats');
    expect(member.action.href).toBe('/chats');
  });

  it('only emits hrefs allowed by isPathAllowedFor on browser and iOS', () => {
    for (const ios of [false, true]) {
      if (ios) runOnIos();
      else vi.unstubAllGlobals();

      for (const user of ALL_USERS) {
        for (const hasTracks of [false, true]) {
          const state = emptyListeningState(user, hasTracks, { onScan: vi.fn() });
          expect(disallowedHrefs(state, user, { ios })).toEqual([]);
        }
      }
    }
  });
});
