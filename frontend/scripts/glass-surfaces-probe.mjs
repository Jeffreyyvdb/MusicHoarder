#!/usr/bin/env node
// Drives headless Chromium over the Liquid Glass theme's surfaces and prints one PASS/FAIL line per
// assertion (exit 1 on any FAIL). Needs a running app on a signed-in API: the throwaway-stack
// recipe is in the agent memory note e2e-without-perf-stack; any stack with a few dozen songs does.
//
//   PROBE_URL=http://127.0.0.1:5173 PROBE_COOKIES=<file> node scripts/glass-surfaces-probe.mjs
//   … --capture-baseline   write the theme-off DOM of every surface instead of comparing it
//   … --off-only          run only the theme-off assertions (what the starting commit must still match)
//   … --only <scenario>    run one scenario (name from SCENARIOS)
//
// PROBE_URL      the running dev server (default http://127.0.0.1:5173). Dev only: the fixture
//                route is installed under src/routes for the run and removed again.
// PROBE_COOKIES  a file with one `name=value` session cookie per line; without it the signed-in
//                scenarios are skipped.
// PROBE_OUT      where screenshots and the baseline go (default ~/.cache/mh-glass-surfaces).
// PROBE_PLAYWRIGHT / PROBE_CHROMIUM  paths to playwright-core's index.mjs and a Chromium binary.
//
// Three runs per scenario, each in its own browser context:
//   theme on        every surface gets data-glass-host and data-glass-ready, its canvas is its
//                   first child with painted pixels, and the page throws nothing;
//   theme off       nothing has data-glass-host, and each surface's outerHTML is the one in the
//                   baseline, captured from the code before the theme touched the surface;
//   theme on, no WebGL2   nothing is ready, and every surface keeps its CSS look.

import { existsSync, mkdirSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

const frontend = resolve(import.meta.dirname, '..');
const url = process.env.PROBE_URL ?? 'http://127.0.0.1:5173';
const out = process.env.PROBE_OUT ?? join(homedir(), '.cache/mh-glass-surfaces');
const baselinePath = join(out, 'baseline.json');
const capture = process.argv.includes('--capture-baseline');
const offOnly = capture || process.argv.includes('--off-only');
const only = process.argv.includes('--only')
  ? process.argv[process.argv.indexOf('--only') + 1]
  : null;
const cookieFile = process.env.PROBE_COOKIES;
const fixtureDir = join(frontend, 'src/routes/glass-surfaces-fixture');
mkdirSync(out, { recursive: true });

async function loadChromium() {
  const candidates = [
    process.env.PROBE_PLAYWRIGHT,
    'playwright-core',
    join(frontend, '../perf/node_modules/playwright-core/index.mjs')
  ].filter(Boolean);
  for (const candidate of candidates) {
    try {
      const specifier = candidate.startsWith('/') ? pathToFileURL(candidate).href : candidate;
      return (await import(specifier)).chromium;
    } catch {
      // Try the next place playwright-core may be.
    }
  }
  throw new Error('playwright-core not found: set PROBE_PLAYWRIGHT to its index.mjs.');
}

function browserPath(chromium) {
  if (process.env.PROBE_CHROMIUM) return process.env.PROBE_CHROMIUM;
  if (existsSync(chromium.executablePath())) return chromium.executablePath();
  const cache = join(homedir(), '.cache/ms-playwright');
  const shell = readdirSync(cache)
    .filter((dir) => dir.startsWith('chromium_headless_shell-'))
    .toSorted()
    .at(-1);
  if (!shell) throw new Error('No Chromium found: set PROBE_CHROMIUM.');
  return join(cache, shell, 'chrome-headless-shell-linux64/chrome-headless-shell');
}

const cookies = cookieFile
  ? readFileSync(cookieFile, 'utf8')
      .split('\n')
      .map((line) => line.trim().split(/=(.*)/s))
      .filter(([, value]) => value)
      .map(([name, value]) => ({ name, value, url }))
  : [];

let failed = 0;
function check(ok, name, detail = '') {
  if (!ok) failed++;
  console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${detail ? ` (${detail})` : ''}`);
}

const DESKTOP = [1440, 900];
const PHONE = [390, 844];

async function play(page) {
  await page.getByRole('button', { name: 'Play', exact: true }).first().click();
  await page.waitForSelector('[data-mh-mini], [aria-label="Now playing"]');
  await page.waitForTimeout(1200);
}

async function openNowPlaying(page) {
  await play(page);
  await page.locator('[data-mh-np-opener]:visible').first().click();
  await page.getByRole('button', { name: 'Queue', exact: true }).click();
  await page.waitForSelector('[data-queue-handle]', { timeout: 15_000 });
  await page.waitForTimeout(800);
}

async function dragQueueRow(page) {
  const handle = page.locator('[data-queue-handle]').first();
  await handle.scrollIntoViewIfNeeded();
  let box = await handle.boundingBox();
  for (let settled = 0; settled < 3;) {
    await page.waitForTimeout(200);
    const next = await handle.boundingBox();
    settled = next.x === box.x && next.y === box.y ? settled + 1 : 0;
    box = next;
  }
  const x = box.x + box.width / 2;
  const y = box.y + box.height / 2;
  await page.mouse.move(x, y);
  await page.mouse.down();
  await page.mouse.move(x, y + 30, { steps: 5 });
  await page.waitForSelector('ol li.backdrop-blur-xl');
}

/**
 * A surface is one element (or the first few of a kind) a component draws. `look` is how it looks
 * without glass: the probe asserts it is still there when WebGL2 is not. A surface with `action`
 * needs the page in a state (a drag, an open menu) that the scenario's steps get it into.
 */
const SCENARIOS = [
  {
    name: 'desktop-tracks',
    path: '/tracks',
    size: DESKTOP,
    surfaces: [
      { name: 'sidebar', selector: '[data-slot="sidebar-inner"]', cssOnly: true },
      { name: 'toolbar', selector: 'header[data-mh-navbar]', cssOnly: true }
    ]
  },
  {
    name: 'desktop-playing',
    path: '/tracks',
    size: DESKTOP,
    steps: play,
    surfaces: [{ name: 'mini-player-wide', selector: '[data-mh-mini="wide"]' }]
  },
  {
    name: 'desktop-queue',
    path: '/tracks',
    size: DESKTOP,
    steps: async (page) => {
      await openNowPlaying(page);
      await dragQueueRow(page);
    },
    surfaces: [{ name: 'queue-row-dragged', selector: 'ol li.backdrop-blur-xl' }]
  },
  {
    name: 'desktop-settings',
    path: '/settings',
    size: DESKTOP,
    surfaces: [
      {
        name: 'grouped-list',
        selector: '[data-slot="grouped-list-content"]',
        count: 3,
        cssOnly: true
      }
    ]
  },
  {
    name: 'phone-tracks',
    path: '/tracks',
    size: PHONE,
    surfaces: [
      { name: 'tab-bar', selector: '[data-mh-tabbar]' },
      { name: 'tab-bar-search', selector: '[data-mh-tabbar-search]' },
      { name: 'back-button', selector: 'a.mh-chrome[aria-label^="Back to"]' },
      { name: 'toolbar-items', selector: '.nav-items.mh-chrome' }
    ]
  },
  {
    name: 'phone-library',
    path: '/library',
    size: PHONE,
    surfaces: [{ name: 'account-button', selector: 'button[aria-haspopup="dialog"].mh-chrome' }]
  },
  {
    name: 'phone-playing',
    path: '/tracks',
    size: PHONE,
    steps: play,
    surfaces: [{ name: 'mini-player-compact', selector: '[aria-label="Now playing"]' }]
  },
  {
    name: 'desktop-restore-pill',
    path: '/tracks',
    size: DESKTOP,
    steps: async (page) => {
      await play(page);
      await page
        .locator('[data-mh-mini="wide"]')
        .getByRole('button', { name: 'Hide player' })
        .click();
      await page.waitForTimeout(1200);
    },
    surfaces: [{ name: 'restore-pill-wide', selector: '[data-mh-mini-restore="wide"]' }]
  },
  {
    name: 'fixture',
    path: '/glass-surfaces-fixture',
    size: PHONE,
    signedIn: false,
    surfaces: [
      { name: 'badge', selector: '[data-fixture="badges"] [data-slot="badge"]', count: 3 },
      { name: 'tile-card-action', selector: '[data-fixture="tile-card"] button' },
      { name: 'lyrics-retry', selector: '[data-fixture="lyrics-overlay"] button' },
      { name: 'decision-bar', selector: '[role="toolbar"][aria-label="Review decision"]' }
    ]
  },
  {
    name: 'fixture-tooltip',
    path: '/glass-surfaces-fixture',
    size: PHONE,
    signedIn: false,
    steps: async (page) => {
      await page.getByText('Trigger', { exact: true }).hover();
      await page.waitForSelector('[data-slot="tooltip-content"]');
      await page.waitForTimeout(800);
    },
    surfaces: [{ name: 'tooltip', selector: '[data-slot="tooltip-content"]' }]
  }
];

const NO_WEBGL2 = () => {
  const original = HTMLCanvasElement.prototype.getContext;
  HTMLCanvasElement.prototype.getContext = function getContext(type, ...rest) {
    if (type === 'webgl2' || type === 'webgl' || type === 'experimental-webgl') return null;
    return original.call(this, type, ...rest);
  };
};

/**
 * Numbers that move with time, ids minted per page load, and the device picker (it appears while another
 * session of the same account is live, which the probe's own earlier pages cause) say nothing about the
 * markup under test. Svelte's empty anchor comments go too, since they come and go with that picker.
 */
const normalise = (html) =>
  html
    .replaceAll(/<button[^>]*aria-label="Devices"[\s\S]*?<\/button>/g, '')
    .replaceAll('<!---->', '')
    .replaceAll(/>\s+</g, '><')
    .replaceAll(/\bbits-[\w-]+/g, 'bits-ID')
    .replaceAll(/\bs-[\w-]{6,}\b/g, 's-ID')
    .replaceAll(/aria-valuenow="[^"]*"/g, 'aria-valuenow=""')
    .replaceAll(/aria-valuetext="[^"]*"/g, 'aria-valuetext=""')
    .replaceAll(' mh-cover-fade-in', '')
    .replaceAll(/scaleX\([^)]*\)/g, 'scaleX()')
    .replaceAll(/left: [\d.]+%/g, 'left: %');

async function openScenario(browser, scenario, { glass, webgl2 }) {
  const context = await browser.newContext({
    viewport: { width: scenario.size[0], height: scenario.size[1] }
  });
  if (scenario.signedIn !== false) await context.addCookies(cookies);
  if (glass) await context.addInitScript(() => localStorage.setItem('mh:glass', 'on'));
  if (!webgl2) await context.addInitScript(NO_WEBGL2);
  const page = await context.newPage();
  const errors = [];
  page.on('pageerror', (error) => errors.push(String(error)));
  await page.goto(url + scenario.path, { waitUntil: 'networkidle' });
  await page.waitForTimeout(1500);
  await scenario.steps?.(page);
  return { context, page, errors };
}

async function elements(page, surface) {
  const locator = page.locator(surface.selector);
  await locator.first().waitFor({ state: 'attached', timeout: 15_000 });
  return Math.min(await locator.count(), surface.count ?? 1);
}

async function shoot(page, surface, suffix) {
  const box = await page.locator(surface.selector).first().boundingBox();
  if (!box) return;
  const viewport = page.viewportSize();
  const pad = 48;
  const x = Math.max(0, box.x - pad);
  const y = Math.max(0, box.y - pad);
  const clip = {
    x,
    y,
    width: Math.min(viewport.width - x, box.width + 2 * pad),
    height: Math.min(viewport.height - y, box.height + 2 * pad)
  };
  await page.screenshot({ path: join(out, `${surface.name}-${suffix}.png`), clip });
}

const readGlass = (element) => {
  const canvas = element.querySelector(':scope > canvas');
  let painted = false;
  if (canvas?.width && canvas.height) {
    const pixels = canvas.getContext('2d').getImageData(0, 0, canvas.width, canvas.height).data;
    for (let i = 3; i < pixels.length; i += 4) {
      if (pixels[i]) {
        painted = true;
        break;
      }
    }
  }
  return {
    host: element.hasAttribute('data-glass-host'),
    ready: element.hasAttribute('data-glass-ready'),
    canvasFirst: element.firstElementChild?.tagName === 'CANVAS',
    painted
  };
};

async function themeOn(browser, scenario) {
  const { context, page, errors } = await openScenario(browser, scenario, {
    glass: true,
    webgl2: true
  });
  for (const surface of scenario.surfaces) {
    let total = 0;
    try {
      total = await elements(page, surface);
    } catch {
      check(false, `${surface.name}: theme on: the surface is on the page`);
      continue;
    }
    if (surface.cssOnly) {
      const styled = await page.locator(surface.selector).evaluateAll((elements) =>
        elements.every((element) => {
          const style = getComputedStyle(element);
          return (
            !element.matches('[data-glass-host]') &&
            !element.querySelector(':scope > canvas') &&
            (style.backdropFilter !== 'none' || style.backgroundColor !== 'rgba(0, 0, 0, 0)')
          );
        })
      );
      check(styled, `${surface.name}: theme on: CSS surface without a lens`);
      await shoot(page, surface, 'on');
      continue;
    }
    const states = [];
    for (let i = 0; i < total; i++) {
      const handle = await page.locator(surface.selector).nth(i).elementHandle();
      await handle.scrollIntoViewIfNeeded();
      await page
        .waitForFunction((element) => element.hasAttribute('data-glass-ready'), handle, {
          timeout: 20_000
        })
        .catch(() => undefined);
      await page.waitForTimeout(400);
      states.push(await handle.evaluate(readGlass));
    }
    const label = `${surface.name} (${total})`;
    check(
      states.every((s) => s.host),
      `${label}: theme on: has data-glass-host`
    );
    check(
      states.every((s) => s.ready),
      `${label}: theme on: gets data-glass-ready`
    );
    check(
      states.every((s) => s.canvasFirst),
      `${label}: theme on: canvas is the first child`
    );
    check(
      states.every((s) => s.painted),
      `${label}: theme on: canvas has painted pixels`
    );
    await shoot(page, surface, 'on');
  }
  check(
    errors.length === 0,
    `${scenario.name}: theme on: no page errors`,
    errors.join(' | ').slice(0, 300)
  );
  await context.close();
}

async function themeOff(browser, scenario, baseline) {
  const { context, page, errors } = await openScenario(browser, scenario, {
    glass: false,
    webgl2: true
  });
  const hosts = await page.locator('[data-glass-host]').count();
  check(
    hosts === 0,
    `${scenario.name}: theme off: no element has data-glass-host`,
    `${hosts} found`
  );
  for (const surface of scenario.surfaces) {
    const key = `${scenario.name}/${surface.name}`;
    let html;
    try {
      const total = await elements(page, surface);
      html = [];
      for (let i = 0; i < total; i++) {
        html.push(
          normalise(
            await page
              .locator(surface.selector)
              .nth(i)
              .evaluate((element) => element.outerHTML)
          )
        );
      }
    } catch {
      check(false, `${surface.name}: theme off: the surface is on the page`);
      continue;
    }
    if (capture) {
      baseline[key] = html;
      console.log(`CAPTURED ${key} (${html.length} element${html.length === 1 ? '' : 's'})`);
    } else {
      const same = JSON.stringify(html) === JSON.stringify(baseline[key]?.map(normalise));
      check(
        same,
        `${surface.name}: theme off: outerHTML matches the starting commit`,
        same ? '' : key
      );
      if (!same)
        writeFileSync(
          join(out, `${surface.name}-theme-off.diff.json`),
          JSON.stringify({ now: html, before: baseline[key]?.map(normalise) }, null, 1)
        );
    }
    await shoot(page, surface, 'off');
  }
  check(
    errors.length === 0,
    `${scenario.name}: theme off: no page errors`,
    errors.join(' | ').slice(0, 300)
  );
  await context.close();
}

async function withoutWebgl2(browser, scenario) {
  const { context, page, errors } = await openScenario(browser, scenario, {
    glass: true,
    webgl2: false
  });
  await page.waitForTimeout(1500);
  const ready = await page.locator('[data-glass-ready]').count();
  check(
    ready === 0,
    `${scenario.name}: no WebGL2: no element has data-glass-ready`,
    `${ready} found`
  );
  for (const surface of scenario.surfaces) {
    let total = 0;
    try {
      total = await elements(page, surface);
    } catch {
      check(false, `${surface.name}: no WebGL2: the surface is on the page`);
      continue;
    }
    const looks = [];
    for (let i = 0; i < total; i++) {
      looks.push(
        await page
          .locator(surface.selector)
          .nth(i)
          .evaluate((element) => {
            const style = getComputedStyle(element);
            const color = style.backgroundColor.match(/[\d.]+/g) ?? [];
            const alpha = color.length === 4 ? Number(color[3]) : color.length === 3 ? 1 : 0;
            const blur = style.backdropFilter !== 'none' && style.backdropFilter !== '';
            return {
              alpha,
              blur,
              background: style.backgroundColor,
              backdropFilter: style.backdropFilter
            };
          })
      );
    }
    check(
      looks.every((look) => look.alpha > 0 || look.blur),
      `${surface.name} (${total}): no WebGL2: keeps its CSS look`,
      JSON.stringify(looks[0])
    );
  }
  check(
    errors.length === 0,
    `${scenario.name}: no WebGL2: no page errors`,
    errors.join(' | ').slice(0, 300)
  );
  await context.close();
}

/** The glass of a bar over a scrolling list has to be redrawn as the list moves under it. */
async function scrollsUnderGlass(browser) {
  const { context, page, errors } = await openScenario(browser, SCENARIOS[1], {
    glass: true,
    webgl2: true
  });
  const bar = page.locator('[data-mh-mini="wide"][data-glass-ready]');
  await bar.waitFor({ timeout: 20_000 });
  const frame = () =>
    bar.evaluate((element) => element.querySelector(':scope > canvas').toDataURL());
  const before = await frame();
  const wheel = page.locator('[data-slot="scroll-area"]:has(header[data-mh-navbar])').first();
  const box = await wheel.boundingBox();
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.wheel(0, 700);
  await page.waitForTimeout(1500);
  const after = await frame();
  const stillReady = await bar.evaluate((element) => element.hasAttribute('data-glass-ready'));
  check(stillReady, 'scroll: the MiniPlayer keeps its glass while the list scrolls under it');
  check(before !== after, 'scroll: the MiniPlayer glass is redrawn from what scrolled under it');
  check(errors.length === 0, 'scroll: no page errors', errors.join(' | ').slice(0, 300));
  await context.close();
}

/**
 * A tab bar stands still while the pages change behind it: it has to show the page that is there
 * now. And on every page the glass sits on its host: a rule meant for the host's own children (the
 * margin between a toolbar's items) once moved the canvas 12px aside.
 */
async function followsNavigation(browser) {
  const scenario = SCENARIOS.find(({ name }) => name === 'phone-tracks');
  const { context, page, errors } = await openScenario(browser, scenario, {
    glass: true,
    webgl2: true
  });
  await page.locator('[data-mh-tabbar][data-glass-ready]').waitFor({ timeout: 20_000 });
  await page.getByRole('button', { name: 'Play', exact: true }).first().waitFor();
  await page.waitForTimeout(1500);
  const redder = (wanted) =>
    page
      .waitForFunction(
        (want) => {
          const canvas = document.querySelector('[data-mh-tabbar] > canvas');
          const context2d = canvas.getContext('2d');
          // Above the middle: the dev server's data switch lies behind the lower half.
          const at = [canvas.width >> 1, Math.round(canvas.height * 0.35)];
          const [r, g] = context2d.getImageData(...at, 1, 1).data;
          return r > g + 40 === want;
        },
        wanted,
        { timeout: 15_000 }
      )
      .then(
        () => true,
        () => false
      );
  await page.evaluate(() => {
    const block = document.createElement('div');
    block.style.cssText = 'position:absolute;inset:0;z-index:1;background:#e00000';
    document.querySelector('main').firstElementChild.append(block);
  });
  check(await redder(true), 'navigation: the tab bar shows what came in behind it');
  for (const path of ['/library', '/artists', '/playlists', '/settings']) {
    await page.evaluate((href) => {
      const link = document.createElement('a');
      link.href = href;
      document.body.append(link);
      link.click();
      link.remove();
    }, path);
    await page.waitForURL(`**${path}`);
    if (path === '/library')
      check(await redder(false), 'navigation: the tab bar drops the colours of the page before');
    await page.waitForTimeout(1500);
    const off = await page.evaluate(() =>
      [...document.querySelectorAll('[data-glass-host][data-glass-ready] > canvas')].flatMap(
        (canvas) => {
          const host = canvas.parentElement.getBoundingClientRect();
          const glass = canvas.getBoundingClientRect();
          const aside = glass.x + glass.width / 2 - host.x - host.width / 2;
          return Math.abs(aside) > 2
            ? [`${canvas.parentElement.className.slice(0, 40)}: ${aside}`]
            : [];
        }
      )
    );
    check(off.length === 0, `navigation: ${path}: every glass sits on its host`, off.join(' | '));
  }
  check(errors.length === 0, 'navigation: no page errors', errors.join(' | ').slice(0, 300));
  await context.close();
}

/**
 * Copies the fixture in as a route and waits until a browser renders this copy. The dev server can
 * answer with the one it compiled for the last run for a moment after the file changes, and it
 * reloads its route manifest as the route appears.
 */
async function installFixture(browser) {
  const stamp = String(Date.now());
  const source = readFileSync(join(import.meta.dirname, 'glass-surfaces-fixture.svelte'), 'utf8');
  mkdirSync(fixtureDir, { recursive: true });
  writeFileSync(join(fixtureDir, '+page.svelte'), source.replace('__STAMP__', stamp));
  const page = await browser.newPage();
  try {
    for (let attempt = 0; attempt < 20; attempt++) {
      await page
        .goto(`${url}/glass-surfaces-fixture`, { waitUntil: 'networkidle' })
        .catch(() => undefined);
      if (await page.locator(`[data-fixture-stamp="${stamp}"]`).count()) return;
      await page.waitForTimeout(1000);
    }
  } finally {
    await page.close();
  }
  throw new Error('The dev server did not serve the fixture route.');
}

async function main() {
  const chromium = await loadChromium();
  const browser = await chromium.launch({
    executablePath: browserPath(chromium),
    args: [
      '--use-gl=angle',
      '--use-angle=swiftshader',
      '--enable-unsafe-swiftshader',
      '--ignore-gpu-blocklist'
    ]
  });
  const baseline = existsSync(baselinePath) ? JSON.parse(readFileSync(baselinePath, 'utf8')) : {};
  if (!capture && Object.keys(baseline).length === 0) {
    console.log('No baseline: run with --capture-baseline on the starting commit first.');
    await browser.close();
    return 2;
  }

  mkdirSync(fixtureDir, { recursive: true });
  try {
    await installFixture(browser);
    for (const scenario of SCENARIOS) {
      if (only && scenario.name !== only) continue;
      if (scenario.signedIn !== false && cookies.length === 0) {
        console.log(`SKIP ${scenario.name}: no PROBE_COOKIES`);
        continue;
      }
      if (!offOnly) await themeOn(browser, scenario);
      await themeOff(browser, scenario, baseline);
      if (!offOnly) await withoutWebgl2(browser, scenario);
    }
    if (!offOnly && (!only || only === 'desktop-tracks') && cookies.length > 0)
      await scrollsUnderGlass(browser);
    if (!offOnly && (!only || only === 'phone-tracks') && cookies.length > 0)
      await followsNavigation(browser);
  } finally {
    rmSync(fixtureDir, { recursive: true, force: true });
    await browser.close();
    if (capture) writeFileSync(baselinePath, JSON.stringify(baseline, null, 1));
  }
  return failed === 0 ? 0 : 1;
}

// oxlint-disable-next-line unicorn/prefer-top-level-await -- node/no-top-level-await bans the alternative
main().then(
  (code) => process.exit(code),
  (error) => {
    console.error(error);
    process.exit(1);
  }
);
