import { describe, expect, it, vi } from 'vitest';
import { isPathAllowedFor } from '#lib/nav.ts';
import {
  emptyLibraryState,
  type EmptyLibraryAudience,
  type EmptyLibrarySurface
} from './empty-library-actions.ts';

const SURFACES: EmptyLibrarySurface[] = ['overview', 'tracks', 'albums', 'artists'];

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

function pathnameOf(href: string): string {
  return href.split(/[?#]/)[0];
}

describe('emptyLibraryState', () => {
  it('disables Scan library while scanning is in flight', () => {
    const state = emptyLibraryState(ADMIN, 'overview', {
      onScan: vi.fn(),
      scanning: true
    });
    expect(state.action.label).toBe('Scanning…');
    expect(state.action.disabled).toBe(true);
  });

  it('starts a member who can request music with search, then a list, then Discover', () => {
    const onFindMusic = vi.fn();
    const onImportList = vi.fn();
    for (const surface of SURFACES) {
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
    const state = emptyLibraryState(MEMBER, 'overview', {
      onFindMusic: vi.fn(),
      onImportList: vi.fn(),
      onAddFromLink: vi.fn()
    });
    expect(state.hint).toContain('Ask the person who invited you');
    expect([state.action, ...state.secondaryActions].every((a) => !a.onclick)).toBe(true);
  });

  it('hides all mutating actions for the read-only demo user', () => {
    const state = emptyLibraryState(DEMO, 'overview', {
      onScan: vi.fn(),
      onAddFromLink: vi.fn()
    });

    const allActions = [state.action, ...state.secondaryActions];
    expect(allActions.every((a) => a.onclick === undefined)).toBe(true);
    expect(allActions.map((a) => a.label)).not.toContain('Scan library');
    expect(allActions.map((a) => a.label)).not.toContain('Add from link');
    expect(state.hint.toLowerCase()).toContain('read-only');
  });

  it('only emits hrefs allowed by isPathAllowedFor for every role and surface', () => {
    const users = [ADMIN, REQUESTER, MEMBER, DEMO];
    for (const user of users) {
      for (const surface of SURFACES) {
        const state = emptyLibraryState(user, surface, {
          onScan: vi.fn(),
          onAddFromLink: vi.fn()
        });
        const hrefs = [state.action, ...state.secondaryActions]
          .map((a) => a.href)
          .filter((h): h is string => typeof h === 'string');

        for (const href of hrefs) {
          expect(isPathAllowedFor(pathnameOf(href), user)).toBe(true);
        }
      }
    }
  });
});
