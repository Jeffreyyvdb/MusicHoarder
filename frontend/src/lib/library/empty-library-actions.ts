import {
  Compass,
  FileUp,
  FolderOpen,
  Library,
  Link2,
  ListMusic,
  MessageCircle,
  Music2,
  ScanLine,
  Search,
  Settings,
  Workflow
} from '@lucide/svelte';
import { canRequestMusic, isAdmin, isDemo } from '#lib/auth/capabilities.ts';
import type { SessionUser } from '#lib/auth/session-types.ts';
import type { EmptyStateAction } from '#lib/components/ui/empty-state/index.ts';
import { offersChats, offersMusicSources } from '#lib/native/ios-limits.ts';

export type EmptyLibrarySurface =
  | 'overview'
  | 'tracks'
  | 'albums'
  | 'artists'
  | 'stats'
  | 'directories';

export type EmptyLibraryAudience =
  | Pick<SessionUser, 'role' | 'isAdmin' | 'capabilities'>
  | null
  | undefined;

export type EmptyLibraryHandlers = {
  /** Triggers an enrichment scan and opens the live pipeline overlay. */
  onScan?: () => void;
  /** Disables the scan button while a scan request is in flight. */
  scanning?: boolean;
  /** Opens the search, which finds catalog music and accepts a pasted link. */
  onFindMusic?: () => void;
  /** Opens the AddFromUrlDialog modal/sheet. */
  onAddFromLink?: () => void;
  /** Opens the list import sheet. */
  onImportList?: () => void;
};

export type EmptyLibraryCopy = {
  title: string;
  hint: string;
  action: EmptyStateAction;
  secondaryActions: EmptyStateAction[];
};

const SURFACE_TITLES: Record<EmptyLibrarySurface, string> = {
  overview: 'Your library is empty',
  tracks: 'No tracks yet',
  albums: 'No albums yet',
  artists: 'No artists yet',
  stats: 'Nothing indexed yet',
  directories: 'No tracks indexed yet'
};

/**
 * Resolves the role-aware empty-library title, hint, primary action, and secondary links for
 * `/overview`, `/library`, `/tracks`, `/artists`, `/stats`, and `/directories`.
 *
 * Every link emitted here matches `isPathAllowedFor` in `#lib/nav.ts`, and mutating actions
 * (`Scan library`, `Add from link`) are hidden for the read-only demo account.
 */
export function emptyLibraryState(
  user: EmptyLibraryAudience,
  surface: EmptyLibrarySurface,
  handlers: EmptyLibraryHandlers = {}
): EmptyLibraryCopy {
  const title = SURFACE_TITLES[surface];

  if (isDemo(user) && !offersMusicSources()) {
    return {
      title,
      hint: 'This demo account is read-only.',
      action: { label: 'Open Settings', icon: Settings, variant: 'default', href: '/settings' },
      secondaryActions: []
    };
  }

  if (isDemo(user)) {
    return {
      title,
      hint: 'This demo account is read-only. Explore Discover to see how members find music.',
      action: {
        label: 'Browse Discover',
        icon: Compass,
        variant: 'default',
        href: '/discover'
      },
      secondaryActions: []
    };
  }

  if (isAdmin(user)) {
    const action: EmptyStateAction = handlers.onScan
      ? {
          label: handlers.scanning ? 'Scanning…' : 'Scan library',
          icon: ScanLine,
          variant: 'default',
          onclick: handlers.onScan,
          disabled: handlers.scanning
        }
      : {
          label: 'Open Pipeline',
          icon: Workflow,
          variant: 'default',
          href: '/pipeline'
        };

    const isManageSurface = surface === 'stats' || surface === 'directories';
    const pipelineLink: EmptyStateAction[] = handlers.onScan
      ? [{ label: 'Open Pipeline', icon: Workflow, href: '/pipeline' }]
      : [];

    if (!offersMusicSources()) {
      return {
        title,
        hint:
          surface === 'stats'
            ? 'Scan your source folders to build your library, or open Pipeline to follow progress.'
            : surface === 'directories'
              ? 'Folders appear here once a scan has read your source library, or open Pipeline to follow progress.'
              : 'Scan your source folders to build your library.',
        action,
        secondaryActions: isManageSurface ? pipelineLink : []
      };
    }

    if (isManageSurface) {
      return {
        title,
        hint:
          surface === 'stats'
            ? 'Scan your source folders to build your library, or open Pipeline to follow progress.'
            : 'Folders appear here once a scan has read your source library, or open Pipeline to follow progress.',
        action,
        secondaryActions: [
          {
            label: 'Check source folders',
            icon: FolderOpen,
            href: '/settings?tab=sources'
          },
          ...pipelineLink,
          {
            label: 'Connect Spotify',
            icon: Music2,
            href: '/spotify'
          }
        ]
      };
    }

    const secondaryActions: EmptyStateAction[] = [
      {
        label: 'Check source folders',
        icon: FolderOpen,
        href: '/settings?tab=sources'
      },
      ...(handlers.onAddFromLink
        ? [
            {
              label: 'Add from link',
              icon: Link2,
              onclick: handlers.onAddFromLink
            } satisfies EmptyStateAction
          ]
        : []),
      {
        label: 'Connect Spotify',
        icon: Music2,
        href: '/spotify'
      }
    ];

    return {
      title,
      hint:
        surface === 'overview'
          ? 'Scan your source folders to build your library, or add your first tracks from a link or Spotify.'
          : 'Scan your source folders, add tracks from a link, or connect Spotify to build your library.',
      action,
      secondaryActions
    };
  }

  if (canRequestMusic(user)) {
    const discover: EmptyStateAction = {
      label: 'Browse Discover',
      icon: Compass,
      href: '/discover'
    };
    const importList: EmptyStateAction[] = handlers.onImportList
      ? [{ label: 'Import a list', icon: FileUp, onclick: handlers.onImportList }]
      : [];
    if (!handlers.onFindMusic) {
      return {
        title,
        hint: 'Browse Discover to request your first songs.',
        action: { ...discover, variant: 'default' },
        secondaryActions: importList
      };
    }
    return {
      title,
      hint: 'Search for a song or paste a link to add your first music. Or import a list from Spotify, Apple Music or another service.',
      action: {
        label: 'Search or paste a link',
        icon: Search,
        variant: 'default',
        onclick: handlers.onFindMusic
      },
      secondaryActions: [...importList, discover]
    };
  }

  if (!offersChats()) {
    return {
      title,
      hint: 'Nothing is in your library yet. Songs someone shares with you show up here.',
      action: { label: 'Open Settings', icon: Settings, variant: 'default', href: '/settings' },
      secondaryActions: []
    };
  }

  return {
    title,
    hint: 'Your account cannot add music yet. Ask the person who invited you to turn it on. Songs they share with you show up here and in Chats.',
    action: {
      label: 'Open Chats',
      icon: MessageCircle,
      variant: 'default',
      href: '/chats'
    },
    secondaryActions: []
  };
}

/**
 * Resolves the role-aware empty-listening title, hint, primary action, and secondary links for
 * `/listening`. When playable tracks already exist in the library, guides the user to play from
 * Library or My tracks; when the library itself is empty, delegates to `emptyLibraryState`.
 */
export function emptyListeningState(
  user: EmptyLibraryAudience,
  hasTracks: boolean,
  handlers: EmptyLibraryHandlers = {}
): EmptyLibraryCopy {
  const title = 'No streams recorded yet';

  if (hasTracks) {
    return {
      title,
      hint: 'MusicHoarder keeps a history of what you play from now on. Play a few tracks and your stats show up here.',
      action: {
        label: 'Browse Library',
        icon: Library,
        variant: 'default',
        href: '/library'
      },
      secondaryActions: [
        {
          label: 'Browse My tracks',
          icon: ListMusic,
          href: '/tracks'
        }
      ]
    };
  }

  const base = emptyLibraryState(user, 'overview', handlers);
  return { ...base, title };
}
