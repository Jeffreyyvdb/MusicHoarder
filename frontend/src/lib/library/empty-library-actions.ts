import {
  Compass,
  FolderOpen,
  Link2,
  MessageCircle,
  Music2,
  ScanLine,
  Settings,
  Workflow
} from '@lucide/svelte';
import { canRequestMusic, isAdmin, isDemo } from '#lib/auth/capabilities.ts';
import type { SessionUser } from '#lib/auth/session-types.ts';
import type { EmptyStateAction } from '#lib/components/ui/empty-state/index.ts';
import { offersChats, offersMusicSources } from '#lib/native/ios-limits.ts';

export type EmptyLibrarySurface = 'overview' | 'tracks' | 'albums' | 'artists';

export type EmptyLibraryAudience =
  | Pick<SessionUser, 'role' | 'isAdmin' | 'capabilities'>
  | null
  | undefined;

export type EmptyLibraryHandlers = {
  /** Triggers an enrichment scan and opens the live pipeline overlay. */
  onScan?: () => void;
  /** Disables the scan button while a scan request is in flight. */
  scanning?: boolean;
  /** Opens the AddFromUrlDialog modal/sheet. */
  onAddFromLink?: () => void;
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
  artists: 'No artists yet'
};

/**
 * Resolves the role-aware empty-library title, hint, primary action, and secondary links for
 * `/overview`, `/library`, `/tracks`, and `/artists`.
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
      hint: 'This demo account is read-only. Open Pipeline to see how MusicHoarder works.',
      action: { label: 'Open Pipeline', icon: Workflow, variant: 'default', href: '/pipeline' },
      secondaryActions: []
    };
  }

  if (isDemo(user)) {
    return {
      title,
      hint: 'This demo account is read-only. Explore Discover or open Pipeline to see how MusicHoarder works.',
      action: {
        label: 'Browse Discover',
        icon: Compass,
        variant: 'default',
        href: '/discover'
      },
      secondaryActions: [
        {
          label: 'Open Pipeline',
          icon: Workflow,
          href: '/pipeline'
        }
      ]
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

    if (!offersMusicSources()) {
      return {
        title,
        hint: 'Scan your source folders to build your library.',
        action,
        secondaryActions: []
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
    return {
      title,
      hint: 'Nothing is in your library yet. Browse Discover or paste a link to request your first tracks.',
      action: {
        label: 'Browse Discover',
        icon: Compass,
        variant: 'default',
        href: '/discover'
      },
      secondaryActions: handlers.onAddFromLink
        ? [
            {
              label: 'Add from link',
              icon: Link2,
              onclick: handlers.onAddFromLink
            }
          ]
        : []
    };
  }

  if (!offersChats()) {
    return {
      title,
      hint: 'The library owner has not shared any tracks with you yet. Songs they share with you show up here.',
      action: { label: 'Open Settings', icon: Settings, variant: 'default', href: '/settings' },
      secondaryActions: []
    };
  }

  return {
    title,
    hint: 'The library owner has not shared any tracks with you yet. Open Chats to see shared links or ask for music.',
    action: {
      label: 'Open Chats',
      icon: MessageCircle,
      variant: 'default',
      href: '/chats'
    },
    secondaryActions: []
  };
}
