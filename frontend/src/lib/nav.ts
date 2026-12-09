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
import Download from '@lucide/svelte/icons/download';
import FileMusic from '@lucide/svelte/icons/file-music';
import Flag from '@lucide/svelte/icons/flag';
import FolderTree from '@lucide/svelte/icons/folder-tree';
import Gauge from '@lucide/svelte/icons/gauge';
import Gift from '@lucide/svelte/icons/gift';
import Heart from '@lucide/svelte/icons/heart';
import History from '@lucide/svelte/icons/history';
import House from '@lucide/svelte/icons/house';
import Inbox from '@lucide/svelte/icons/inbox';
import Library from '@lucide/svelte/icons/library';
import Link2 from '@lucide/svelte/icons/link-2';
import ListMusic from '@lucide/svelte/icons/list-music';
import ListVideo from '@lucide/svelte/icons/list-video';
import MessageCircle from '@lucide/svelte/icons/message-circle';
import Music2 from '@lucide/svelte/icons/music-2';
import Settings from '@lucide/svelte/icons/settings';
import SlidersHorizontal from '@lucide/svelte/icons/sliders-horizontal';
import Sparkles from '@lucide/svelte/icons/sparkles';
import Tags from '@lucide/svelte/icons/tags';
import UserCheck from '@lucide/svelte/icons/user-check';
import Users from '@lucide/svelte/icons/users';
import VolumeX from '@lucide/svelte/icons/volume-x';
import Workflow from '@lucide/svelte/icons/workflow';
import { APP_HOME } from '#lib/app-home.ts';
import { canRequestMusic, isAdmin, isDemo } from '#lib/auth/capabilities.ts';
import type { SessionUser } from '#lib/auth/session-types.ts';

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

/** Drop a trailing slash so '/library/' matches '/library'. */
function strip(pathname: string): string {
  return pathname.length > 1 && pathname.endsWith('/') ? pathname.slice(0, -1) : pathname;
}

/** The path part of an href, so '/inbox?tab=review' yields '/inbox'. */
function pathOf(href: string): string {
  return strip(href.split('?')[0]);
}

/**
 * Exact path or any child of it. Slash-guarded on purpose: the previous matchers used raw
 * `startsWith`, under which '/tracks' would also claim a hypothetical '/tracksomething'.
 */
function under(base: string): (url: ReadonlyURL) => boolean {
  return (url) => {
    const path = strip(url.pathname);
    return path === base || path.startsWith(base + '/');
  };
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
  return strip(url.pathname) === '/tracks' && url.searchParams.get('f') === 'mh-liked';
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
  /** The group's landing route. Must be one of its own items' hrefs. */
  href: string;
  /**
   * The group's root on a phone: the page its bottom tab opens on and pops back to. Distinct from
   * `href` because a phone lands on a list of the group's pages (the iOS Settings / Music Library
   * pattern), where the desktop sidebar lands on the first page itself. Listen's hub IS a page —
   * the Overview already reads as the group's front door — so there the two coincide.
   */
  hub: string;
  icon: LucideIcon;
  live?: boolean;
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
    href: APP_HOME,
    hub: APP_HOME,
    icon: Library,
    // A track page belongs to Listen without being one of its items: the sidebar lights the group
    // header, and on a phone the tab bar keeps whichever tab pushed the track page (tabFor).
    match: (url) => under('/track')(url) || under(CATALOG_PATH)(url),
    items: [
      {
        id: 'overview',
        label: 'Home',
        href: '/overview',
        icon: House,
        keywords: 'home overview dashboard summary recently added recents'
      },
      {
        // Your Library: playlists, albums and artists in one list, with Liked Songs and Local Files
        // pinned on top. Its drill-ins (an album, an artist) share the path.
        id: 'albums',
        label: 'Library',
        href: '/library',
        icon: Library,
        keywords: 'your library albums releases collection playlists',
        // The source view lives at the same path but is deliberately NOT "Albums" — it lists
        // what's on the source share, not what the builder produced. Nor is an artist view.
        match: (url) =>
          under('/library')(url) && url.searchParams.get('view') !== 'source' && !isArtistView(url)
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
        match: (url) => under('/tracks')(url) && !isFavouritesView(url)
      },
      {
        // My tracks' heart chip, named in the sidebar because a desktop otherwise met Favourites
        // only as the Overview's "Favourite tracks" shelf and could not tell it from My tracks.
        // A phone gets the same pair as Overview rows, so it is not a member's tab.
        id: 'favourites',
        label: 'Favourites',
        href: '/tracks?f=mh-liked',
        icon: Heart,
        keywords: 'favourites favorites hearts hearted loved liked',
        match: isFavouritesView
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
    // Everyone's, not administration: a member gets it as a fifth tab beside Listen's four pages.
    id: 'chats',
    label: 'Chats',
    href: '/chats',
    hub: '/chats',
    icon: MessageCircle,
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
    href: '/inbox',
    // The same path as the Tag review queue: a bare /inbox is the hub list on a phone and the first
    // queue on a desktop. isInboxHub() is what tells the two apart.
    hub: '/inbox',
    icon: Inbox,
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
    href: '/discover',
    hub: '/add',
    // Deliberately not `Plus`: the top bar's Add-from-URL button already owns that glyph, and
    // two different targets sharing an icon in the same chrome is the confusion to avoid.
    icon: Download,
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
    href: '/pipeline',
    hub: '/manage',
    icon: SlidersHorizontal,
    live: true,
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
        match: (url) =>
          under('/settings')(url) || under('/grader-trial')(url) || under('/performance')(url)
      }
    ]
  }
];

/**
 * The groups an account may see. A member reuses the admin's Listen routes and components
 * unchanged — the data layer no longer branches, because the ordinary endpoints already scope
 * to what was shared with them — but none of the curation machinery: Inbox, Add, and Manage are
 * administration, not listening.
 *
 * One filter here narrows the sidebar, the tab bar, the hubs and the command palette together, and {@link allowedPathPrefixesFor} derives the route guard from the
 * same data, so the two can no longer disagree.
 */
export function navGroupsFor(user: NavAudience): NavGroup[] {
  // The demo keeps the full nav on purpose: it exists to show the whole product, pipeline
  // included, and it is already write-blocked server-side by DemoReadOnlyMiddleware. Narrowing it
  // to Listen would quietly turn the public demo into a music player. It loses only the pages in
  // DEMO_HIDDEN_ITEMS, whose data is not the demo's own. A member is narrowed to listening and
  // chatting.
  if (isAdmin(user)) return NAV_GROUPS;
  if (isDemo(user)) return DEMO_GROUPS;
  if (canRequestMusic(user)) return REQUESTER_GROUPS;
  return NAV_GROUPS.filter((g) => g.id === 'listen' || g.id === 'chats');
}

/**
 * The pages the demo account does not see, by nav item id. The demo reads every other page
 * through the ordinary per-user query filter, so it only ever sees its own seeded rows; each of
 * these instead reads something about the instance or is disabled in demo mode:
 * - `messages`: chats are disabled in the shared public demo.
 * - `playlist-sync`: lists the Spotify account the instance is connected to.
 * - `clean-edits`: runs against the instance's files and third-party catalogs, admin-only.
 * - `following`: reads a third-party catalog for the instance, and following queues downloads.
 *
 * Hiding an item here hides it from every nav surface, and the route guard
 * ({@link isPathAllowedFor}) follows for any path no visible item shares.
 */
export const DEMO_HIDDEN_ITEMS: ReadonlySet<string> = new Set([
  'messages',
  'following',
  'playlist-sync',
  'clean-edits'
]);

const DEMO_GROUPS: NavGroup[] = NAV_GROUPS.map((g) => ({
  ...g,
  items: g.items.filter((item) => !DEMO_HIDDEN_ITEMS.has(item.id))
})).filter((g) => g.items.length > 0);

/**
 * Add pages a member who may request music does not see, by nav item id:
 * - `spotify`: reads the library owner's connected Spotify account.
 */
export const REQUESTER_HIDDEN_ITEMS: ReadonlySet<string> = new Set(['spotify']);

/** A member holding DownloadMusic: Listen, Chats and a trimmed Add. A constant, so it is referentially stable. */
const REQUESTER_GROUPS: NavGroup[] = NAV_GROUPS.filter(
  (g) => g.id === 'listen' || g.id === 'chats' || g.id === 'add'
).map((g) =>
  g.id === 'add' ? { ...g, items: g.items.filter((i) => !REQUESTER_HIDDEN_ITEMS.has(i.id)) } : g
);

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
  // Admin and demo roam freely; the demo's few hidden pages are taken out by
  // hiddenPathPrefixesFor — see navGroupsFor.
  if (isAdmin(user) || isDemo(user)) return ['/'];

  const fromNav = navGroupsFor(user).flatMap((g) => [
    pathOf(g.hub),
    ...g.items.map((item) => pathOf(item.href))
  ]);
  return [
    ...new Set([
      ...fromNav,
      // Listen routes that are reachable from the UI but are not themselves nav items: a track
      // page (opened from Now Playing) and the liked-songs view (opened from the
      // library chips). Both must stay listed by hand — deriving from nav items alone silently
      // drops them, which is exactly the bug this function replaced.
      '/track',
      '/liked',
      // Everyone manages their own account: passkeys, signing out.
      '/settings'
    ])
  ];
}

/**
 * Paths the route guard refuses on top of {@link allowedPathPrefixesFor}: the paths of nav items
 * this account's nav leaves out. A path stays open when a visible item lives there too (the
 * Inbox's queues share `/inbox` and are told apart by `?tab=`, so a hidden queue is handled by
 * the Inbox itself) or when the allowlist names it outright (a member's own `/settings`). This is
 * what keeps the demo account, which otherwise roams everywhere, off the pages its nav hides.
 * The admin-only pages no nav item names are refused the same way.
 */
export function hiddenPathPrefixesFor(user: NavAudience): string[] {
  return [...new Set([...hiddenNavPathsFor(user), ...(isAdmin(user) ? [] : ADMIN_ONLY_PATHS)])];
}

const ADMIN_ONLY_PATHS: readonly string[] = [CATALOG_PATH, '/grader-trial', '/performance'];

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
 * True when a URL is the Inbox hub — the list of queues a phone shows at a bare /inbox — rather
 * than one of the queues.
 *
 * `?song=` counts as a queue even without `?tab=`: `/inbox?song=<id>` is a live deep link into
 * Tag review (the track timeline builds one), and treating it as the hub would drop the song.
 * Desktop semantics are unchanged — resolveNav still reads a bare /inbox as Tag review, because a
 * desktop has room to open on the first queue itself.
 */
export function isInboxHub(url: ReadonlyURL): boolean {
  return (
    strip(url.pathname) === '/inbox' &&
    !url.searchParams.has('tab') &&
    !url.searchParams.has('song')
  );
}

/**
 * One tab of the compact tab bar.
 *
 * `id` is stable per tab across every audience, so tab-memory can key its per-tab stacks by it.
 */
export type NavTab = {
  id: NavTabId;
  label: string;
  icon: LucideIcon;
  /** Where the tab starts, and where re-tapping it pops back to. */
  root: string;
  /** Which count badges this tab: unread chats (the chat store). */
  badge?: 'chats';
};

export type NavTabId = 'home' | 'library' | 'discover' | 'chats';

/**
 * The phone tab bar is about listening, for every audience: Home, Library, Discover and Chats,
 * Spotify's information architecture. The curation machinery (Inbox, Add, Manage) is not a tab:
 * an admin reaches it from the account sheet's Server & Curation section, and the desktop sidebar
 * keeps it in a collapsed footer. Those pages still belong to their nav groups (the sidebar, the
 * hubs, the route guard and backFor read the groups), they just open on top of whichever tab
 * pushed them, as Settings always has.
 */
const HOME_TAB: NavTab = { id: 'home', label: 'Home', icon: House, root: APP_HOME };
const LIBRARY_TAB: NavTab = { id: 'library', label: 'Library', icon: Library, root: '/library' };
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

const LISTEN = (() => {
  const group = NAV_GROUPS.find((g) => g.id === 'listen');
  if (!group) throw new Error('nav: no Listen group');
  return group;
})();

function listenItem(id: string): NavItem {
  const item = LISTEN.items.find((i) => i.id === id);
  if (!item) throw new Error(`nav: no Listen item '${id}'`);
  return item;
}

/** Every tab any audience can have, for {@link findTab}. */
const ALL_TABS: readonly NavTab[] = [HOME_TAB, LIBRARY_TAB, DISCOVER_TAB, CHATS_TAB];

/**
 * Per-audience tab arrays, derived from what the audience's nav groups can open: Discover needs
 * the Add group's Discover page (an admin, the demo, a member who may request music), Chats needs
 * the Chats group (everyone but the demo, which hides Messages).
 */
function tabsFromGroups(groups: NavGroup[]): NavTab[] {
  const items = new Set(groups.flatMap((g) => g.items.map((i) => i.id)));
  return [
    HOME_TAB,
    LIBRARY_TAB,
    ...(items.has('discover') ? [DISCOVER_TAB] : []),
    ...(items.has('messages') ? [CHATS_TAB] : [])
  ];
}

const ADMIN_TABS = tabsFromGroups(NAV_GROUPS);
const DEMO_TABS = tabsFromGroups(DEMO_GROUPS);
const REQUESTER_TABS = tabsFromGroups(REQUESTER_GROUPS);
const MEMBER_TABS = tabsFromGroups(NAV_GROUPS.filter((g) => g.id === 'listen' || g.id === 'chats'));

/** A non-blank query parameter, trimmed — the same test LibraryV2 applies before acting on one. */
function param(url: ReadonlyURL, name: string): string | null {
  const raw = url.searchParams.get(name)?.trim();
  return raw ? raw : null;
}

/**
 * The tabs the compact tab bar shows. The arrays are module constants, so the result is
 * referentially stable per audience.
 */
export function tabsFor(user: NavAudience): NavTab[] {
  if (isAdmin(user)) return ADMIN_TABS;
  if (isDemo(user)) return DEMO_TABS;
  return canRequestMusic(user) ? REQUESTER_TABS : MEMBER_TABS;
}

/** A tab by id, whatever the audience. */
export function findTab(id: string): NavTab | null {
  return ALL_TABS.find((t) => t.id === id) ?? null;
}

/**
 * True when the URL is the Your Library list itself, not one of the drill-ins that share its path
 * (an album, an artist view, the source view).
 */
export function isLibraryRoot(url: ReadonlyURL): boolean {
  return (
    strip(url.pathname) === '/library' &&
    !param(url, 'album') &&
    !param(url, 'artist') &&
    url.searchParams.get('view') !== 'source'
  );
}

/** The tab whose root this URL is, or null when the URL is somewhere inside a tab. */
function rootTabOf(url: ReadonlyURL, user: NavAudience): NavTab | null {
  const path = strip(url.pathname);
  if (path === '/library' && !isLibraryRoot(url)) return null;
  // A Discover playlist is pushed on top of Discover.
  if (path === '/discover' && param(url, 'playlist')) return null;
  return tabsFor(user).find((t) => t.root === path) ?? null;
}

/**
 * True when the URL is the root of a tab: the page a tab opens on, which has no back button.
 * The query is ignored except where it names something pushed on top (an album, an artist, a
 * Discover playlist).
 */
export function isTabRoot(url: ReadonlyURL, user: NavAudience): boolean {
  return rootTabOf(url, user) !== null;
}

/** Listen pages that are part of the Library rather than Home. */
const LIBRARY_PATHS: readonly string[] = [
  '/library',
  '/artists',
  '/tracks',
  '/liked',
  '/playlists',
  '/track',
  CATALOG_PATH
];

/** The tab a URL hangs off when no tab pushed it (a deep link, a reload). */
function naturalTab(url: ReadonlyURL, match: NavMatch, tabs: NavTab[]): NavTab {
  const has = (tab: NavTab) => tabs.includes(tab);
  if (match.group.id === 'chats' && has(CHATS_TAB)) return CHATS_TAB;
  if (match.group.id === 'add' && has(DISCOVER_TAB)) return DISCOVER_TAB;
  if (LIBRARY_PATHS.some((base) => under(base)(url))) return LIBRARY_TAB;
  return HOME_TAB;
}

/**
 * Which tab a URL belongs to.
 *
 * 1. A tab root belongs to its tab.
 * 2. A conversation belongs to Chats wherever it was opened from (a notification, Send to…).
 * 3. Otherwise the tab you are in keeps whatever you open from it — an album opened from Home stays
 *    on Home's stack, the Inbox opened from the account sheet stays on the tab under the sheet —
 *    the way a pushed view stays in its tab on iOS.
 * 4. Otherwise (a deep link, a reload) the URL's natural tab: Library for the library's pages,
 *    Discover for the Add pages, Home for the rest.
 *
 * Null for a route outside the shell: the tab bar keeps the last active tab lit, and tab-memory
 * records nothing.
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
  if (match.group.id === 'chats' && tabs.includes(CHATS_TAB)) return CHATS_TAB;
  const active = activeTabId ? tabs.find((t) => t.id === activeTabId) : undefined;
  if (active) return active;
  return naturalTab(url, match, tabs);
}

/**
 * The curation machinery as one short list: where the account sheet's Server & Curation section
 * and the desktop sidebar's Server & Pipeline footer send an admin, now that Inbox, Add and
 * Manage are not tabs. Derived from the audience's groups, so a member who may request music
 * keeps a way into Add's pages and nobody is offered a page the route guard would refuse.
 */
export type CurationLink = {
  id: 'inbox' | 'pipeline' | 'add' | 'manage';
  label: string;
  href: string;
  icon: LucideIcon;
};

export function curationLinksFor(user: NavAudience): CurationLink[] {
  const groups = new Set(navGroupsFor(user).map((g) => g.id));
  const links: CurationLink[] = [];
  if (groups.has('inbox'))
    links.push({ id: 'inbox', label: 'Review Inbox', href: '/inbox', icon: Inbox });
  if (groups.has('manage'))
    links.push({ id: 'pipeline', label: 'Pipeline', href: '/pipeline', icon: Workflow });
  if (groups.has('add'))
    links.push({ id: 'add', label: 'Add & Sources', href: '/add', icon: Download });
  if (groups.has('manage'))
    links.push({ id: 'manage', label: 'Manage', href: '/manage', icon: SlidersHorizontal });
  return links;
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

  // Listen's drill-ins name their list rather than the hub: an album goes back to Albums, an
  // artist to Artists, a track page to Tracks — for every audience.
  if (path === '/library') {
    const artist = param(url, 'artist');
    // An album opened from an artist view goes back to that artist.
    if (param(url, 'album') && artist) {
      return { label: artist, href: `/library?artist=${encodeURIComponent(artist)}` };
    }
    if (param(url, 'album')) return to(listenItem('albums'));
    if (artist) return to(listenItem('artists'));
  }
  if (under('/track')(url)) return to(listenItem('tracks'));
  if (under(CATALOG_PATH)(url)) {
    return to(listenItem(under(`${CATALOG_PATH}/artist`)(url) ? 'artists' : 'albums'));
  }
  // A conversation, and the share-sheet page, go back to the list of chats — for every audience.
  if (match.group.id === CHATS_TAB.id) return { label: CHATS_TAB.label, href: CHATS_TAB.root };
  // A playlist's page goes back to the Playlists list.
  if (path !== '/playlists' && under('/playlists')(url)) return to(listenItem('playlists'));

  const home: NavBack = { label: HOME_TAB.label, href: HOME_TAB.root };
  // The library's own lists (Artists, My tracks, Playlists) sit inside Your Library.
  if (match.group.id === LISTEN.id) {
    return LIBRARY_PATHS.some((base) => under(base)(url))
      ? { label: LIBRARY_TAB.label, href: LIBRARY_TAB.root }
      : home;
  }
  // A page of a group this account does not have (a member's Settings) hangs off Home, and so do
  // the hubs, which are opened from the account sheet rather than being a tab of their own.
  if (!navGroupsFor(user).some((g) => g.id === match.group.id)) return home;
  if (isInboxHub(url) || path === '/add' || path === '/manage') return home;

  // A pushed detail goes back to its list rather than to the hub: an Inbox item (selected by
  // ?song= or, for duplicates, ?group=) to its queue, a Discover playlist to Discover, a Settings
  // section to the Settings root, a share link to its list.
  if (
    match.group.id === 'inbox' &&
    match.item &&
    (url.searchParams.has('song') || url.searchParams.has('group'))
  ) {
    return to(match.item);
  }
  if (match.item && path === '/discover' && param(url, 'playlist')) return to(match.item);
  if (under('/grader-trial')(url) || under('/performance')(url)) {
    return { label: 'Diagnostics', href: '/settings?tab=diagnostics' };
  }
  if (match.item && path === '/settings' && param(url, 'tab')) return to(match.item);
  // A share link goes back to the list it sits in (the revoked links are their own list).
  if (match.item && path === '/shares' && param(url, 'link')) {
    const revoked = url.searchParams.get('view') === 'revoked';
    return { label: match.item.label, href: revoked ? '/shares?view=revoked' : match.item.href };
  }

  return { label: match.group.label, href: match.group.hub };
}

/**
 * Pages whose whole body is inset grouped sections at every width, and so paint
 * `bg-background-grouped` themselves: the hubs, Settings, the Manage machinery pages, and a track's
 * timeline (an info page: Match, File, Identifiers sections, like Now Playing's Info).
 */
const GROUPED_PAGES: readonly string[] = [
  '/add',
  '/manage',
  '/settings',
  '/track',
  '/pipeline',
  '/quality',
  '/album-quality',
  '/clean-edits',
  '/grader-trial',
  '/performance',
  '/stats',
  '/history',
  '/shares',
  '/reports'
];

/**
 * Which page background a URL sits on. Grouped pages (hubs, Settings, the Manage pages built from
 * inset sections) use the iOS grouped grey in light mode, so the installed app's status bar —
 * painted from theme-color — and the nav bar's scroll edge have to follow. This must agree with
 * what each page actually paints, in both directions. Now Playing's media appearance is not a URL
 * property; theme-surface holds that override.
 */
export function surfaceFor(url: ReadonlyURL, isCompact: boolean): 'plain' | 'grouped' {
  if (GROUPED_PAGES.some((base) => under(base)(url))) return 'grouped';
  if (!under('/inbox')(url)) return 'plain';

  // The merge queues (artist names, albums) are decision cards on the grouped background at every
  // width. The other queues are plain lists — master-detail on a desktop — but on a phone their
  // pushed detail (a song or a duplicate group) is a grouped page of its own, and the Inbox hub
  // only exists on a phone at all.
  const tab = url.searchParams.get('tab');
  if (tab === 'artists' || tab === 'albums') return 'grouped';
  if (!isCompact) return 'plain';
  if (isInboxHub(url)) return 'grouped';
  const detail = tab === 'dupes' ? param(url, 'group') : param(url, 'song');
  return detail ? 'grouped' : 'plain';
}
