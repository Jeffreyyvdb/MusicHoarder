// Per-icon deep imports rather than the `@lucide/svelte` barrel the components use. The barrel
// re-exports ~1600 .svelte files, and nav.test.ts imports this module — pulling all of them
// through the Svelte compiler took the unit suite from 0.7s to 19s. These paths cost
// nothing. The type import is erased, so it can stay on the barrel.
import type { ReadonlyURL } from '$app/state';
import type { LucideIcon } from '@lucide/svelte';
import AudioLines from '@lucide/svelte/icons/audio-lines';
import ChartColumnBig from '@lucide/svelte/icons/chart-column-big';
import Compass from '@lucide/svelte/icons/compass';
import Copy from '@lucide/svelte/icons/copy';
import Disc from '@lucide/svelte/icons/disc';
import Disc3 from '@lucide/svelte/icons/disc-3';
import FileMusic from '@lucide/svelte/icons/file-music';
import Flag from '@lucide/svelte/icons/flag';
import Folder from '@lucide/svelte/icons/folder';
import FolderTree from '@lucide/svelte/icons/folder-tree';
import Gauge from '@lucide/svelte/icons/gauge';
import Gift from '@lucide/svelte/icons/gift';
import Heart from '@lucide/svelte/icons/heart';
import History from '@lucide/svelte/icons/history';
import House from '@lucide/svelte/icons/house';
import LayoutGrid from '@lucide/svelte/icons/layout-grid';
import Library from '@lucide/svelte/icons/library';
import Link2 from '@lucide/svelte/icons/link-2';
import ListMusic from '@lucide/svelte/icons/list-music';
import ListVideo from '@lucide/svelte/icons/list-video';
import MessageCircle from '@lucide/svelte/icons/message-circle';
import Music2 from '@lucide/svelte/icons/music-2';
import Search from '@lucide/svelte/icons/search';
import Settings from '@lucide/svelte/icons/settings';
import Sparkles from '@lucide/svelte/icons/sparkles';
import Tags from '@lucide/svelte/icons/tags';
import Trash2 from '@lucide/svelte/icons/trash-2';
import UserCheck from '@lucide/svelte/icons/user-check';
import Users from '@lucide/svelte/icons/users';
import UsersRound from '@lucide/svelte/icons/users-round';
import VolumeX from '@lucide/svelte/icons/volume-x';
import Workflow from '@lucide/svelte/icons/workflow';
import { APP_HOME } from '#lib/app-home.ts';
import { canRequestMusic, canStreamCatalog, isAdmin, isDemo } from '#lib/auth/capabilities.ts';
import { offersChats, offersMusicSources } from '#lib/native/ios-limits.ts';
import type { SessionUser } from '#lib/auth/session-types.ts';
import { SHARED_WITH_ME_PATH } from '#lib/shared-with-me.ts';
import { isInboxHub, param, strip, surfaceFor, under } from './nav-surface.ts';

export { isInboxHub, surfaceFor };

/**
 * THE nav source of truth.
 *
 * Every nav surface — the desktop sidebar, the compact tab bar (tabsFor/tabFor), the hubs, each
 * page's back target (backFor), the browser-tab title and the command palette — derives from this
 * file. Before it there were six independent copies of this knowledge, each with a comment
 * asking the others to stay in step, and they had drifted: /album-quality was missing from
 * the sidebar and the mobile matcher, /wishlist and /playlists were missing from the strip
 * map, /playlists had no browser-tab title, /stats and /history had no mobile representation,
 * and /track/[id] belonged to no section at all. Adding a route in one place and forgetting
 * the other five is the failure mode this module exists to make impossible.
 *
 * Five groups, in sidebar order:
 *   Listen — the results. What the pipeline produced, for playing.
 *   Chats  — talking to the other people on this instance, and what they sent you.
 *   Inbox  — the pile that needs a human decision.
 *   Add    — the doors music comes in through.
 *   Manage — the machinery, plus the numbers it produces and the knobs it takes.
 */

/** The path part of an href, so '/inbox?tab=review' yields '/inbox'. */
function pathOf(href: string): string {
  return strip(href.split('?')[0]);
}

const CATALOG_PATH = '/catalog';

/** Exact path only — used where a child route must NOT inherit the match. */
function exact(base: string): (url: ReadonlyURL) => boolean {
  return (url) => strip(url.pathname) === base;
}

/** The ?tab= values InboxV2 accepts. Anything else falls back to Tag review, as it does. */
const INBOX_TABS: readonly string[] = ['review', 'dupes', 'artists', 'albums', 'ai'];

/** An Inbox queue, selected by ?tab=. Mirrors InboxV2's own fallback exactly. */
function inboxTab(tab: string): (url: ReadonlyURL) => boolean {
  return (url) => {
    if (!under('/inbox')(url)) return false;
    const raw = url.searchParams.get('tab');
    return (raw && INBOX_TABS.includes(raw) ? raw : 'review') === tab;
  };
}

/**
 * The Favourites view: My tracks narrowed to the heart chip alone. It has a sidebar item of its
 * own, so the sidebar can say what a phone's Overview rows say, that Favourites is a part of My
 * tracks. Any other chip mix is still My tracks. The raw `f` value is compared on purpose, and the
 * Tracks page's title reads this same function, so the two cannot disagree over an odd URL.
 */
export function isFavouritesView(url: ReadonlyURL): boolean {
  return (
    strip(url.pathname) === '/tracks' &&
    url.searchParams.get('f') === 'mh-liked' &&
    !isSharedTracksView(url)
  );
}

/** The Library Folders view: `/library?filter=folders` (optionally with `&folder=...`). */
export function isFoldersView(url: ReadonlyURL): boolean {
  return under('/library')(url) && url.searchParams.get('filter') === 'folders';
}

/** Everything one person shares with you: `/tracks?from=<their account id>`, whatever its chips. */
function isSharedTracksView(url: ReadonlyURL): boolean {
  return strip(url.pathname) === '/tracks' && param(url, 'from') !== null;
}

/**
 * An artist view: `/library?artist=` with no album. It shares Albums' path but is the Artists
 * list's drill-in, so it lights Artists (an album opened from it, `&album=`, is Albums' again).
 */
function isArtistView(url: ReadonlyURL): boolean {
  return (
    strip(url.pathname) === '/library' &&
    param(url, 'artist') !== null &&
    param(url, 'album') === null &&
    url.searchParams.get('view') !== 'source'
  );
}

/**
 * Your Library itself, the Library tab's root: `/library` with no album, artist, year filter or
 * source view. Those render other views (LibraryV2's `isUnifiedLibraryRoot`), so they are pushed
 * pages, not the root. The year rule mirrors parseBrowseFilter, which nav cannot import without
 * pulling in the API client.
 */
export function isLibraryRoot(url: ReadonlyURL): boolean {
  if (strip(url.pathname) !== '/library') return false;
  if (param(url, 'album') || param(url, 'artist') || param(url, 'genre')) return false;
  if (url.searchParams.get('view') === 'source') return false;
  const format = url.searchParams.get('format')?.trim().toLowerCase();
  if (format === 'lossless' || format === 'lossy') return false;
  const decade = url.searchParams.get('decade')?.trim().toLowerCase();
  if (decade) {
    if (decade === 'unknown') return false;
    const numeric = decade.endsWith('s') ? decade.slice(0, -1) : decade;
    const parsedDecade = Number.parseInt(numeric, 10);
    if (Number.isFinite(parsedDecade) && parsedDecade > 0) return false;
  }
  const year = url.searchParams.get('year')?.trim().toLowerCase();
  return !year || (year !== 'unknown' && !Number.isFinite(Number.parseInt(year, 10)));
}

export type NavGroupId = 'listen' | 'chats' | 'inbox' | 'add' | 'manage';

/** Explicit section placement for every Manage item on the Manage hub (`/manage`). */
export type ManageHubSection = 'pipeline' | 'library' | 'activity' | 'sharing' | 'settings';

export type NavItem = {
  /** Unique across ALL groups — the sidebar, strip and tests key off it. */
  id: string;
  label: string;
  href: string;
  icon: LucideIcon;
  /** Show a live pulse dot while a pipeline job is running. */
  live?: boolean;
  /** Extra lowercase search terms for the command palette. */
  keywords?: string;
  /** Manage hub section this item belongs to (required on every Manage item). */
  hubSection?: ManageHubSection;
  /** Defaults to `under(pathOf(href))`. Override for exact/query-param matching. */
  match?: (url: ReadonlyURL) => boolean;
};

export type NavGroup = {
  id: NavGroupId;
  label: string;
  /** The group's page on a phone: its bottom tab opens on it and pops back to it. */
  hub: string;
  /**
   * Extra routes the group owns beyond its items' own paths — e.g. /track/[id] under Listen.
   * A group already claims every path one of its items lives on, so this is only for routes
   * that have no tab of their own.
   */
  match?: (url: ReadonlyURL) => boolean;
  items: NavItem[];
};

export const NAV_GROUPS: NavGroup[] = [
  {
    id: 'listen',
    label: 'Listen',
    hub: APP_HOME,
    // A track page belongs to Listen without being one of its items: the sidebar lights the group
    // header, and on a phone the tab bar keeps whichever tab pushed the track page (tabFor).
    // So does the Downloads page, opened from Your Library in the apps that keep music.
    match: (url) => under('/track')(url) || under(CATALOG_PATH)(url) || under('/downloads')(url),
    items: [
      {
        id: 'overview',
        label: 'Overview',
        href: '/overview',
        icon: LayoutGrid,
        keywords: 'home dashboard summary recently added'
      },
      {
        // The library and, for everyone but the demo, the catalog, in one list.
        id: 'search',
        label: 'Search',
        href: '/search',
        icon: Search,
        keywords: 'find songs albums artists playlists catalog'
      },
      {
        id: 'albums',
        label: 'Albums',
        href: '/library',
        icon: Disc3,
        keywords: 'library home releases',
        // The source view lives at the same path but is deliberately NOT "Albums" — it lists
        // what's on the source share, not what the builder produced. Nor is an artist or folders view.
        match: (url) =>
          under('/library')(url) &&
          url.searchParams.get('view') !== 'source' &&
          !isArtistView(url) &&
          !isFoldersView(url)
      },
      {
        id: 'library-folders',
        label: 'Folders',
        href: '/library?filter=folders',
        icon: Folder,
        keywords: 'folders directories directory tree browse files mixtapes archives',
        match: isFoldersView
      },
      {
        id: 'artists',
        label: 'Artists',
        href: '/artists',
        icon: Users,
        keywords: 'performers',
        match: (url) => under('/artists')(url) || isArtistView(url)
      },
      {
        // One list, sliced by chips. It replaced three near-identical routes — /my-music (which
        // showed the same rows as this one on any library without album fill), /liked, and this —
        // because a chip row does the same job in a quarter of the sidebar and, unlike routes,
        // chips combine. The keywords carry the retired names so the palette still finds them.
        id: 'tracks',
        label: 'My tracks',
        href: '/tracks',
        icon: ListMusic,
        keywords: 'tracks songs liked my music mine local files spotify video lyrics unreleased',
        match: (url) => under('/tracks')(url) && !isFavouritesView(url) && !isSharedTracksView(url)
      },
      {
        // My tracks' heart chip, named in the sidebar because a desktop otherwise met Favourites
        // only as the Overview's "Favourite tracks" shelf and could not tell it from My tracks.
        id: 'favourites',
        label: 'Favourites',
        href: '/tracks?f=mh-liked',
        icon: Heart,
        keywords: 'favourites favorites hearts hearted loved liked',
        match: isFavouritesView
      },
      {
        id: 'shared',
        label: 'Shared with me',
        href: SHARED_WITH_ME_PATH,
        icon: UsersRound,
        keywords: 'shared sharing people friends library from',
        match: (url) => under(SHARED_WITH_ME_PATH)(url) || isSharedTracksView(url)
      },
      {
        // Playlists made here, and one per Spotify / Deezer / YouTube playlist collected under Add —
        // which you can add songs to here as well. A playlist's own page is /playlists/[id].
        id: 'playlists',
        label: 'Playlists',
        href: '/playlists',
        icon: ListVideo,
        keywords: 'playlist playlists mix mixtape queue spotify youtube deezer'
      },
      {
        // The account's own play history as stats: totals, tops, a listening clock, streaks and the
        // recent streams. Not the Manage → Stats page, which is about the library.
        id: 'listening',
        label: 'Listening',
        href: '/listening',
        icon: AudioLines,
        keywords:
          'stats statistics streams listening history top tracks artists wrapped stats.fm clock'
      }
    ]
  },
  {
    // Everyone's, not administration: Chats sits on the tab bar with Home, Library and Discover.
    id: 'chats',
    label: 'Chats',
    hub: '/chats',
    items: [
      {
        id: 'messages',
        label: 'Messages',
        href: '/chats',
        icon: MessageCircle,
        keywords: 'chat chats messages message dm send share friends people conversation talk'
      }
    ]
  },
  {
    id: 'inbox',
    label: 'Inbox',
    // A bare /inbox is the hub list of queues; each queue carries ?tab=. isInboxHub() tells the
    // two apart.
    hub: '/inbox',
    items: [
      {
        id: 'review',
        label: 'Tag review',
        href: '/inbox?tab=review',
        icon: Tags,
        keywords: 'needs review approve reject match',
        match: inboxTab('review')
      },
      {
        id: 'dupes',
        label: 'Duplicate tracks',
        href: '/inbox?tab=dupes',
        icon: Copy,
        keywords: 'dupes copies',
        match: inboxTab('dupes')
      },
      {
        // "Artist names", not "Artists": on a phone this row sits one tab away from Listen's
        // Artists, and the queue merges spellings of a name rather than listing performers.
        id: 'dupe-artists',
        label: 'Artist names',
        href: '/inbox?tab=artists',
        icon: Users,
        keywords: 'artist merge duplicate artists',
        match: inboxTab('artists')
      },
      {
        id: 'dupe-albums',
        label: 'Album names',
        href: '/inbox?tab=albums',
        icon: Disc3,
        keywords: 'album merge duplicate albums',
        match: inboxTab('albums')
      },
      {
        id: 'aiflag',
        label: 'AI flagged',
        href: '/inbox?tab=ai',
        icon: Sparkles,
        keywords: 'ai flagged suspicious llm',
        match: inboxTab('ai')
      }
    ]
  },
  {
    id: 'add',
    label: 'Add',
    hub: '/add',
    // The hub is a route of its own that no item represents, so it must be claimed here. Exact,
    // like the conveyor: nothing below /add should inherit the hub.
    match: exact('/add'),
    items: [
      {
        id: 'discover',
        label: 'Discover',
        href: '/discover',
        icon: Compass,
        keywords: 'recommendations new releases radar find'
      },
      {
        id: 'spotify',
        label: 'Spotify',
        href: '/spotify',
        icon: Music2,
        keywords: 'playlists liked connect'
      },
      {
        // Artists whose new releases are watched for (and downloaded). Following itself happens on an
        // artist's page; this is where the follows are listed, searched for and managed.
        id: 'following',
        label: 'Following',
        href: '/following',
        icon: UserCheck,
        keywords: 'follow artists new releases monitor discography radar subscribe'
      },
      {
        id: 'wishlist',
        label: 'Wishlist',
        href: '/wishlist',
        icon: Gift,
        keywords: 'wanted missing acquire soulseek'
      }
    ]
  },
  {
    id: 'manage',
    label: 'Manage',
    hub: '/manage',
    match: exact('/manage'),
    items: [
      {
        id: 'pipeline',
        label: 'Pipeline',
        href: '/pipeline',
        icon: Workflow,
        live: true,
        hubSection: 'pipeline',
        keywords: 'conveyor runs jobs ingest scan enrich build',
        // Exact, so a future /pipeline/<something> can't silently inherit the conveyor tab.
        match: exact('/pipeline')
      },
      {
        id: 'folders',
        label: 'By folder',
        href: '/directories',
        icon: FolderTree,
        hubSection: 'library',
        keywords: 'directories folders tree match'
      },
      {
        // Stored files no library uses any more, kept until the admin deletes them.
        id: 'unused-files',
        label: 'Unused files',
        href: '/unused-files',
        icon: Trash2,
        hubSection: 'library',
        keywords: 'unused files delete disk space storage cleanup orphan removed songs videos'
      },
      {
        id: 'quality',
        label: 'AI quality',
        href: '/quality',
        icon: Gauge,
        hubSection: 'library',
        keywords: 'grade bitrate score'
      },
      {
        id: 'album-quality',
        label: 'Album matches',
        href: '/album-quality',
        icon: Disc,
        hubSection: 'library',
        keywords: 'album quality matches reconcile tracklist'
      },
      {
        // Built songs that are a label's clean edit (or have muted words) although the explicit
        // original exists, found by comparing each file with the editions' free previews.
        id: 'clean-edits',
        label: 'Clean edits',
        href: '/clean-edits',
        icon: VolumeX,
        hubSection: 'library',
        keywords: 'clean explicit censored muted radio edit swear words version original'
      },
      {
        id: 'stats',
        label: 'Stats',
        href: '/stats',
        icon: ChartColumnBig,
        hubSection: 'activity',
        keywords: 'statistics numbers hoard totals storage'
      },
      {
        id: 'history',
        label: 'History',
        href: '/history',
        icon: History,
        hubSection: 'activity',
        keywords: 'changes feed log activity written'
      },
      {
        // The public links made with "Share link…": how often each was opened and played, and
        // where they are revoked.
        id: 'shares',
        label: 'Share links',
        href: '/shares',
        icon: Link2,
        hubSection: 'sharing',
        keywords:
          'share links public shared url clicks opens views visitors analytics revoke tiktok'
      },
      {
        // Not the Playlists you play (Listen's) — it mirrors Spotify collections as .m3u8 files
        // for Navidrome / Plex / Jellyfin, whether or not they were collected.
        id: 'playlist-sync',
        label: 'Playlist sync',
        href: '/playlist-sync',
        icon: FileMusic,
        hubSection: 'sharing',
        keywords: 'playlists m3u8 export mirror navidrome plex jellyfin'
      },
      {
        // Downloads reported as wrong from a track's ⋯ menu, kept to learn which sources fail.
        id: 'reports',
        label: 'Reported downloads',
        href: '/reports',
        icon: Flag,
        hubSection: 'activity',
        keywords: 'report wrong download bad song removed deleted mistake feedback'
      },
      {
        id: 'settings',
        label: 'Settings',
        href: '/settings',
        icon: Settings,
        hubSection: 'settings',
        keywords: 'config preferences account providers',
        // Admin diagnostic tools live under Settings -> Diagnostics while keeping their own URLs.
        match: (url) => under('/settings')(url) || under('/performance')(url)
      }
    ]
  }
];

/**
 * The groups an account may see. A member reuses the admin's Listen routes and components
 * unchanged — the data layer no longer branches, because the ordinary endpoints already scope
 * to their own rows and what was shared with them — and reviews the uncertain matches of their own
 * songs. The rest of the Inbox, Add and Manage are administration, not listening.
 *
 * One filter here narrows the sidebar, the tab bar, the hubs and the command palette together, and {@link allowedPathPrefixesFor} derives the route guard from the
 * same data, so the two can no longer disagree.
 */
export function navGroupsFor(user: NavAudience): NavGroup[] {
  return withoutHidden(accountGroupsFor(user), platformHiddenItems());
}

function accountGroupsFor(user: NavAudience): NavGroup[] {
  // The demo shows what an invited member who may request music gets, read-only:
  // DemoReadOnlyMiddleware refuses its writes.
  if (isAdmin(user)) return NAV_GROUPS;
  if (isDemo(user)) return DEMO_GROUPS;
  if (canRequestMusic(user)) return REQUESTER_GROUPS;
  return MEMBER_GROUPS;
}

/**
 * The pages a requesting member has and the demo account does not, by nav item id:
 * - `messages`: chats are disabled in the shared public demo.
 * - `following`: reads a third-party catalog for the instance, and following queues downloads.
 */
export const DEMO_HIDDEN_ITEMS: ReadonlySet<string> = new Set(['messages', 'following']);

/** The groups without the hidden items; a group left with none goes too. */
function withoutHidden(groups: NavGroup[], hidden: ReadonlySet<string>): NavGroup[] {
  if (hidden.size === 0) return groups;
  return groups
    .map((g) => ({ ...g, items: g.items.filter((item) => !hidden.has(item.id)) }))
    .filter((g) => g.items.length > 0);
}

/**
 * Pages about getting music from other services, by nav item id: every Add page, the Spotify mirror
 * and the log of downloads that went wrong. The iOS app has none of them, for any account
 * (`#lib/native/ios-limits`).
 */
export const MUSIC_SOURCE_ITEMS: ReadonlySet<string> = new Set([
  'discover',
  'spotify',
  'following',
  'wishlist',
  'playlist-sync',
  'reports'
]);

/** The same for the pages no nav item names: the Add hub and the catalog. */
const MUSIC_SOURCE_PATHS: readonly string[] = ['/add', CATALOG_PATH];

/** The nav items this platform leaves out for every account. */
function platformHiddenItems(): ReadonlySet<string> {
  return new Set([
    ...(offersMusicSources() ? [] : MUSIC_SOURCE_ITEMS),
    ...(offersChats() ? [] : ['messages'])
  ]);
}

/**
 * Add pages a member who may request music does not see, by nav item id:
 * - `spotify`: reads the library owner's connected Spotify account.
 */
export const REQUESTER_HIDDEN_ITEMS: ReadonlySet<string> = new Set(['spotify']);

/**
 * What every member has: Listen, Chats and the one Inbox queue about their own songs. The other queues
 * read or change the files. A constant, so it is referentially stable.
 */
const MEMBER_GROUPS: NavGroup[] = NAV_GROUPS.filter((g) =>
  ['listen', 'chats', 'inbox'].includes(g.id)
).map((g) =>
  g.id === 'inbox' ? { ...g, items: g.items.filter((item) => item.id === 'review') } : g
);

/** A member holding DownloadMusic: the same, and a trimmed Add. */
const REQUESTER_GROUPS: NavGroup[] = [
  ...MEMBER_GROUPS,
  ...NAV_GROUPS.filter((g) => g.id === 'add').map((g) => ({
    ...g,
    items: g.items.filter((item) => !REQUESTER_HIDDEN_ITEMS.has(item.id))
  }))
];

const DEMO_GROUPS: NavGroup[] = withoutHidden(REQUESTER_GROUPS, DEMO_HIDDEN_ITEMS);

/** Whoever the nav is being built for. Structural, so tests can pass a bare object. */
export type NavAudience = Pick<SessionUser, 'role' | 'isAdmin' | 'capabilities'> | null | undefined;

/**
 * Every path prefix an account may open, derived from the groups it can see.
 *
 * This is what the `(app)` server guard enforces. Deriving it rather than hand-keeping a second
 * list is the point: the two used to be maintained separately and had already drifted — the guard
 * listed '/tracks' but not '/track', so a member who opened a song in Now Playing and clicked
 * through to its track page was silently bounced to the overview.
 */
export function allowedPathPrefixesFor(user: NavAudience): string[] {
  if (isAdmin(user)) return ['/'];

  const fromNav = navGroupsFor(user).flatMap((g) => [
    pathOf(g.hub),
    ...g.items.map((item) => pathOf(item.href))
  ]);
  return [
    ...new Set([
      ...fromNav,
      // Listen routes that are reachable from the UI but are not themselves nav items: a track
      // page (opened from Now Playing) and /liked, the redirect that old links use. Both must
      // stay listed by hand — deriving from nav items alone silently drops them.
      '/track',
      '/liked',
      // The music on this phone, opened from Your Library in the app.
      '/downloads',
      // Albums and artists the library does not have, opened from Search.
      ...(canStreamCatalog(user) ? [CATALOG_PATH] : []),
      // Everyone manages their own account: passkeys, signing out.
      '/settings'
    ])
  ];
}

/**
 * Paths the route guard refuses on top of {@link allowedPathPrefixesFor}: the paths of nav items
 * this account's nav leaves out. A path stays open when a visible item lives there too (the
 * Inbox's queues share `/inbox` and are told apart by `?tab=`, so a hidden queue is handled by
 * the Inbox itself) or when the allowlist names it outright (a member's own `/settings`).
 * Everything the iOS app leaves out is refused the same way.
 */
export function hiddenPathPrefixesFor(user: NavAudience): string[] {
  return [
    ...new Set([...hiddenNavPathsFor(user), ...(offersMusicSources() ? [] : MUSIC_SOURCE_PATHS)])
  ];
}

function hiddenNavPathsFor(user: NavAudience): string[] {
  const visible = new Set(navGroupsFor(user).flatMap((g) => g.items.map((i) => i.id)));
  const items = NAV_GROUPS.flatMap((g) => g.items);
  const open = new Set([
    ...items.filter((i) => visible.has(i.id)).map((i) => pathOf(i.href)),
    ...allowedPathPrefixesFor(user)
  ]);
  return [
    ...new Set(
      items
        .filter((i) => !visible.has(i.id))
        .map((i) => pathOf(i.href))
        .filter((p) => !open.has(p))
    )
  ];
}

/** The route guard: may this account open `pathname`? */
export function isPathAllowedFor(pathname: string, user: NavAudience): boolean {
  if (!isPathAllowed(pathname, allowedPathPrefixesFor(user))) return false;
  const hidden = hiddenPathPrefixesFor(user);
  return !hidden.some((p) => pathname === p || pathname.startsWith(`${p}/`));
}

/** True when `pathname` is covered by one of `prefixes` (exact match or a child segment). */
export function isPathAllowed(pathname: string, prefixes: string[]): boolean {
  return prefixes.some((p) => p === '/' || pathname === p || pathname.startsWith(`${p}/`));
}

/** Where a URL sits in the nav. `item` is null when only a group-level fallback matched. */
export type NavMatch = { group: NavGroup; item: NavItem | null };

function matcherFor(item: NavItem): (url: ReadonlyURL) => boolean {
  return item.match ?? under(pathOf(item.href));
}

/**
 * A group owns every path its items live on — ignoring the query string — plus whatever its
 * own `match` adds. The query is dropped on purpose: '/library?view=source' is still a Listen
 * route even though no tab represents it, and the sidebar and mobile bar should stay lit there.
 */
function groupOwns(group: NavGroup, url: ReadonlyURL): boolean {
  if (group.match?.(url)) return true;
  return group.items.some((item) => under(pathOf(item.href))(url));
}

/**
 * Resolve a URL to its group, and to an item when one claims it.
 *
 * Items are checked across every group first, then group ownership — so '/inbox?tab=artists'
 * binds to the Inbox queue rather than being swept up by a broader match. A null `item` means
 * the route belongs to the group but has no tab of its own: a track page, or the library's
 * source view. Returns null entirely for routes outside the app shell (/login, /share/…).
 */
export function resolveNav(url: ReadonlyURL): NavMatch | null {
  for (const group of NAV_GROUPS) {
    for (const item of group.items) {
      if (matcherFor(item)(url)) return { group, item };
    }
  }
  for (const group of NAV_GROUPS) {
    if (groupOwns(group, url)) return { group, item: null };
  }
  return null;
}

/**
 * One tab of the compact tab bar.
 *
 * Current tabs:
 * - Admin / Requester: Home (/overview), Library (/library), Discover (/discover), Chats (/chats)
 * - Demo: Home (/overview), Library (/library), Discover (/discover) (Chats hidden)
 * - Listener-only Member: Home (/overview), Library (/library), Chats (/chats)
 *
 * Administration routes (Inbox, Pipeline, Add, Manage) move to the mobile Account drawer and the
 * desktop sidebar's collapsed Server & Pipeline footer rather than occupying bottom tabs.
 */
export type NavTab = {
  id: string;
  label: string;
  icon: LucideIcon;
  /** Where the tab starts, and where re-tapping it pops back to. */
  root: string;
  /** Which count badges this tab: unread chats (the chat store). */
  badge?: 'chats';
};

const HOME_TAB: NavTab = {
  id: 'home',
  label: 'Home',
  icon: House,
  root: APP_HOME
};

const LIBRARY_TAB: NavTab = {
  id: 'library',
  label: 'Library',
  icon: Library,
  root: '/library'
};

const DISCOVER_TAB: NavTab = {
  id: 'discover',
  label: 'Discover',
  icon: Compass,
  root: '/discover'
};

const CHATS_TAB: NavTab = {
  id: 'chats',
  label: 'Chats',
  icon: MessageCircle,
  root: '/chats',
  badge: 'chats'
};

const ALL_TABS: readonly NavTab[] = [HOME_TAB, LIBRARY_TAB, DISCOVER_TAB, CHATS_TAB];

/** Admin & requester tab bar: Home · Library · Discover · Chats. */
const FULL_TABS: NavTab[] = [HOME_TAB, LIBRARY_TAB, DISCOVER_TAB, CHATS_TAB];

/** Demo tab bar: Home · Library · Discover (Chats hidden per DEMO_HIDDEN_ITEMS). */
const DEMO_TABS: NavTab[] = [HOME_TAB, LIBRARY_TAB, DISCOVER_TAB];

/** Listener-only member tab bar: Home · Library · Chats (no Discover/Add permission). */
const LISTENER_TABS: NavTab[] = [HOME_TAB, LIBRARY_TAB, CHATS_TAB];

function listenItem(id: string): NavItem {
  const item = NAV_GROUPS.flatMap((g) => g.items).find((i) => i.id === id);
  if (!item) throw new Error(`nav: no Listen item '${id}'`);
  return item;
}

/**
 * The tabs the compact tab bar shows: Home, Library, Discover and Chats, with no admin tabs.
 * Discover is an Add page, so the iOS app's bar goes without it.
 */
export function tabsFor(user: NavAudience): NavTab[] {
  const tabs = accountTabsFor(user);
  if (offersMusicSources() && offersChats()) return tabs;
  return tabs.filter(
    (t) => (t !== DISCOVER_TAB || offersMusicSources()) && (t !== CHATS_TAB || offersChats())
  );
}

function accountTabsFor(user: NavAudience): NavTab[] {
  if (isAdmin(user)) return FULL_TABS;
  if (isDemo(user)) return DEMO_TABS;
  return canRequestMusic(user) ? FULL_TABS : LISTENER_TABS;
}

/** A tab by id, whatever the audience. */
export function findTab(id: string): NavTab | null {
  return ALL_TABS.find((t) => t.id === id) ?? null;
}

/** The tab whose root this URL is, or null when the URL is somewhere inside a tab. */
function rootTabOf(url: ReadonlyURL, user: NavAudience): NavTab | null {
  const path = strip(url.pathname);
  const tabs = tabsFor(user);

  if (path === HOME_TAB.root) return HOME_TAB;

  if (path === LIBRARY_TAB.root) return isLibraryRoot(url) ? LIBRARY_TAB : null;

  // /discover is the Discover tab root except when viewing a pushed playlist detail (?playlist=).
  if (path === DISCOVER_TAB.root && !param(url, 'playlist')) {
    return tabs.includes(DISCOVER_TAB) ? DISCOVER_TAB : null;
  }

  if (path === CHATS_TAB.root) {
    return tabs.includes(CHATS_TAB) ? CHATS_TAB : null;
  }

  return null;
}

/**
 * True when the URL is the root of a tab: the page a tab opens on, which has no back button.
 */
export function isTabRoot(url: ReadonlyURL, user: NavAudience): boolean {
  return rootTabOf(url, user) !== null;
}

/**
 * Which tab a URL belongs to.
 *
 * 1. A tab root always belongs to its own tab.
 * 2. Conversations and the share-sheet always belong to Chats (when the audience has Chats).
 * 3. Any other pushed page stays on whichever tab is currently active (so opening an album from
 *    Home, Local Files from Library, or Review Inbox from Home's Avatar drawer stays on that tab
 *    and Back returns cleanly).
 * 4. With no active tab (a deep link or reload), falls back to the URL's natural home tab:
 *    - Add routes → Discover (when available), else Home
 *    - Library collections & track pages (/library?..., /artists, /tracks, /playlists, /track,
 *      /catalog) → Library
 *    - Search, listening & server/admin routes (/search, /listening, /inbox, /manage, /pipeline,
 *      /settings for an admin) → Home
 *    - Unowned routes outside the audience's nav groups (e.g. a member deep-linking /settings
 *      with no active tab) → null.
 */
export function tabFor(
  url: ReadonlyURL,
  user: NavAudience,
  activeTabId?: string | null
): NavTab | null {
  const root = rootTabOf(url, user);
  if (root) return root;

  const match = resolveNav(url);
  if (!match) return null;

  const tabs = tabsFor(user);
  const active = activeTabId ? tabs.find((t) => t.id === activeTabId) : undefined;

  // Conversations & share-sheet belong to Chats wherever opened from.
  if (match.group.id === 'chats') {
    return tabs.includes(CHATS_TAB) ? CHATS_TAB : null;
  }

  // A route outside this account's visible nav groups (e.g. a member's /settings) stays unowned:
  // no tab stack records it, and the tab that pushed it stays lit.
  const inVisibleGroup = navGroupsFor(user).some((g) => g.id === match.group.id);
  if (!inVisibleGroup) return null;

  // Stay on the tab that pushed this view.
  if (active) return active;

  // Deep-link fallback by destination kind.
  if (match.group.id === 'add') {
    return tabs.includes(DISCOVER_TAB) ? DISCOVER_TAB : HOME_TAB;
  }
  if (match.group.id === 'listen') {
    const path = strip(url.pathname);
    if (['/listening', '/overview', '/search'].includes(path)) return HOME_TAB;
    return LIBRARY_TAB;
  }

  // Inbox & Manage routes (opened via deep link or Account drawer) anchor under Home.
  return HOME_TAB;
}

/** Where a back button goes and what it is called (the label is spoken, not shown, on a phone). */
export type NavBack = { label: string; href: string };

/**
 * The hierarchical parent of a page: where Back goes when there is no history to go back through
 * — a deep link, a reload, a page reached from another tab. tab-memory prefers the page you
 * actually came from and falls back to this.
 *
 * Null on a tab root (nothing above it) and outside the shell.
 */
export function backFor(url: ReadonlyURL, user: NavAudience): NavBack | null {
  if (rootTabOf(url, user)) return null;
  const match = resolveNav(url);
  if (!match) return null;

  const path = strip(url.pathname);
  const to = (item: NavItem): NavBack => ({ label: item.label, href: item.href });
  const homeBack: NavBack = { label: HOME_TAB.label, href: HOME_TAB.root };
  const libraryBack: NavBack = { label: LIBRARY_TAB.label, href: LIBRARY_TAB.root };

  // Library drill-ins: an album opened from an artist view goes back to that artist; an album or
  // source view goes back to Library; an artist view goes back to Artists (which goes to Library).
  if (path === '/library') {
    const artist = param(url, 'artist');
    if (param(url, 'album') && artist) {
      return { label: artist, href: `/library?artist=${encodeURIComponent(artist)}` };
    }
    if (param(url, 'album')) return libraryBack;
    if (artist) return to(listenItem('artists'));
    return libraryBack;
  }
  if (under('/track')(url)) return to(listenItem('tracks'));
  if (under(CATALOG_PATH)(url)) {
    return under(`${CATALOG_PATH}/artist`)(url) ? to(listenItem('artists')) : libraryBack;
  }
  // A conversation and the share-sheet page go back to Chats.
  if (match.group.id === 'chats') return { label: CHATS_TAB.label, href: CHATS_TAB.root };
  // A playlist detail goes back to Playlists; Playlists, Artists and Tracks go back to Library.
  if (path !== '/playlists' && under('/playlists')(url)) return to(listenItem('playlists'));
  if (isSharedTracksView(url)) return to(listenItem('shared'));
  if (['/playlists', '/artists', '/tracks', SHARED_WITH_ME_PATH, '/downloads'].includes(path))
    return libraryBack;
  if (path === '/listening' || path === '/search') return homeBack;

  // A pushed settings section goes back to the list of sections, for every account.
  if (path === '/settings' && param(url, 'tab') && match.item) return to(match.item);

  // A page of a group this account does not have (e.g. a member's /settings) hangs off Home.
  const group = navGroupsFor(user).find((g) => g.id === match.group.id);
  if (!group) return homeBack;

  // Pushed details go back to their list rather than straight to a hub/Home.
  if (
    match.group.id === 'inbox' &&
    match.item &&
    (url.searchParams.has('song') || url.searchParams.has('group'))
  ) {
    return to(match.item);
  }
  if (match.group.id === 'inbox') {
    // An account with one queue has no list of queues to go back to.
    return isInboxHub(url) || group.items.length === 1
      ? homeBack
      : { label: group.label, href: group.hub };
  }
  if (match.item && path === '/discover' && param(url, 'playlist')) return to(match.item);
  if (path === '/add' || path === '/manage') return homeBack;
  if (under('/pipeline/errors')(url)) {
    return { label: 'Pipeline', href: '/pipeline' };
  }
  if (under('/performance')(url)) {
    return { label: 'Diagnostics', href: '/settings?tab=diagnostics' };
  }
  if (match.item && path === '/shares' && param(url, 'link')) {
    const revoked = url.searchParams.get('view') === 'revoked';
    return { label: match.item.label, href: revoked ? '/shares?view=revoked' : match.item.href };
  }

  return { label: match.group.label, href: match.group.hub };
}
