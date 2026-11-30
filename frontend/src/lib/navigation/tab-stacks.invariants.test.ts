import { describe, expect, it } from 'vitest';
import {
  isPathAllowedFor,
  isTabRoot,
  tabFor,
  tabsFor,
  type NavAudience,
  type NavTab
} from '#lib/nav.ts';
import {
  EMPTY_TAB_MEMORY,
  backTargetFor,
  decideBack,
  hrefForTab,
  normUrl,
  parseTabMemory,
  reduceTabStacks,
  resetTabStack,
  serializeTabMemory,
  type TabMemoryState
} from './tab-stacks';

/**
 * Explicit-state BFS over the real tab-stack reducer. The store glue is transcribed:
 * - select (tab-memory.svelte.ts:339-368): re-tap inside the active tab resets it and goes to the
 *   root; otherwise goes to hrefForTab; either way a 'link' navigation forced onto the tab;
 * - goBack (tab-memory.svelte.ts:310-331): 'history' lands as a popstate on the target, else as a
 *   replacing goto to it.
 * Plus raw navigations of every type to every URL in a per-audience set that covers each tab root,
 * a drill-in per Listen list, an Inbox detail, a shared destination and an unowned page.
 */

const base = 'https://musichoarder.test';
const u = (href: string) => new URL(href, base);

type Audience = { name: string; user: NavAudience; urls: string[] };

const AUDIENCES: Audience[] = [
  {
    name: 'admin',
    user: { role: 'Admin', isAdmin: true, capabilities: [] },
    urls: [
      '/overview',
      '/library?album=A',
      '/library?artist=B',
      '/track/7',
      '/settings',
      '/inbox',
      '/inbox?tab=review&song=1',
      '/manage',
      '/pipeline',
      '/chats/7'
    ]
  },
  {
    name: 'member',
    user: { role: 'Member', isAdmin: false, capabilities: [] },
    urls: [
      '/overview',
      '/library',
      '/library?album=A',
      '/artists',
      '/library?artist=B',
      '/track/7',
      '/settings',
      '/chats',
      '/playlists/7'
    ]
  }
];

const NAV_TYPES = ['link', 'popstate', 'enter', 'replace'] as const;

type World = { memory: TabMemoryState; here: string };
type Action =
  | { kind: 'nav'; type: (typeof NAV_TYPES)[number]; url: string }
  | { kind: 'select'; tab: NavTab }
  | { kind: 'back' };

function navigate(
  world: World,
  type: string,
  to: string,
  user: NavAudience,
  replace: boolean,
  tabId: string | null = null
): World {
  const memory = reduceTabStacks(
    world.memory,
    { type, from: world.here, to },
    { user, replace, tabId }
  );
  return { memory, here: normUrl(to) };
}

function step(world: World, action: Action, user: NavAudience): World {
  if (action.kind === 'nav') {
    const replace = action.type === 'replace';
    return navigate(world, replace ? 'goto' : action.type, action.url, user, replace);
  }
  if (action.kind === 'select') {
    const tab = action.tab;
    const active = world.memory.activeTabId ?? tabFor(u(world.here), user)?.id ?? null;
    const here = tabFor(u(world.here), user, active);
    if (tab.id === active && here?.id === tab.id && isTabRoot(u(world.here), user)) return world;
    const popToRoot = tab.id === active && here?.id === tab.id;
    const memory = popToRoot ? resetTabStack(world.memory, tab) : world.memory;
    const href = popToRoot ? tab.root : hrefForTab(memory, tab);
    return navigate(
      { memory: { ...memory, activeTabId: tab.id }, here: world.here },
      'link',
      href,
      user,
      false,
      tab.id
    );
  }
  const target = backTargetFor(world.memory, u(world.here), user);
  if (!target) return world;
  return decideBack(world.memory.lastNav, u(world.here), target.href) === 'history'
    ? navigate(world, 'popstate', target.href, user, false)
    : navigate(world, 'goto', target.href, user, true);
}

function actionsFor(a: Audience): Action[] {
  return [
    ...NAV_TYPES.flatMap((type) => a.urls.map((url): Action => ({ kind: 'nav', type, url }))),
    ...tabsFor(a.user).map((tab): Action => ({ kind: 'select', tab })),
    { kind: 'back' }
  ];
}

const label = (a: Action) =>
  a.kind === 'nav' ? `${a.type} ${a.url}` : a.kind === 'select' ? `tap ${a.tab.id}` : 'back';

const memo = new Map<string, boolean>();
function cached(key: string, compute: () => boolean): boolean {
  let value = memo.get(key);
  if (value === undefined) memo.set(key, (value = compute()));
  return value;
}
const allowedFor = (url: string, a: Audience) =>
  cached(`a|${a.name}|${url}`, () => isPathAllowedFor(u(url).pathname, a.user));
const rootFor = (url: string, a: Audience) =>
  cached(`r|${a.name}|${url}`, () => isTabRoot(u(url), a.user));

/** Properties every reachable world must have. */
function stateViolations(world: World, a: Audience): string[] {
  const out: string[] = [];
  for (const [id, stack] of Object.entries(world.memory.stacks)) {
    if (stack.length === 0 || stack.length > 30) out.push(`${id}: length ${stack.length}`);
    stack.forEach((entry, i) => {
      if (!allowedFor(entry.url, a)) out.push(`${id}[${i}] ${entry.url} is refused by the guard`);
      if (i > 0 && rootFor(entry.url, a))
        out.push(`${id}[${i}] tab root ${entry.url} above the bottom`);
      if (i > 0 && stack[i - 1].url === entry.url)
        out.push(`${id}[${i}] ${entry.url} twice in a row`);
    });
  }
  const round = parseTabMemory(serializeTabMemory(world.memory));
  if (
    JSON.stringify(round?.stacks) !== JSON.stringify(world.memory.stacks) ||
    round?.activeTabId !== world.memory.activeTabId
  )
    out.push('persistence round trip changed the stacks');
  const back = backTargetFor(world.memory, u(world.here), a.user);
  if (back && normUrl(back.href) === world.here) out.push(`Back from ${world.here} goes to itself`);
  if (back && !allowedFor(normUrl(back.href), a)) out.push(`Back from ${world.here} is refused`);
  return out;
}

/** Properties of one transition. */
function transitionViolations(before: World, action: Action, after: World, a: Audience): string[] {
  const out: string[] = [];
  const changed = Object.keys({ ...before.memory.stacks, ...after.memory.stacks }).filter(
    (id) => before.memory.stacks[id] !== after.memory.stacks[id]
  );
  if (changed.length > 1) out.push(`changed ${changed.length} stacks: ${changed.join(',')}`);
  if (action.kind === 'select' && changed.some((id) => id !== action.tab.id))
    out.push(`tapping ${action.tab.id} changed ${changed.join(',')}`);
  if (action.kind === 'nav' && action.type === 'replace') {
    for (const id of changed) {
      const was = before.memory.stacks[id]?.length ?? 0;
      if ((after.memory.stacks[id]?.length ?? 0) > Math.max(1, was))
        out.push(`replace grew ${id} from ${was}`);
    }
  }
  if (action.kind === 'select') {
    const active = before.memory.activeTabId ?? tabFor(u(before.here), a.user)?.id ?? null;
    const inside =
      active === action.tab.id && tabFor(u(before.here), a.user, active)?.id === action.tab.id;
    if (inside) {
      const stack = after.memory.stacks[action.tab.id] ?? [];
      if (stack.length !== 1 || stack[0].url !== normUrl(action.tab.root))
        out.push(`re-tap left ${action.tab.id} at [${stack.map((e) => e.url).join(' ')}]`);
    }
    if (after.memory.activeTabId !== action.tab.id)
      out.push(`tap ${action.tab.id} left ${after.memory.activeTabId} active`);
  }
  return out;
}

function explore(a: Audience, depth: number): { states: number; failures: string[] } {
  const actions = actionsFor(a);
  const start: World[] = a.urls.map((url) =>
    navigate({ memory: EMPTY_TAB_MEMORY, here: '/' }, 'enter', url, a.user, false)
  );
  const key = (w: World) => JSON.stringify([w.memory, w.here]);
  const seen = new Set(start.map(key));
  let frontier = start.map((w) => ({ w, path: [`enter ${w.here}`] }));
  const failures: string[] = [];
  for (const { w, path } of frontier)
    for (const v of stateViolations(w, a)) failures.push(`${path.join(' → ')}: ${v}`);
  for (let d = 0; d < depth && failures.length === 0; d++) {
    const next: typeof frontier = [];
    for (const { w, path } of frontier) {
      for (const action of actions) {
        const after = step(w, action, a.user);
        const trail = [...path, label(action)];
        for (const v of transitionViolations(w, action, after, a))
          failures.push(`${trail.join(' → ')}: ${v}`);
        const k = key(after);
        if (seen.has(k)) continue;
        seen.add(k);
        for (const v of stateViolations(after, a)) failures.push(`${trail.join(' → ')}: ${v}`);
        next.push({ w: after, path: trail });
      }
    }
    frontier = next;
  }
  return { states: seen.size, failures };
}

const DEPTH = Number(import.meta.env.TAB_STACKS_DEPTH ?? 2);

describe(`tab stacks, BFS to depth ${DEPTH} over every action`, () => {
  for (const a of AUDIENCES) {
    it(`keeps the stack invariants for the ${a.name}`, () => {
      const { states, failures } = explore(a, DEPTH);
      if (import.meta.env.TAB_STACKS_DEPTH)
        console.info(`${a.name}: ${states} states at depth ${DEPTH}`);
      expect(states).toBeGreaterThan(50);
      expect(failures.slice(0, 5), `${failures.length} violations in ${states} states`).toEqual([]);
    });
  }
});

/**
 * The cap (tab-stacks.ts:136-141) keeps stack[0] and the newest 29. A stack that began at a deep
 * link (not a tab root) can hold its bottom page again higher up, and the cap then puts the two
 * next to each other.
 */
describe('the depth cap on a stack begun from a deep link', () => {
  const admin = AUDIENCES[0].user;
  const album = '/library?album=A';
  const artist = '/library?artist=B';
  function capped(): World {
    let world = navigate({ memory: EMPTY_TAB_MEMORY, here: '/' }, 'enter', album, admin, false);
    for (let i = 0; i < 30; i++)
      world = navigate(world, 'link', i % 2 === 0 ? artist : album, admin, false);
    for (let i = 0; i < 28; i++) world = step(world, { kind: 'back' }, admin);
    return world;
  }

  it.fails('counterexample: never puts one page twice in a row, so Back always moves', () => {
    expect(stateViolations(capped(), AUDIENCES[0])).toEqual([]);
  });

  it('pins the observed stack: Back from the album targets the album', () => {
    const world = capped();
    expect(world.memory.stacks.listen.map((e) => e.url)).toEqual([album, album]);
    expect(world.here).toBe(album);
    expect(backTargetFor(world.memory, u(world.here), admin)?.href).toBe(album);
  });
});
