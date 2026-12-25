import { describe, expect, it } from 'vitest';
import {
  NAV_GROUPS,
  allowedPathPrefixesFor,
  DEMO_HIDDEN_ITEMS,
  backFor,
  hiddenPathPrefixesFor,
  isInboxHub,
  isPathAllowedFor,
  isTabRoot,
  navGroupsFor,
  resolveNav,
  surfaceFor,
  tabFor,
  tabsFor,
  type NavGroupId
} from './nav';

const url = (path: string) => new URL(path, 'https://musichoarder.test');
const at = (path: string) => resolveNav(url(path));

/**
 * Every route under `src/routes/(app)/`, listed by hand.
 *
 * Deliberately NOT derived from NAV_GROUPS: the whole point is to catch a route that exists on
 * disk but has fallen out of the nav, which is exactly what happened to /album-quality,
 * /wishlist, /playlists, /stats and /history under the old six-copy arrangement. A derived list
 * would pass vacuously. When a route directory is added, add it here too.
 *
 * `(app)/liked` is deliberately absent: it is a redirect-only stub to `/tracks?f=mh-liked`, so it
 * has no nav home and never renders inside the shell.
 */
const APP_ROUTES: [path: string, group: NavGroupId][] = [
  ['/add', 'add'],
  ['/album-quality', 'manage'],
  ['/artists', 'listen'],
  ['/clean-edits', 'manage'],
  ['/directories', 'manage'],
  ['/discover', 'add'],
  ['/grader-trial', 'manage'],
  ['/history', 'manage'],
  ['/inbox', 'inbox'],
  ['/library', 'listen'],
  ['/manage', 'manage'],
  ['/overview', 'listen'],
  ['/performance', 'manage'],
  ['/pipeline', 'manage'],
  ['/playlist-sync', 'manage'],
  ['/playlists', 'listen'],
  ['/playlists/7', 'listen'],
  ['/listening', 'listen'],
  ['/quality', 'manage'],
  ['/settings', 'manage'],
  ['/shares', 'manage'],
  ['/spotify', 'add'],
  ['/stats', 'manage'],
  ['/track/42', 'listen'],
  ['/tracks', 'listen'],
  ['/unused-files', 'manage'],
  ['/wishlist', 'add']
];

describe('NAV_GROUPS', () => {
  // Clicking a group header must land inside that group — never on a dead route, and never on
  // some other group's page. (Inbox's items carry ?tab=, so compare by resolution, not string.)
  it('points every group header at a route inside that group', () => {
    for (const group of NAV_GROUPS) {
      const match = at(group.href);
      expect(match?.group.id, group.href).toBe(group.id);
      expect(match?.item, group.href).not.toBeNull();
    }
  });

  it('assigns every Manage item an explicit hubSection so GroupHubV2 has no untitled fallback', () => {
    const manage = NAV_GROUPS.find((g) => g.id === 'manage');
    expect(manage).toBeDefined();
    for (const item of manage!.items) {
      expect(item.hubSection, `manage item '${item.id}' must define hubSection`).toBeDefined();
    }
    expect(manage!.items.find((i) => i.id === 'clean-edits')?.hubSection).toBe('library');
    expect(manage!.items.find((i) => i.id === 'reports')?.hubSection).toBe('activity');
    expect(manage!.items.find((i) => i.id === 'unused-files')?.hubSection).toBe('library');
    expect(manage!.items.find((i) => i.id === 'playlist-sync')?.hubSection).toBe('sharing');
  });
});

describe('resolveNav', () => {
  it('resolves every (app) route to the right group', () => {
    for (const [path, group] of APP_ROUTES) {
      expect(at(path)?.group.id, path).toBe(group);
    }
  });

  it('round-trips every item: its own href resolves back to it', () => {
    for (const group of NAV_GROUPS) {
      for (const item of group.items) {
        const match = at(item.href);
        expect(match?.group.id, item.href).toBe(group.id);
        expect(match?.item?.id, item.href).toBe(item.id);
      }
    }
  });

  it('returns null outside the app shell', () => {
    expect(at('/login')).toBeNull();
    expect(at('/share/abc123')).toBeNull();
    expect(at('/nope')).toBeNull();
  });

  it('ignores a trailing slash', () => {
    expect(at('/library/')?.item?.id).toBe('albums');
    expect(at('/pipeline/')?.item?.id).toBe('pipeline');
  });

  // The slash guard: the old matchers used raw startsWith, under which '/tracks' and the
  // '/track/[id]' detail route were one prefix away from claiming each other.
  it('keeps /track/[id] and /tracks apart', () => {
    expect(at('/tracks')?.item?.id).toBe('tracks');
    // The chip filters live in the query string, so a filtered list is still the Tracks tab,
    // except the heart chip alone, which is the Favourites item.
    expect(at('/tracks?f=video')?.item?.id).toBe('tracks');
    expect(at('/tracks?f=mh-liked,video')?.item?.id).toBe('tracks');
    expect(at('/tracks?f=mh-liked')?.item?.id).toBe('favourites');
    // Only the exact value: the Tracks page titles itself by this same test, so an odd spelling
    // is My tracks on both, never Favourites on one and My tracks on the other.
    expect(at('/tracks?f=mh-liked,mh-liked')?.item?.id).toBe('tracks');

    // A track page belongs to Listen, but no tab represents it — so the sidebar group and the
    // mobile bar stay lit while the strip shows no active pill.
    const track = at('/track/42');
    expect(track?.group.id).toBe('listen');
    expect(track?.item).toBeNull();
  });

  it('lights Artists on an artist view, and Albums again on an album opened from it', () => {
    expect(at('/library?artist=Bj%C3%B6rk')?.item?.id).toBe('artists');
    expect(at('/library?artist=Bj%C3%B6rk&album=abc')?.item?.id).toBe('albums');
    expect(at('/library?album=abc')?.item?.id).toBe('albums');
    // A blank artist is no artist view, the same test LibraryV2 applies.
    expect(at('/library?artist=%20')?.item?.id).toBe('albums');
  });

  it('does not treat the library source view as Albums', () => {
    expect(at('/library')?.item?.id).toBe('albums');

    const source = at('/library?view=source');
    expect(source?.group.id).toBe('listen');
    expect(source?.item).toBeNull();
  });

  it('selects the Inbox queue from ?tab=, defaulting to Tag review', () => {
    expect(at('/inbox')?.item?.id).toBe('review');
    expect(at('/inbox?tab=review')?.item?.id).toBe('review');
    expect(at('/inbox?tab=dupes')?.item?.id).toBe('dupes');
    expect(at('/inbox?tab=artists')?.item?.id).toBe('dupe-artists');
    expect(at('/inbox?tab=albums')?.item?.id).toBe('dupe-albums');
    expect(at('/inbox?tab=ai')?.item?.id).toBe('aiflag');
    // An unknown tab falls back the same way InboxV2's own `tab` derived does.
    expect(at('/inbox?tab=bogus')?.item?.id).toBe('review');
  });

  it('keeps the conveyor exact so a child route cannot inherit its tab', () => {
    expect(at('/pipeline')?.item?.id).toBe('pipeline');

    // A hypothetical child route still belongs to Manage — the group owns the path — but it is
    // not the conveyor, so no tab lights up.
    const child = at('/pipeline/anything');
    expect(child?.group.id).toBe('manage');
    expect(child?.item).toBeNull();
  });

  it('resolves admin diagnostic routes under Manage / Settings', () => {
    for (const path of ['/grader-trial', '/performance']) {
      const match = at(path);
      expect(match?.group.id, path).toBe('manage');
      expect(match?.item?.id, path).toBe('settings');
    }
  });
});

describe('what each account may see', () => {
  const admin = { role: 'Admin' as const, isAdmin: true };
  const member = { role: 'Member' as const, isAdmin: false, capabilities: [] };

  const allowed = (path: string, user: Parameters<typeof allowedPathPrefixesFor>[0]) =>
    isPathAllowedFor(path, user);

  it('opens the catalog pages to an admin only', () => {
    const demo = { role: 'Demo' as const, isAdmin: false, capabilities: [] };
    for (const path of ['/catalog/album/302127', '/catalog/artist/27']) {
      expect(allowed(path, admin), path).toBe(true);
      expect(allowed(path, demo), path).toBe(false);
      expect(allowed(path, member), path).toBe(false);
    }
  });

  it('gives the demo what a requesting member has, minus chats and Following', () => {
    const itemIds = (user: Parameters<typeof navGroupsFor>[0]) =>
      navGroupsFor(user).flatMap((g) => g.items.map((i) => i.id));
    const asked = { role: 'Member' as const, capabilities: ['DownloadMusic' as const] };
    const theirs = itemIds({ ...asked, isAdmin: false });
    const demoUser = { role: 'Demo' as const, isAdmin: false, capabilities: [] };
    expect(itemIds(demoUser).filter((id) => !theirs.includes(id))).toEqual([]);
    expect(theirs.filter((id) => !itemIds(demoUser).includes(id))).toEqual([...DEMO_HIDDEN_ITEMS]);

    for (const path of ['/inbox', '/discover', '/wishlist', '/add', '/settings', '/track/42']) {
      expect(allowed(path, demoUser), path).toBe(true);
    }
    for (const path of [
      '/chats',
      '/following',
      '/spotify',
      '/manage',
      '/pipeline',
      '/history',
      '/stats',
      '/directories',
      '/quality',
      '/album-quality',
      '/clean-edits',
      '/shares',
      '/reports',
      '/playlist-sync',
      '/grader-trial',
      '/performance/'
    ]) {
      expect(allowed(path, demoUser), path).toBe(false);
      expect(allowed(path, admin), path).toBe(true);
    }
  });

  it('hides nothing from an admin', () => {
    expect(hiddenPathPrefixesFor(admin)).toEqual([]);
    expect(navGroupsFor(admin)).toBe(NAV_GROUPS);
  });

  it('lets a member reach their chats, and the page the share sheet opens', () => {
    for (const path of ['/chats', '/chats/0b7c3f4e-1d2a-4c3b-9e8f-7a6b5c4d3e2f', '/chats/share']) {
      expect(allowed(path, member)).toBe(true);
    }
  });

  it('lets a member reach every Listen route plus their own settings', () => {
    for (const path of [
      '/overview',
      '/library',
      '/artists',
      '/tracks',
      '/playlists',
      '/playlists/7',
      '/listening',
      '/settings'
    ]) {
      expect(allowed(path, member)).toBe(true);
    }
  });

  it('lets a member open a track page', () => {
    // Regression: the hand-kept guard listed '/tracks' but not '/track', so a member who opened
    // the song-detail sidebar and clicked through was silently bounced to the overview.
    expect(allowed('/track/123', member)).toBe(true);
  });

  it('lets a member open their liked songs', () => {
    // /liked is a real route reached from the library chips but is not a nav item, so deriving
    // from nav items alone would drop it.
    expect(allowed('/liked', member)).toBe(true);
  });

  it('opens Downloads for a member as a page of Your Library', () => {
    expect(allowed('/downloads', member)).toBe(true);
    expect(backFor(url('/downloads'), member)?.href).toBe('/library');
    expect(tabFor(url('/downloads'), member)?.id).toBe('library');
  });

  it('keeps a member out of every administration route', () => {
    for (const path of [
      '/pipeline',
      '/wishlist',
      '/discover',
      '/album-quality',
      '/stats',
      '/playlist-sync'
    ]) {
      expect(allowed(path, member)).toBe(false);
    }
  });

  it('does not let a path merely starting with an allowed name through', () => {
    // '/library-admin' must not pass because '/library' is allowed.
    expect(allowed('/library-admin', member)).toBe(false);
  });

  it('treats an unknown or absent account as a member, not an admin', () => {
    expect(navGroupsFor(null).map((g) => g.id)).toEqual(['listen', 'chats', 'inbox']);
    expect(allowed('/pipeline', null)).toBe(false);
  });

  it('reads isAdmin, not the role string', () => {
    // The role is for display; what a person may reach follows isAdmin alone.
    expect(navGroupsFor({ role: 'Member', isAdmin: true })).toHaveLength(NAV_GROUPS.length);
    expect(navGroupsFor({ role: 'Admin', isAdmin: false }).map((g) => g.id)).toEqual([
      'listen',
      'chats',
      'inbox'
    ]);
  });
});

const admin = { role: 'Admin' as const, isAdmin: true };
const demo = { role: 'Demo' as const, isAdmin: false, capabilities: [] };
const member = { role: 'Member' as const, isAdmin: false, capabilities: [] };
const requester = {
  role: 'Member' as const,
  isAdmin: false,
  capabilities: ['DownloadMusic' as const]
};

describe('a member who may request music', () => {
  type Row = [name: string, user: Parameters<typeof tabsFor>[0], groups: string[], tabs: string[]];
  const rows: Row[] = [
    [
      'admin',
      admin,
      ['listen', 'chats', 'inbox', 'add', 'manage'],
      ['home', 'library', 'discover', 'chats']
    ],
    ['demo', demo, ['listen', 'inbox', 'add'], ['home', 'library', 'discover']],
    ['member', member, ['listen', 'chats', 'inbox'], ['home', 'library', 'chats']],
    [
      'requester',
      requester,
      ['listen', 'chats', 'inbox', 'add'],
      ['home', 'library', 'discover', 'chats']
    ]
  ];

  it.each(rows)('%s: groups and tabs', (_name, user, groups, tabs) => {
    expect(navGroupsFor(user).map((g) => g.id)).toEqual(groups);
    expect(tabsFor(user).map((t) => t.id)).toEqual(tabs);
  });

  it('has one Inbox queue, about their own songs, straight under Home', () => {
    for (const user of [member, requester]) {
      const inbox = navGroupsFor(user).find((g) => g.id === 'inbox');
      expect(inbox?.items.map((i) => i.id)).toEqual(['review']);
      expect(isPathAllowedFor('/inbox', user)).toBe(true);
      expect(backFor(url('/inbox?tab=review'), user)?.href).toBe('/overview');
      expect(backFor(url('/inbox?tab=review&song=4'), user)?.href).toBe('/inbox?tab=review');
    }
  });

  it('gets Discover, Following and Wishlist in Add, never Spotify or Playlist sync', () => {
    const add = navGroupsFor(requester).find((g) => g.id === 'add');
    expect(add?.items.map((i) => i.id)).toEqual(['discover', 'following', 'wishlist']);
  });

  it('is allowed the Add hub and pages, refused the owner-only and administration pages', () => {
    for (const path of ['/add', '/discover', '/following', '/wishlist', '/overview', '/chats']) {
      expect(isPathAllowedFor(path, requester), path).toBe(true);
    }
    for (const path of ['/spotify', '/playlist-sync', '/pipeline', '/manage', '/stats']) {
      expect(isPathAllowedFor(path, requester), path).toBe(false);
    }
  });

  it('keeps the demo out of the flow even when its row holds the capability', () => {
    const demoWithFlag = { ...demo, capabilities: ['DownloadMusic' as const] };
    expect(navGroupsFor(demoWithFlag).map((g) => g.id)).toEqual(['listen', 'inbox', 'add']);
    expect(isPathAllowedFor('/following', demoWithFlag)).toBe(false);
  });
});

describe('isInboxHub', () => {
  it('is a bare /inbox only', () => {
    expect(isInboxHub(url('/inbox'))).toBe(true);
    expect(isInboxHub(url('/inbox/'))).toBe(true);
    expect(isInboxHub(url('/inbox?tab=review'))).toBe(false);
    expect(isInboxHub(url('/inbox?tab=dupes&group=abc'))).toBe(false);
    expect(isInboxHub(url('/overview'))).toBe(false);
  });

  it('treats a ?song= deep link as Tag review, not the hub', () => {
    // The track timeline links a song into review without a tab; the hub would drop the song.
    expect(isInboxHub(url('/inbox?song=42'))).toBe(false);
  });
});

describe('tabsFor', () => {
  it('files Playlists under Library and Listening under Home on deep links', () => {
    expect(tabsFor(member).some((t) => t.id === 'playlists')).toBe(false);
    expect(tabFor(url('/playlists'), member)?.id).toBe('library');
    expect(tabFor(url('/playlists/7'), member, 'home')?.id).toBe('home');
    expect(backFor(url('/playlists'), member)).toEqual({ label: 'Library', href: '/library' });

    expect(tabsFor(member).some((t) => t.id === 'listening')).toBe(false);
    expect(tabFor(url('/listening'), member)?.id).toBe('home');
    expect(backFor(url('/listening'), member)).toEqual({ label: 'Home', href: '/overview' });
    expect(surfaceFor(url('/listening'), true)).toBe('plain');
  });

  it('is stable per audience, so a keyed each block does not churn', () => {
    expect(tabsFor(admin)).toBe(tabsFor(admin));
    expect(tabsFor(demo)).toBe(tabsFor(demo));
    expect(tabsFor(member)).toBe(tabsFor(null));
  });
});

describe('isTabRoot', () => {
  const cases: [path: string, adminRoot: boolean, demoRoot: boolean, memberRoot: boolean][] = [
    ['/overview', true, true, true],
    ['/overview?x=1', true, true, true],
    ['/library', true, true, true],
    ['/library?filter=albums', true, true, true],
    ['/library?year=2019', false, false, false],
    ['/library?album=abc', false, false, false],
    ['/library?artist=Björk', false, false, false],
    ['/library?view=source', false, false, false],
    ['/discover', true, true, false],
    ['/discover?playlist=p', false, false, false],
    ['/chats', true, false, true],
    ['/chats/7', false, false, false],
    ['/inbox', false, false, false],
    ['/inbox?tab=review', false, false, false],
    ['/inbox?song=42', false, false, false],
    ['/add', false, false, false],
    ['/manage', false, false, false],
    ['/artists', false, false, false],
    ['/tracks', false, false, false],
    ['/tracks?f=mh-liked', false, false, false],
    ['/track/42', false, false, false],
    ['/playlists', false, false, false],
    ['/playlists/7', false, false, false],
    ['/listening', false, false, false],
    ['/pipeline', false, false, false],
    ['/settings', false, false, false],
    ['/login', false, false, false]
  ];

  it.each(cases)('%s → admin %s, demo %s, member %s', (path, forAdmin, forDemo, forMember) => {
    expect(isTabRoot(url(path), admin)).toBe(forAdmin);
    expect(isTabRoot(url(path), demo)).toBe(forDemo);
    expect(isTabRoot(url(path), member)).toBe(forMember);
  });
});

describe('tabFor', () => {
  const tab = (path: string, user: Parameters<typeof tabFor>[1], active?: string | null) =>
    tabFor(url(path), user, active)?.id ?? null;

  it('files pushed pages under their natural tab on deep links', () => {
    expect(tab('/tracks', admin)).toBe('library');
    expect(tab('/library?album=abc', admin)).toBe('library');
    expect(tab('/inbox?tab=dupes', admin)).toBe('home');
    expect(tab('/wishlist', admin)).toBe('discover');
    expect(tab('/settings', demo)).toBeNull();
    expect(tab('/pipeline', admin)).toBe('home');
  });

  it('keeps pushed pages on whichever tab opened them', () => {
    expect(tab('/settings', admin, 'library')).toBe('library');
    expect(tab('/wishlist', demo, 'library')).toBe('library');
    expect(tab('/inbox', admin, 'home')).toBe('home');
    expect(tab('/catalog/album/302127', admin, 'discover')).toBe('discover');
    expect(tab('/catalog/album/302127', admin)).toBe('library');
    expect(tab('/track/42', demo, 'discover')).toBe('discover');
    expect(tab('/track/42', admin)).toBe('library');
    expect(tab('/library?album=abc', member, 'home')).toBe('home');
    expect(tab('/library?artist=Björk', member, 'library')).toBe('library');
  });

  it('leaves a page no tab can own unowned', () => {
    expect(tab('/settings', member, 'library')).toBeNull();
    expect(tab('/settings?tab=account', member)).toBeNull();
    expect(tab('/login', admin, 'home')).toBeNull();
  });

  it('files a conversation under Chats wherever it was opened from', () => {
    const conversation = '/chats/0b7c3f4e-1d2a-4c3b-9e8f-7a6b5c4d3e2f';
    expect(tab('/chats', admin, 'home')).toBe('chats');
    expect(tab(conversation, admin, 'library')).toBe('chats');
    expect(tab(conversation, member, 'home')).toBe('chats');
    expect(tab('/chats/share?text=hi', member)).toBe('chats');
  });

  it('ignores an active tab id the audience does not have', () => {
    expect(tab('/library?album=abc', admin, 'nope')).toBe('library');
    expect(tab('/library?album=abc', member, 'discover')).toBe('library');
  });
});

describe('backFor', () => {
  const back = (path: string, user: Parameters<typeof backFor>[1]) => backFor(url(path), user);

  it('sends a catalog page back to Library or Artists', () => {
    expect(back('/catalog/album/302127', admin)).toEqual({ label: 'Library', href: '/library' });
    expect(back('/catalog/artist/27', admin)).toEqual({ label: 'Artists', href: '/artists' });
  });

  it('sends a conversation back to the list of chats, for every audience', () => {
    const conversation = '/chats/0b7c3f4e-1d2a-4c3b-9e8f-7a6b5c4d3e2f';
    expect(back('/chats', admin)).toBeNull();
    expect(back('/chats', member)).toBeNull();
    expect(back(conversation, admin)).toEqual({ label: 'Chats', href: '/chats' });
    expect(back(conversation, member)).toEqual({ label: 'Chats', href: '/chats' });
    expect(back('/chats/share?url=x', member)).toEqual({ label: 'Chats', href: '/chats' });
  });

  it('sends server/admin pages back through their hub to Home', () => {
    expect(back('/inbox', admin)).toEqual({ label: 'Home', href: '/overview' });
    expect(back('/inbox?tab=review', admin)).toEqual({ label: 'Inbox', href: '/inbox' });
    expect(back('/add', admin)).toEqual({ label: 'Home', href: '/overview' });
    expect(back('/wishlist', demo)).toEqual({ label: 'Add', href: '/add' });
    expect(back('/manage', admin)).toEqual({ label: 'Home', href: '/overview' });
    expect(back('/pipeline', admin)).toEqual({ label: 'Manage', href: '/manage' });
    expect(back('/pipeline/errors', admin)).toEqual({ label: 'Pipeline', href: '/pipeline' });
    expect(isPathAllowedFor('/pipeline/errors', admin)).toBe(true);
    expect(isPathAllowedFor('/pipeline/errors', demo)).toBe(false);
    expect(isPathAllowedFor('/pipeline/errors', member)).toBe(false);
    expect(back('/playlist-sync', admin)).toEqual({ label: 'Manage', href: '/manage' });
    expect(back('/settings', admin)).toEqual({ label: 'Manage', href: '/manage' });
  });

  it('sends Library drill-ins back to Library / Artists / Tracks / Playlists, for every audience', () => {
    for (const user of [admin, member]) {
      expect(back('/library?album=abc', user)).toEqual({ label: 'Library', href: '/library' });
      expect(back('/library?view=source', user)).toEqual({ label: 'Library', href: '/library' });
      expect(back('/library?artist=Björk', user)).toEqual({ label: 'Artists', href: '/artists' });
      expect(back('/artists', user)).toEqual({ label: 'Library', href: '/library' });
      expect(back('/tracks', user)).toEqual({ label: 'Library', href: '/library' });
      expect(back('/track/42', user)).toEqual({ label: 'My tracks', href: '/tracks' });
      expect(back('/playlists', user)).toEqual({ label: 'Library', href: '/library' });
      expect(back('/playlists/7', user)).toEqual({ label: 'Playlists', href: '/playlists' });
      expect(back('/listening', user)).toEqual({ label: 'Home', href: '/overview' });
    }
  });

  it('sends an album opened inside an artist view back to that artist', () => {
    expect(back('/library?artist=Sigur%20R%C3%B3s&album=abc', member)).toEqual({
      label: 'Sigur Rós',
      href: '/library?artist=Sigur%20R%C3%B3s'
    });
  });

  it('sends a pushed detail back to its list rather than the hub', () => {
    expect(back('/inbox?tab=review&song=42', admin)).toEqual({
      label: 'Tag review',
      href: '/inbox?tab=review'
    });
    expect(back('/inbox?song=42', admin)).toEqual({
      label: 'Tag review',
      href: '/inbox?tab=review'
    });
    expect(back('/inbox?tab=ai&song=42', admin)).toEqual({
      label: 'AI flagged',
      href: '/inbox?tab=ai'
    });
    expect(back('/inbox?tab=dupes&group=k1', admin)).toEqual({
      label: 'Duplicate tracks',
      href: '/inbox?tab=dupes'
    });
    expect(back('/discover?playlist=spotify:1', admin)).toEqual({
      label: 'Discover',
      href: '/discover'
    });
    expect(back('/shares?link=3', admin)).toEqual({ label: 'Share links', href: '/shares' });
    expect(back('/shares?link=3&view=revoked', admin)).toEqual({
      label: 'Share links',
      href: '/shares?view=revoked'
    });
    expect(back('/shares?view=revoked', admin)).toEqual({ label: 'Manage', href: '/manage' });
    expect(back('/settings?tab=people', admin)).toEqual({ label: 'Settings', href: '/settings' });
    expect(back('/grader-trial', admin)).toEqual({
      label: 'Diagnostics',
      href: '/settings?tab=diagnostics'
    });
    expect(back('/performance', admin)).toEqual({
      label: 'Diagnostics',
      href: '/settings?tab=diagnostics'
    });
  });

  it("sends a member's non-root pages back to Home or Library, and a settings section to Settings", () => {
    expect(back('/settings', member)).toEqual({ label: 'Home', href: '/overview' });
    for (const user of [member, demo]) {
      expect(back('/settings?tab=account', user)).toEqual({ label: 'Settings', href: '/settings' });
    }
    expect(back('/library?view=source', member)).toEqual({ label: 'Library', href: '/library' });
    expect(isTabRoot(url('/library?genre=Rock'), member)).toBe(false);
    expect(isTabRoot(url('/library?decade=1990s'), member)).toBe(false);
    expect(isTabRoot(url('/library?format=lossless'), member)).toBe(false);
    expect(back('/library?genre=Rock', member)).toEqual({ label: 'Library', href: '/library' });
  });
});

describe('surfaceFor', () => {
  it('groups the Inbox hub at every width', () => {
    expect(surfaceFor(url('/inbox'), true)).toBe('grouped');
    expect(surfaceFor(url('/inbox'), false)).toBe('grouped');
  });

  it("follows the Inbox queues' own backgrounds", () => {
    // The queue lists are plain; a phone's pushed detail is a grouped page.
    for (const path of ['/inbox?tab=review', '/inbox?tab=dupes', '/inbox?tab=ai']) {
      expect(surfaceFor(url(path), true), path).toBe('plain');
      expect(surfaceFor(url(path), false), path).toBe('plain');
    }
    for (const path of [
      '/inbox?song=42',
      '/inbox?tab=review&song=42',
      '/inbox?tab=ai&song=42',
      '/inbox?tab=dupes&group=k1'
    ]) {
      expect(surfaceFor(url(path), true), path).toBe('grouped');
      // A desktop shows the detail beside the plain list.
      expect(surfaceFor(url(path), false), path).toBe('plain');
    }
    // The detail param is the queue's own: a stray ?song= on Duplicates is still the list.
    expect(surfaceFor(url('/inbox?tab=dupes&song=42'), true)).toBe('plain');
    // The merge queues are decision cards on the grouped background at every width.
    for (const path of ['/inbox?tab=artists', '/inbox?tab=albums']) {
      expect(surfaceFor(url(path), true), path).toBe('grouped');
      expect(surfaceFor(url(path), false), path).toBe('grouped');
    }
  });
});
