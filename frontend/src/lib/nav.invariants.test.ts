import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { APP_HOME } from '#lib/app-home.ts';
import type { Capability, SessionRole } from '#lib/auth/session-types.ts';
import { isAdmin, isDemo } from '#lib/auth/capabilities.ts';
import {
  NAV_GROUPS,
  DEMO_HIDDEN_ITEMS,
  allowedPathPrefixesFor,
  hiddenPathPrefixesFor,
  backFor,
  findTab,
  isPathAllowedFor,
  isTabRoot,
  navGroupsFor,
  resolveNav,
  surfaceFor,
  tabFor,
  tabsFor,
  type NavAudience
} from './nav';
import { normUrl } from './navigation/tab-stacks';

/**
 * Exhaustive checks of the nav and the route guard derived from it, over every audience shape the
 * client can be handed and every (app) route on disk with every query a nav rule reads.
 */

const CAPABILITIES: Capability[] = [
  'DownloadMusic',
  'TrackListening',
  'ManageOwnShares',
  'Administer'
];
const ROLES: (SessionRole | 'Owner' | undefined)[] = [
  'Admin',
  'Demo',
  'Member',
  'Owner',
  undefined
];

function powerset<T>(items: readonly T[]): T[][] {
  const sets: T[][] = [[]];
  for (const item of items) for (const set of [...sets]) sets.push([...set, item]);
  return sets;
}

/** 5 roles × 3 isAdmin × 17 capability shapes, plus null and undefined: 257 audiences. */
const AUDIENCES: NavAudience[] = [
  null,
  undefined,
  ...ROLES.flatMap((role) =>
    [true, false, undefined].flatMap((isAdmin) =>
      [undefined, ...powerset(CAPABILITIES)].map(
        (capabilities) => ({ role, isAdmin, capabilities }) as NavAudience
      )
    )
  )
];

/**
 * nav.ts reads an audience only through navGroupsFor and allowedPathPrefixesFor (nav.ts:461-469,
 * 510-513), i.e. through isAdmin and isDemo; tabsFor, rootTabOf, tabFor, backFor and the guard
 * read it through those two alone. So audiences with equal (navGroupsFor, tabsFor,
 * allowedPathPrefixesFor, hiddenPathPrefixesFor) behave identically everywhere, and the
 * per-URL checks run once per class. The first test proves the partition over all 257.
 */
function fingerprint(user: NavAudience): string {
  return JSON.stringify([
    navGroupsFor(user).map((g) => [g.id, g.items.map((i) => i.id)]),
    tabsFor(user).map((t) => t.id),
    allowedPathPrefixesFor(user),
    hiddenPathPrefixesFor(user)
  ]);
}

const CLASSES: NavAudience[] = [
  ...new Map(AUDIENCES.map((user) => [`${isAdmin(user)}|${isDemo(user)}`, user])).values()
];

const ROUTES_DIR = fileURLToPath(new URL('../routes/(app)', import.meta.url));

/** Every (app) route on disk, `[param]` segments filled with a sample value. */
function diskRoutes(dir = ROUTES_DIR, base = ''): string[] {
  const found: string[] = [];
  for (const name of readdirSync(dir)) {
    const full = join(dir, name);
    if (!statSync(full).isDirectory()) {
      if ((name === '+page.svelte' || name === '+page.ts') && !found.includes(base || '/'))
        found.push(base || '/');
      continue;
    }
    const segment = /^\[.+\]$/.test(name) ? '7' : name;
    found.push(...diskRoutes(full, `${base}/${segment}`));
  }
  return [...new Set(found)];
}

const ROUTES = diskRoutes();

/** Every query a nav rule branches on, plus blank and unknown values. */
const QUERIES = [
  '',
  '?album=A',
  '?artist=B',
  '?album=A&artist=B',
  '?artist=%20',
  '?view=source',
  '?artist=B&view=source',
  '?tab=review',
  '?tab=dupes',
  '?tab=artists',
  '?tab=albums',
  '?tab=ai',
  '?tab=bogus',
  '?song=1',
  '?tab=review&song=1',
  '?tab=dupes&group=3',
  '?playlist=p',
  '?link=l',
  '?link=l&view=revoked',
  '?f=mh-liked'
];

const u = (href: string) => new URL(href, 'https://musichoarder.test');

const URLS: URL[] = ROUTES.flatMap((route) =>
  QUERIES.flatMap((q) => [u(route + q), ...(route === '/' ? [] : [u(`${route}/${q}`)])])
);

const allowed = (url: URL, user: NavAudience) => isPathAllowedFor(url.pathname, user);
const show = (user: NavAudience) => JSON.stringify(user ?? null);

/** Follows Back from `url` until a page with none: each step allowed, new, and at most 7 long. */
function backChainFailures(url: URL, user: NavAudience): string[] {
  const at = `${show(user)} ${url.href}`;
  const seen = new Set<string>([normUrl(url)]);
  let here = url;
  for (let step = 0; step <= 6; step++) {
    const back = backFor(here, user);
    if (back === null) {
      const stuck = resolveNav(here) !== null && !isTabRoot(here, user);
      return stuck ? [`${at}: chain stops at ${here.href}, not a tab root`] : [];
    }
    const next = u(back.href);
    if (!allowed(next, user)) return [`${at}: Back to refused ${back.href}`];
    if (seen.has(normUrl(next))) return [`${at}: Back cycles at ${back.href}`];
    seen.add(normUrl(next));
    here = next;
  }
  return [`${at}: chain longer than 6`];
}

describe('the route guard and the nav it is derived from', () => {
  it('found the (app) routes on disk', () => {
    expect(ROUTES.length, 'route discovery found the (app) tree').toBeGreaterThan(25);
    expect(ROUTES).toContain('/track/7');
    expect(AUDIENCES.length).toBe(257);
  });

  it('partitions all 257 audiences into the isAdmin × isDemo classes the heavy checks enumerate', () => {
    const byClass = new Map(CLASSES.map((c) => [`${isAdmin(c)}|${isDemo(c)}`, fingerprint(c)]));
    const strays = AUDIENCES.filter(
      (user) => fingerprint(user) !== byClass.get(`${isAdmin(user)}|${isDemo(user)}`)
    );
    expect(strays.map(show), 'audiences that behave unlike their class representative').toEqual([]);
    expect(CLASSES.length).toBe(4);
  });

  it('never refuses APP_HOME, the page every refusal redirects to (no redirect loop)', () => {
    const refused = AUDIENCES.filter((user) => !isPathAllowedFor(APP_HOME, user));
    expect(
      refused.map(show),
      'audiences for which the guard refuses its own redirect target'
    ).toEqual([]);
  });

  it('allows every page an audience is shown: items, group pages, hubs and tab roots', () => {
    const failures: string[] = [];
    for (const user of AUDIENCES) {
      const groups = navGroupsFor(user);
      const hrefs = [
        ...groups.flatMap((g) => [g.href, g.hub, ...g.items.map((i) => i.href)]),
        ...tabsFor(user).map((t) => t.root)
      ];
      for (const href of hrefs) if (!allowed(u(href), user)) failures.push(`${show(user)} ${href}`);
      const groupIds = new Set(groups.map((g) => g.id));
      for (const tab of tabsFor(user)) {
        const owner = resolveNav(u(tab.root));
        if (!owner || !groupIds.has(owner.group.id))
          failures.push(`${show(user)} tab ${tab.id} roots outside the visible nav`);
      }
    }
    expect(failures, 'shown hrefs the guard refuses').toEqual([]);
  });

  it('leaves nothing allowed unreachable: every allowed route sits in a visible group, or is a named exception', () => {
    const failures: string[] = [];
    for (const user of AUDIENCES) {
      const visible = new Set(navGroupsFor(user).map((g) => g.id));
      for (const route of ROUTES) {
        if (!allowed(u(route), user)) continue;
        const match = resolveNav(u(route));
        const inVisibleGroup = match !== null && visible.has(match.group.id);
        if (!inVisibleGroup && route !== '/liked' && route !== '/settings')
          failures.push(`${show(user)} ${route} -> ${match?.group.id ?? 'no group'}`);
      }
    }
    expect(failures, 'allowed routes outside every visible group').toEqual([]);
  });

  it('refuses the demo exactly the hidden items, and nothing a visible item shares a path with', () => {
    const demo: NavAudience = { role: 'Demo', isAdmin: false, capabilities: [] };
    const visible = navGroupsFor(demo).flatMap((g) => g.items);
    const visiblePaths = new Set(visible.map((i) => i.href.split('?')[0]));
    for (const item of NAV_GROUPS.flatMap((g) => g.items)) {
      const path = item.href.split('?')[0];
      const expected = !DEMO_HIDDEN_ITEMS.has(item.id) || visiblePaths.has(path);
      expect(allowed(u(path), demo), `demo guard on ${item.id} (${path})`).toBe(expected);
    }
  });

  it('keeps every Back target of an allowed page allowed, never the page itself, and ends at a tab root', () => {
    const failures: string[] = [];
    for (const user of CLASSES)
      for (const url of URLS)
        if (allowed(url, user)) failures.push(...backChainFailures(url, user));
    expect(failures.slice(0, 20), `${failures.length} Back-chain failures`).toEqual([]);
  });

  it('files every allowed page under a tab the audience has, whatever tab is active', () => {
    const failures: string[] = [];
    const ids = [null, 'listen', 'inbox', 'overview', 'albums', 'chats', 'manage', 'nope'];
    for (const user of CLASSES) {
      const tabs = tabsFor(user);
      for (const url of URLS) {
        if (!allowed(url, user)) continue;
        for (const active of ids) {
          const tab = tabFor(url, user, active);
          if (tab !== null && !tabs.includes(tab))
            failures.push(`${show(user)} ${url.href} active=${active} -> foreign tab ${tab.id}`);
          if (isTabRoot(url, user) && tab !== tabFor(url, user, null))
            failures.push(`${show(user)} ${url.href}: a tab root moved with the active tab`);
        }
      }
      for (const tab of tabs) {
        if (!isTabRoot(u(tab.root), user))
          failures.push(`${show(user)} ${tab.id}: root is not a tab root`);
        if (tabFor(u(tab.root), user, null) !== tab)
          failures.push(`${show(user)} ${tab.id}: root files elsewhere`);
        if (findTab(tab.id) !== tab) failures.push(`${show(user)} ${tab.id}: findTab disagrees`);
      }
    }
    expect(failures.slice(0, 20), `${failures.length} tab filing failures`).toEqual([]);
  });

  it('keeps group ids and item ids disjoint and unique, which findTab relies on', () => {
    const ids = [
      ...NAV_GROUPS.map((g) => g.id),
      ...NAV_GROUPS.flatMap((g) => g.items.map((i) => i.id))
    ];
    expect(new Set(ids).size, 'group and item ids are one unique namespace').toBe(ids.length);
  });
});

/**
 * Whether a route's page paints the grouped background itself: its own file or the page component
 * it renders carries `bg-background-grouped`, or passes `grouped` to its PageToolbarV2.
 */
function paintsGrouped(route: string): boolean {
  const dir = join(
    ROUTES_DIR,
    ...route
      .split('/')
      .filter(Boolean)
      .map((s) => (s === '7' ? '[id]' : s))
  );
  const page = readFileSync(join(dir, '+page.svelte'), 'utf8');
  const sources = [page];
  const libRoot = fileURLToPath(new URL('.', import.meta.url));
  for (const m of page.matchAll(/from '#lib\/(components\/[^']+V2\.svelte)'/g)) {
    if (m[1].endsWith('PageToolbarV2.svelte')) continue;
    sources.push(readFileSync(join(libRoot, m[1]), 'utf8'));
  }
  return sources.some((src) => src.includes('bg-background-grouped') || toolbarGrouped(src));
}

function toolbarGrouped(src: string): boolean {
  for (const m of src.matchAll(/<PageToolbarV2\b/g)) {
    let depth = 0;
    let i = m.index + m[0].length;
    let attrs = '';
    for (; i < src.length; i++) {
      const c = src[i];
      if (c === '{') depth++;
      else if (c === '}') depth--;
      else if (c === '>' && depth === 0) break;
      attrs += depth === 0 ? c : ' ';
    }
    if (/\sgrouped(?=[\s/]|$)/.test(attrs)) return true;
  }
  return false;
}

function surfaceDisagreements(routes: string[]): string[] {
  const disagreements: string[] = [];
  for (const route of routes) {
    const painted = paintsGrouped(route) ? 'grouped' : 'plain';
    for (const compact of [true, false]) {
      const said = surfaceFor(u(route), compact);
      if (said !== painted)
        disagreements.push(
          `${route} compact=${compact}: surfaceFor=${said}, page paints ${painted}`
        );
    }
  }
  return disagreements;
}

/** The Send-to page, which paints `bg-background-grouped` (ChatShareTargetV2.svelte:93). */
const SHARE_TARGET = '/chats/share';
const STATIC_ROUTES = ROUTES.filter((r) => r !== '/liked' && !r.startsWith('/inbox'));

describe('surfaceFor agrees with what each page paints (static, outside the Inbox)', () => {
  it('reads the same surface the page paints, at both widths, on every other route', () => {
    expect(
      surfaceDisagreements(STATIC_ROUTES.filter((r) => r !== SHARE_TARGET)),
      'routes whose status-bar surface disagrees with their page'
    ).toEqual([]);
  });

  it.fails('counterexample: reads the Send-to page as grouped, as it paints', () => {
    expect(surfaceDisagreements([SHARE_TARGET])).toEqual([]);
  });

  it('pins the observed disagreement on the Send-to page', () => {
    expect(paintsGrouped(SHARE_TARGET)).toBe(true);
    expect(surfaceFor(u(SHARE_TARGET), true)).toBe('plain');
    expect(surfaceFor(u(SHARE_TARGET), false)).toBe('plain');
  });
});
