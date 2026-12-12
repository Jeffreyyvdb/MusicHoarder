import { describe, expect, it, vi } from 'vitest';
import { isPathAllowedFor } from '#lib/nav.ts';
import type { EmptyLibraryAudience } from '#lib/library/empty-library-actions.ts';
import {
  overviewFilterEmptyState,
  overviewFilterHref,
  parseHomeFilter,
  resolveOverviewFilterBodyState,
  type HomeFilter,
  type OverviewFilterBodyInput
} from './overview-filters.ts';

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

describe('parseHomeFilter', () => {
  it('returns valid filters for admins', () => {
    const valid: HomeFilter[] = ['all', 'recents', 'playlists', 'discover', 'local'];
    for (const filter of valid) {
      expect(parseHomeFilter(filter, true)).toBe(filter);
    }
  });

  it('clamps local to all for non-admin users', () => {
    expect(parseHomeFilter('local', false)).toBe('all');
    expect(parseHomeFilter('discover', false)).toBe('discover');
    expect(parseHomeFilter('playlists', false)).toBe('playlists');
    expect(parseHomeFilter('recents', false)).toBe('recents');
  });

  it('falls back to all for missing, empty, or unknown filter values', () => {
    expect(parseHomeFilter(null, true)).toBe('all');
    expect(parseHomeFilter(undefined, false)).toBe('all');
    expect(parseHomeFilter('', true)).toBe('all');
    expect(parseHomeFilter('albums', true)).toBe('all');
    expect(parseHomeFilter('DISCOVER', true)).toBe('all');
  });
});

describe('overviewFilterHref', () => {
  it('sets ?filter=<id> for non-all filters and deletes ?filter= for all', () => {
    const base = new URL('http://localhost/overview');
    expect(overviewFilterHref(base, 'discover', true)).toBe('/overview?filter=discover');
    expect(overviewFilterHref(base, 'playlists', false)).toBe('/overview?filter=playlists');
    expect(overviewFilterHref(base, 'recents', false)).toBe('/overview?filter=recents');
    expect(overviewFilterHref(base, 'local', true)).toBe('/overview?filter=local');

    const filtered = new URL('http://localhost/overview?filter=discover');
    expect(overviewFilterHref(filtered, 'all', true)).toBe('/overview');
  });

  it('strips ?filter= when a non-admin requests local and preserves unrelated params', () => {
    const withExtra = new URL('http://localhost/overview?filter=discover&foo=bar');
    expect(overviewFilterHref(withExtra, 'local', false)).toBe('/overview?foo=bar');
    expect(overviewFilterHref(withExtra, 'all', false)).toBe('/overview?foo=bar');
    expect(overviewFilterHref(withExtra, 'playlists', false)).toBe(
      '/overview?filter=playlists&foo=bar'
    );
  });
});

describe('resolveOverviewFilterBodyState', () => {
  const baseInput: OverviewFilterBodyInput = {
    effectiveFilter: 'all',
    hasVisibleRecentsShelves: false,
    hasVisibleDiscoverShelves: false,
    playlistsCount: 0,
    playlistsLoading: false,
    playlistsHasLoaded: true,
    playlistsError: null
  };

  it('returns shelves for all and local views', () => {
    expect(resolveOverviewFilterBodyState({ ...baseInput, effectiveFilter: 'all' })).toBe(
      'shelves'
    );
    expect(resolveOverviewFilterBodyState({ ...baseInput, effectiveFilter: 'local' })).toBe(
      'shelves'
    );
  });

  it('resolves playlists filter states across loading, error, empty, and populated', () => {
    expect(
      resolveOverviewFilterBodyState({
        ...baseInput,
        effectiveFilter: 'playlists',
        playlistsLoading: true,
        playlistsHasLoaded: false
      })
    ).toBe('loading');

    expect(
      resolveOverviewFilterBodyState({
        ...baseInput,
        effectiveFilter: 'playlists',
        playlistsLoading: false,
        playlistsHasLoaded: false
      })
    ).toBe('loading');

    expect(
      resolveOverviewFilterBodyState({
        ...baseInput,
        effectiveFilter: 'playlists',
        playlistsError: 'Network error',
        playlistsHasLoaded: false
      })
    ).toBe('error');

    expect(
      resolveOverviewFilterBodyState({
        ...baseInput,
        effectiveFilter: 'playlists',
        playlistsError: 'Network error',
        playlistsLoading: true,
        playlistsHasLoaded: false
      })
    ).toBe('error');

    expect(
      resolveOverviewFilterBodyState({
        ...baseInput,
        effectiveFilter: 'playlists',
        playlistsHasLoaded: true
      })
    ).toBe('empty');

    expect(
      resolveOverviewFilterBodyState({
        ...baseInput,
        effectiveFilter: 'playlists',
        playlistsCount: 2,
        playlistsError: 'Stale error'
      })
    ).toBe('shelves');
  });

  it('resolves recents filter states across shelves, loading, error, and empty', () => {
    expect(
      resolveOverviewFilterBodyState({
        ...baseInput,
        effectiveFilter: 'recents',
        hasVisibleRecentsShelves: true,
        playlistsLoading: true,
        playlistsHasLoaded: false
      })
    ).toBe('shelves');

    expect(
      resolveOverviewFilterBodyState({
        ...baseInput,
        effectiveFilter: 'recents',
        playlistsLoading: true,
        playlistsHasLoaded: false
      })
    ).toBe('loading');

    expect(
      resolveOverviewFilterBodyState({
        ...baseInput,
        effectiveFilter: 'recents',
        playlistsError: 'Server unreachable',
        playlistsHasLoaded: false
      })
    ).toBe('error');

    expect(
      resolveOverviewFilterBodyState({
        ...baseInput,
        effectiveFilter: 'recents',
        playlistsCount: 1,
        playlistsError: null,
        playlistsHasLoaded: true
      })
    ).toBe('empty');
  });

  it('resolves discover filter states between shelves and empty', () => {
    expect(
      resolveOverviewFilterBodyState({
        ...baseInput,
        effectiveFilter: 'discover',
        hasVisibleDiscoverShelves: true
      })
    ).toBe('shelves');

    expect(
      resolveOverviewFilterBodyState({
        ...baseInput,
        effectiveFilter: 'discover',
        hasVisibleDiscoverShelves: false
      })
    ).toBe('empty');
  });
});

describe('overviewFilterEmptyState', () => {
  it('matches the approved Discover empty state for admins with Scan library, Browse Discover, and Show all', () => {
    const onScan = vi.fn();
    const onShowAll = vi.fn();
    const state = overviewFilterEmptyState('discover', ADMIN, {
      onScan,
      onAddFromLink: vi.fn(),
      onShowAll
    });

    expect(state.title).toBe('Nothing to discover yet');
    expect(state.action.label).toBe('Scan library');
    expect(state.action.variant).toBe('default');
    expect(state.action.onclick).toBe(onScan);
    expect(state.secondaryActions.map((a) => a.label)).toEqual(['Browse Discover', 'Show all']);
    expect(state.secondaryActions[0].href).toBe('/discover');
    expect(state.secondaryActions[1].onclick).toBe(onShowAll);
  });

  it('includes Show all and role-aware actions for Recents empty state', () => {
    const onShowAll = vi.fn();
    const state = overviewFilterEmptyState('recents', ADMIN, {
      onScan: vi.fn(),
      onAddFromLink: vi.fn(),
      onShowAll
    });

    expect(state.title).toBe('Nothing in Recents yet');
    expect(state.action.label).toBe('Scan library');
    const showAll = state.secondaryActions.at(-1);
    expect(showAll?.label).toBe('Show all');
    showAll?.onclick?.();
    expect(onShowAll).toHaveBeenCalledTimes(1);
  });

  it('hides mutating actions for read-only demo accounts and non-requesting friends', () => {
    for (const filter of ['recents', 'discover'] as const) {
      for (const user of [DEMO, MEMBER]) {
        const state = overviewFilterEmptyState(filter, user, {
          onScan: vi.fn(),
          onAddFromLink: vi.fn(),
          onShowAll: vi.fn()
        });
        const labels = [state.action, ...state.secondaryActions].map((a) => a.label);
        expect(labels).not.toContain('Scan library');
        expect(labels).not.toContain('Add from link');
        expect(labels).toContain('Show all');
      }
    }
  });

  it('only emits hrefs allowed by isPathAllowedFor across all roles and filters', () => {
    const users = [ADMIN, REQUESTER, MEMBER, DEMO];
    for (const user of users) {
      for (const filter of ['recents', 'discover'] as const) {
        const state = overviewFilterEmptyState(filter, user, {
          onScan: vi.fn(),
          onAddFromLink: vi.fn(),
          onShowAll: vi.fn()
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
