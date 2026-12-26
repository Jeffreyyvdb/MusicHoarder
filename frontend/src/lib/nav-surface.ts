import type { ReadonlyURL } from '$app/state';

/** Drop a trailing slash so '/library/' matches '/library'. */
export function strip(pathname: string): string {
  return pathname.length > 1 && pathname.endsWith('/') ? pathname.slice(0, -1) : pathname;
}

/**
 * Exact path or any child of it. Slash-guarded on purpose: the previous matchers used raw
 * `startsWith`, under which '/tracks' would also claim a hypothetical '/tracksomething'.
 */
export function under(base: string): (url: ReadonlyURL) => boolean {
  return (url) => {
    const path = strip(url.pathname);
    return path === base || path.startsWith(base + '/');
  };
}

/** A non-blank query parameter, trimmed — the same test LibraryV2 applies before acting on one. */
export function param(url: ReadonlyURL, name: string): string | null {
  const raw = url.searchParams.get(name)?.trim();
  return raw ? raw : null;
}

/**
 * Bare `/inbox` — the hub list of queues, each with its count, shown on a phone before picking a
 * queue. On a desktop `/inbox` opens straight onto Tag review, so callers check viewport width
 * before treating this as a hub. Extracted here so the page, the tab bar, the nav bar and the
 * browser-tab title all agree on whether a URL is the hub (and so adding a query param like
 * `?tab=review` leaves the hub everywhere at once).
 *
 * `?song=` counts as a queue even without `?tab=`: `/inbox?song=<id>` is a live deep link into
 * Tag review (the track timeline builds one), and treating it as the hub would drop the song.
 */
export function isInboxHub(url: ReadonlyURL): boolean {
  return (
    strip(url.pathname) === '/inbox' &&
    !url.searchParams.has('tab') &&
    !url.searchParams.has('song')
  );
}

/**
 * Pages whose whole body is inset grouped sections at every width, and so paint
 * `bg-background-grouped` themselves: the hubs, Settings, the Manage machinery pages, and a track's
 * timeline (an info page: Match, File, Identifiers sections, like Now Playing's Info).
 */
export const GROUPED_PAGES: readonly string[] = [
  '/chats/share',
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
  '/reports',
  '/unused-files'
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
  // pushed detail (a song or a duplicate group) is a grouped page of its own. The Inbox hub is
  // grouped at every width.
  const tab = url.searchParams.get('tab');
  if (tab === 'artists' || tab === 'albums') return 'grouped';
  if (isInboxHub(url)) return 'grouped';
  if (!isCompact) return 'plain';
  const detail = tab === 'dupes' ? param(url, 'group') : param(url, 'song');
  return detail ? 'grouped' : 'plain';
}
