/**
 * The name a page goes by in analytics. A real URL here can carry a secret (a share or invite
 * token), an id, a search, or an album's name, so none of it is sent: every URL becomes the pattern
 * of its route, plus the view it shows (`/settings?tab=people` → `/settings/people`). Patterns are
 * also what makes a page countable: all albums are one page, `/library/album`.
 *
 * An allowlist: a path that matches no route is `/other`, whatever it says.
 */

/** Every page of the app (`page-path.test.ts` compares it with `src/routes`). */
export const PAGE_ROUTES = [
  '/',
  '/about',
  '/add',
  '/album-quality',
  '/artists',
  '/auth/app',
  '/auth/pair',
  '/auth/quick-connect',
  '/catalog/album/:id',
  '/catalog/artist/:id',
  '/chats',
  '/chats/share',
  '/chats/:id',
  '/clean-edits',
  '/contact',
  '/delete-account',
  '/directories',
  '/discover',
  '/downloads',
  '/following',
  '/history',
  '/inbox',
  '/invite/:token',
  '/library',
  '/listening',
  '/login',
  '/manage',
  '/overview',
  '/performance',
  '/pipeline',
  '/pipeline/errors',
  '/playlist-sync',
  '/playlists',
  '/playlists/:id',
  '/privacy',
  '/quality',
  '/reports',
  '/search',
  '/settings',
  '/setup',
  '/share/:token',
  '/shared-with-me',
  '/shares',
  '/spotify',
  '/stats',
  '/terms',
  '/track/:id',
  '/tracks',
  '/unused-files',
  '/wishlist'
] as const;

/** Query parameters whose value names a view: our own short words, never something typed. */
const VIEW_PARAMS = ['tab', 'view'];
const VIEW_WORD = /^[a-z][a-z-]{0,23}$/;

/** Query parameters that open something: that it is open is sent, not which one. */
const OPEN_PARAMS = ['artist', 'album', 'song'];

/** Campaign parameters from links we put out ourselves. */
const CAMPAIGN_PARAMS = ['utm_source', 'utm_medium', 'utm_campaign', 'utm_content', 'utm_term'];

const ROUTES = PAGE_ROUTES.map((route) => ({ route, segments: route.split('/') }));

function parse(url: string): URL | null {
  try {
    // The base only matters for a bare path, and is never sent.
    return new URL(url, 'http://app.invalid');
  } catch {
    return null;
  }
}

function routeOf(pathname: string): string {
  const segments = (pathname.replace(/\/+$/, '') || '/').split('/');
  const match = ROUTES.find(
    (r) =>
      r.segments.length === segments.length &&
      r.segments.every((part, i) => part === segments[i] || (part.startsWith(':') && segments[i]))
  );
  return match?.route ?? '/other';
}

/** The page's name: route pattern, then its view, then what is open on it. */
export function pagePath(url: string): string {
  const parsed = parse(url);
  if (!parsed) return '/other';
  const route = routeOf(parsed.pathname);
  if (route === '/other') return route;
  const parts: string[] = [];
  for (const name of VIEW_PARAMS) {
    const value = parsed.searchParams.get(name);
    if (value && VIEW_WORD.test(value)) parts.push(value);
  }
  if (route === '/tracks' && parsed.searchParams.get('from')) parts.push('shared');
  else if (route === '/tracks' && parsed.searchParams.get('f') === 'mh-liked')
    parts.push('favourites');
  // An album opened from its artist carries both: it is the album that shows.
  const open = parsed.searchParams.get('album') ? ['album', 'song'] : OPEN_PARAMS;
  for (const name of open) if (parsed.searchParams.get(name)) parts.push(name);
  return parts.length ? `${route === '/' ? '' : route}/${parts.join('/')}` : route;
}

/** {@link pagePath} with the campaign parameters kept, as the tracker's `url`. */
export function pageUrl(url: string): string {
  const campaign = new URLSearchParams();
  const params = parse(url)?.searchParams;
  for (const name of CAMPAIGN_PARAMS) {
    const value = params?.get(name);
    if (value) campaign.set(name, value);
  }
  const query = campaign.toString();
  return query ? `${pagePath(url)}?${query}` : pagePath(url);
}

/** Where a visitor came from: our own page's name, or only the origin of another site. */
export function referrerUrl(referrer: string, origin: string): string {
  if (!referrer) return '';
  const parsed = parse(referrer);
  if (!parsed) return '';
  if (referrer.startsWith('/') || parsed.origin === origin) return pagePath(referrer);
  return parsed.protocol.startsWith('http') ? `${parsed.origin}/` : '';
}

/**
 * Tells two different pages apart: same key, same page. Used to drop the "page views" the tracker
 * counts when a search field or a sort order rewrites the URL. Never sent.
 */
export function pageKey(url: string): string {
  const parsed = parse(url);
  if (!parsed) return url;
  const names = [...VIEW_PARAMS, ...OPEN_PARAMS, 'f'];
  return [parsed.pathname, ...names.map((name) => parsed.searchParams.get(name) ?? '')].join('\n');
}
