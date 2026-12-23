import Compass from '@lucide/svelte/icons/compass';
import { canRequestMusic, isAdmin, isDemo } from '#lib/auth/capabilities.ts';
import type { EmptyStateAction } from '#lib/components/ui/empty-state/index.ts';
import {
  emptyLibraryState,
  type EmptyLibraryAudience,
  type EmptyLibraryCopy,
  type EmptyLibraryHandlers
} from '#lib/library/empty-library-actions.ts';
import { offersMusicSources } from '#lib/native/ios-limits.ts';

export type HomeFilter = 'all' | 'recents' | 'playlists' | 'discover' | 'local';

const VALID_HOME_FILTERS = new Set<HomeFilter>([
  'all',
  'recents',
  'playlists',
  'discover',
  'local'
]);

/**
 * Parses and validates the `?filter=` query parameter for `/overview`, clamping `local` to `all`
 * when the current user is not an admin.
 */
export function parseHomeFilter(raw: string | null | undefined, admin: boolean): HomeFilter {
  if (!raw || !VALID_HOME_FILTERS.has(raw as HomeFilter)) return 'all';
  const filter = raw as HomeFilter;
  if (filter === 'local' && !admin) return 'all';
  return filter;
}

/**
 * Builds the canonical `/overview` URL (pathname + search) for a chosen filter pill.
 * Selecting `all` (or `local` for a non-admin) deletes `?filter=` so `/overview` stays canonical
 * while preserving any unrelated query parameters.
 */
export function overviewFilterHref(
  currentUrl: Pick<URL, 'href'>,
  next: HomeFilter,
  admin: boolean
): string {
  const effective = parseHomeFilter(next, admin);
  const url = new URL(currentUrl.href);
  if (effective === 'all') url.searchParams.delete('filter');
  else url.searchParams.set('filter', effective);
  return url.pathname + url.search;
}

export type OverviewFilterBodyState = 'shelves' | 'loading' | 'error' | 'empty';

export type OverviewFilterBodyInput = {
  effectiveFilter: HomeFilter;
  hasVisibleRecentsShelves: boolean;
  hasVisibleDiscoverShelves: boolean;
  playlistsCount: number;
  playlistsLoading: boolean;
  playlistsHasLoaded: boolean;
  playlistsError: string | null;
};

/**
 * Resolves whether the active overview filter should display populated shelves, a polite loading
 * indicator, a retryable load error state, or a contextual empty state.
 */
export function resolveOverviewFilterBodyState(
  input: OverviewFilterBodyInput
): OverviewFilterBodyState {
  switch (input.effectiveFilter) {
    case 'playlists':
      if (input.playlistsCount > 0) return 'shelves';
      if (input.playlistsError) return 'error';
      if (input.playlistsLoading || !input.playlistsHasLoaded) return 'loading';
      return 'empty';

    case 'recents':
      if (input.hasVisibleRecentsShelves) return 'shelves';
      if (input.playlistsError && input.playlistsCount === 0) return 'error';
      if (input.playlistsLoading || !input.playlistsHasLoaded) return 'loading';
      return 'empty';

    case 'discover':
      return input.hasVisibleDiscoverShelves ? 'shelves' : 'empty';

    case 'all':
    case 'local':
      return 'shelves';
  }
}

export type OverviewFilterEmptyHandlers = EmptyLibraryHandlers & {
  /** Resets the active overview filter back to `All`. */
  onShowAll: () => void;
};

/**
 * Builds role-aware empty-state copy and actions for the `Recents` and `Discover` overview filters,
 * reusing `emptyLibraryState` so mutating actions stay hidden for read-only demo accounts and
 * non-requesting friends, and appending a `Show all` escape hatch.
 */
export function overviewFilterEmptyState(
  filter: 'recents' | 'discover',
  user: EmptyLibraryAudience,
  handlers: OverviewFilterEmptyHandlers
): EmptyLibraryCopy {
  const base = emptyLibraryState(user, 'overview', handlers);
  const showAllAction: EmptyStateAction = {
    label: 'Show all',
    onclick: handlers.onShowAll
  };

  if (filter === 'discover') {
    const title = 'Nothing to discover yet';

    if (isDemo(user) || !offersMusicSources()) {
      return {
        title,
        hint: base.hint,
        action: base.action,
        secondaryActions: [...base.secondaryActions, showAllAction]
      };
    }

    if (isAdmin(user)) {
      return {
        title,
        hint: 'Build your library by scanning source folders or adding tracks from a link to unlock personalized albums and artists.',
        action: base.action,
        secondaryActions: [
          {
            label: 'Browse Discover',
            icon: Compass,
            href: '/discover'
          },
          showAllAction
        ]
      };
    }

    if (canRequestMusic(user)) {
      return {
        title,
        hint: 'Browse Discover or paste a link to request your first tracks and unlock personalized albums and artists.',
        action: base.action,
        secondaryActions: [...base.secondaryActions, showAllAction]
      };
    }

    return {
      title,
      hint: base.hint,
      action: base.action,
      secondaryActions: [showAllAction]
    };
  }

  const title = 'Nothing in Recents yet';

  if (isDemo(user) || !offersMusicSources()) {
    return {
      title,
      hint: base.hint,
      action: base.action,
      secondaryActions: [...base.secondaryActions, showAllAction]
    };
  }

  if (isAdmin(user)) {
    return {
      title,
      hint: 'Scan your source folders or add tracks from a link to start building your recently added and played shelves.',
      action: base.action,
      secondaryActions: [...base.secondaryActions, showAllAction]
    };
  }

  if (canRequestMusic(user)) {
    return {
      title,
      hint: 'Browse Discover or paste a link to request tracks and see your recently added and played music here.',
      action: base.action,
      secondaryActions: [...base.secondaryActions, showAllAction]
    };
  }

  return {
    title,
    hint: base.hint,
    action: base.action,
    secondaryActions: [showAllAction]
  };
}
