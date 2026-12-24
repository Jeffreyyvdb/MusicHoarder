// Checks the app's dropdown menus under the Glass theme (frontend/src/lib/glass/glass-menu.svelte.ts)
// on the probe page `vite dev` serves at /dev/glass-menu, in headless Chromium on SwiftShader's
// WebGL2. Four runs: the theme on, the theme off, the theme on without WebGL2, and the theme on
// under reduced motion.
//
//   cd frontend && bunx vite dev --port 5417
//   cd perf && node src/web/glass-menu-probe.ts http://127.0.0.1:5417 [screenshot dir]
//
// Prints one PASS/FAIL line per check and exits 1 when any fails. With the theme off it also writes
// each open menu's markup to the screenshot dir, to compare with a build before the theme. Runs under
// Node, like preview-checks.ts. Chromium: PERF_CHROMIUM, else Playwright's own.
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { chromium, type Browser, type Page } from 'playwright-core';

const base = (process.argv[2] ?? '').replace(/\/+$/, '');
const out = process.argv[3] ?? join(process.env.HOME ?? '.', '.cache/glass-menu-probe');
if (!/^https?:\/\//.test(base)) {
  console.error('Usage: node src/web/glass-menu-probe.ts <vite dev url> [screenshot dir]');
  process.exit(64);
}
mkdirSync(out, { recursive: true });

let failed = 0;
function check(name: string, ok: boolean, detail = ''): void {
  if (!ok) failed++;
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? `  — ${detail}` : ''}`);
}

const browser: Browser = await chromium.launch({
  ...(process.env.PERF_CHROMIUM ? { executablePath: process.env.PERF_CHROMIUM } : {}),
  args: [
    '--use-gl=angle',
    '--use-angle=swiftshader',
    '--enable-unsafe-swiftshader',
    '--ignore-gpu-blocklist'
  ]
});

type Run = 'on' | 'off' | 'no-webgl2' | 'reduced';

/** What the page keeps for the checks, put in place before any script of the app runs. */
type Probe = {
  painted: (canvas: Element | null | undefined) => boolean;
  shown: (el: Element | null) => boolean;
  close: string[];
};
declare global {
  interface Window {
    __probe: Probe;
  }
}

async function open(
  run: Run
): Promise<{ page: Page; errors: string[]; done: () => Promise<void> }> {
  const context = await browser.newContext({
    viewport: { width: 1100, height: 640 },
    reducedMotion: run === 'reduced' ? 'reduce' : 'no-preference'
  });
  await context.addInitScript(
    (on) => localStorage.setItem('mh:glass', on ? 'on' : 'off'),
    run !== 'off'
  );
  if (run === 'no-webgl2') {
    await context.addInitScript(() => {
      const getContext = HTMLCanvasElement.prototype.getContext;
      HTMLCanvasElement.prototype.getContext = function (
        this: HTMLCanvasElement,
        kind: string,
        ...rest: unknown[]
      ) {
        return kind === 'webgl2'
          ? null
          : (getContext as (...a: unknown[]) => unknown).call(this, kind, ...rest);
      } as typeof getContext;
    });
  }
  await context.addInitScript(() => {
    window.__probe = {
      painted: (canvas) => {
        if (!(canvas instanceof HTMLCanvasElement) || !canvas.width || !canvas.height) return false;
        const pixels = canvas
          .getContext('2d')
          ?.getImageData(0, 0, canvas.width, canvas.height).data;
        for (let i = 3; i < (pixels?.length ?? 0); i += 4) if (pixels?.[i]) return true;
        return false;
      },
      shown: (el) => !!el && parseFloat(getComputedStyle(el).opacity) > 0.98,
      close: []
    };
  });
  const page = await context.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(`pageerror: ${e.message.slice(0, 200)}`));
  page.on('console', (m) => {
    if (m.type() === 'error' && !/Failed to load resource/.test(m.text()))
      errors.push(m.text().slice(0, 200));
  });
  await page.goto(`${base}/dev/glass-menu`, { waitUntil: 'networkidle' });
  await page.waitForFunction(() => document.querySelector('[data-probe=trigger-a]'));
  return { page, errors, done: () => context.close() };
}

const until = (
  page: Page,
  fn: (arg: string) => unknown,
  arg: string,
  timeout = 15_000
): Promise<boolean> =>
  page
    .waitForFunction(fn, arg, { timeout })
    .then(() => true)
    .catch(() => false);

const content = (name: string) => `[data-probe=content-${name}]`;
const trigger = (name: string) => `[data-probe=trigger-${name}]`;
const gone = (page: Page, sel: string) => until(page, (s) => !document.querySelector(s), sel);
const isOpen = (page: Page, sel: string) =>
  until(page, (s) => document.querySelector(s)?.getAttribute('data-state') === 'open', sel);
/** Every item of an open menu has arrived (the queue is through). */
const arrived = (page: Page, sel: string) =>
  until(
    page,
    (s) => {
      const items = [...document.querySelectorAll(`${s} :is([role^=menuitem],[role=separator])`)];
      return items.length > 0 && items.every((el) => window.__probe.shown(el));
    },
    sel
  );
const focused = (page: Page) =>
  page.evaluate(() => document.activeElement?.textContent?.trim() ?? '');

/**
 * Records how a menu closes, in order: `ending` (bits-ui starts the close), whether the content is
 * then `held` (its own animation running, the one bits-ui waits on), `released` (the library
 * finishes its hold span: the glass is back in the trigger), `faded` (the content's own fade ran to
 * its end) and `left` (bits-ui unmounts the content).
 */
const recordClose = (page: Page, sel: string) =>
  page.evaluate((s) => {
    const el = document.querySelector(s)!;
    const log = (window.__probe.close = [] as string[]);
    const once = (word: string) => log.includes(word) || log.push(word);
    new MutationObserver(() => {
      if (!el.hasAttribute('data-ending-style') || log.length) return;
      once('ending');
      const own = el.getAnimations();
      once(own.some((a) => a.playState === 'running') ? 'held' : 'not held');
      if (el.hasAttribute('data-glass-off'))
        void Promise.all(own.map((a) => a.finished)).then(() => once('faded'));
    }).observe(el, { attributes: true, attributeFilter: ['data-ending-style'] });
    const hold = el.querySelector('[data-glass-hold]');
    const finish = Animation.prototype.finish;
    Animation.prototype.finish = function (this: Animation) {
      if (hold && (this.effect as KeyframeEffect | null)?.target === hold)
        once(el.isConnected ? 'released' : 'released too late');
      return finish.call(this);
    };
    new MutationObserver(() => {
      if (el.isConnected) return;
      once('left');
      Animation.prototype.finish = finish;
    }).observe(document.body, { childList: true, subtree: true });
  }, sel);
const closeOrder = (page: Page) => page.evaluate(() => window.__probe.close.join(', '));

const shot = (page: Page, run: Run, name: string) =>
  page.screenshot({ path: join(out, `${run}-${name}.png`) });

/** The trigger's canvases and glass marks: the anchor's is the one canvas a trigger may have. */
const triggerGlass = (page: Page, sel: string) =>
  page.evaluate((s) => {
    const el = document.querySelector(s)!;
    return {
      canvases: el.querySelectorAll(':scope > canvas').length,
      canvasFirst: el.firstElementChild?.tagName === 'CANVAS',
      anchor: el.hasAttribute('data-glass-anchor'),
      ready: el.hasAttribute('data-glass-ready'),
      painted: window.__probe.painted(el.firstElementChild)
    };
  }, sel);

// ── The theme on ─────────────────────────────────────────────────────────────────────────────────
{
  const run: Run = 'on';
  const { page, errors, done } = await open(run);
  check(
    `${run}: the Glass theme is on (<html data-mh-glass>)`,
    await page.evaluate(() => document.documentElement.hasAttribute('data-mh-glass'))
  );
  const A = content('a');
  const TA = trigger('a');

  await until(page, (s) => document.querySelector(s)?.hasAttribute('data-glass-ready'), TA);
  const a = await triggerGlass(page, TA);
  check(
    `${run} (a): the trigger is the popup's anchor, its one canvas first and painted`,
    a.anchor && a.ready && a.canvasFirst && a.canvases === 1 && a.painted,
    JSON.stringify(a)
  );
  await shot(page, run, 'a-trigger');

  await page.click(TA);
  const opened = await until(
    page,
    (s) => {
      const el = document.querySelector(s);
      return (
        !!el?.hasAttribute('data-open') &&
        !el.hasAttribute('data-glass-off') &&
        window.__probe.painted(el.firstElementChild)
      );
    },
    A
  );
  check(`${run} (b): the menu opens with glass painted on its popup canvas (first child)`, opened);
  const listed = await arrived(page, A);
  const b = await page.evaluate((s) => {
    const el = document.querySelector(s)!;
    return {
      queued: el.querySelectorAll('[data-glass-item]').length,
      places: [...el.querySelector('[data-glass-list]')!.children]
        .map((c) => (c as HTMLElement).style.getPropertyValue('--glass-i'))
        .join(',')
    };
  }, A);
  check(
    `${run} (b): every item arrives, checkbox, radio, label and separators queued with them`,
    listed && b.queued >= 7,
    JSON.stringify(b)
  );
  await shot(page, run, 'b-open');

  await recordClose(page, A);
  await page.keyboard.press('Escape');
  await gone(page, A);
  let order = await closeOrder(page);
  check(
    `${run} (c): Escape closes it once the glass is back in the trigger`,
    order === 'ending, held, released, left',
    order
  );
  check(
    `${run} (c): the trigger is glass again after the close`,
    await until(page, (s) => document.querySelector(s)!.hasAttribute('data-glass-ready'), TA)
  );

  await page.click(TA);
  await isOpen(page, A);
  await arrived(page, A);
  await recordClose(page, A);
  await page.click(`${A} [role=menuitem]:has-text("Duplicate")`);
  await gone(page, A);
  order = await closeOrder(page);
  const chosen = await page.textContent('[data-probe=chosen]');
  check(
    `${run} (c): choosing an item runs onSelect and closes in the same order`,
    order === 'ending, held, released, left' && chosen === 'Duplicate',
    `${order}; chosen=${chosen}`
  );

  await page.focus(TA);
  await page.keyboard.press('Enter');
  await isOpen(page, A);
  await arrived(page, A);
  // (Focus moves in on bits-ui's next frame, which a settling glass makes long in software GL.)
  await until(page, (s) => !!document.querySelector(s)?.contains(document.activeElement), A);
  const k0 = await focused(page);
  await page.keyboard.press('ArrowDown');
  const k1 = await focused(page);
  await page.keyboard.press('ArrowDown');
  const k2 = await focused(page);
  await page.keyboard.press('ArrowUp');
  const k3 = await focused(page);
  check(
    `${run} (d): arrow keys move the highlight`,
    k1 !== k0 && k2 !== k1 && k3 === k1,
    `${k0} ↓${k1} ↓${k2} ↑${k3}`
  );
  await page.keyboard.type('a');
  check(
    `${run} (d): typeahead "a" reaches Archive`,
    (await focused(page)) === 'Archive',
    await focused(page)
  );
  // (bits-ui's typeahead buffer clears after a second of quiet, on a page that software GL keeps busy)
  await page.waitForTimeout(2000);
  await page.keyboard.type('m');
  const tm = await focused(page);
  await page.keyboard.press('ArrowRight');
  const SUB = '[data-probe=sub-content]';
  const subOpen = await isOpen(page, SUB);
  await until(page, () => document.activeElement?.textContent?.trim() === 'Inbox', '');
  check(
    `${run} (d): typeahead "m", then ArrowRight opens the submenu with focus in it`,
    tm === 'Move to' && subOpen && (await focused(page)) === 'Inbox',
    `typeahead=${tm}, open=${subOpen}, focus=${await focused(page)}`
  );

  // (Its own fill goes on a 100 ms transition once the glass has drawn.)
  const subReady = await until(
    page,
    (s) => {
      const el = document.querySelector(s);
      return (
        !!el?.hasAttribute('data-glass-ready') &&
        window.__probe.painted(el.firstElementChild) &&
        getComputedStyle(el).backgroundColor === 'rgba(0, 0, 0, 0)'
      );
    },
    SUB
  );
  const sub = await page.evaluate(
    ([s, parent]) => {
      const el = document.querySelector(s!)!;
      const box = el.getBoundingClientRect();
      return {
        onTop: el.contains(
          document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2)
        ),
        canvasFirst: el.firstElementChild?.tagName === 'CANVAS',
        tone: el.getAttribute('data-glass-tone'),
        parentTone: document.querySelector(parent!)?.getAttribute('data-glass-tone'),
        background: getComputedStyle(el).backgroundColor,
        attrs: el
          .getAttributeNames()
          .filter((name) => name.startsWith('data-glass'))
          .join(' ')
      };
    },
    [SUB, A]
  );
  check(
    `${run} (3): the submenu is a glass card on top, painted, in the parent's tone, its own fill gone`,
    subReady &&
      sub.onTop &&
      sub.canvasFirst &&
      !!sub.tone &&
      sub.tone === sub.parentTone &&
      sub.background === 'rgba(0, 0, 0, 0)',
    JSON.stringify({ subReady, ...sub })
  );
  await shot(page, run, 'd-submenu');
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Enter');
  await gone(page, A);
  check(
    `${run} (d): Enter on a submenu item selects it and closes the menu`,
    (await page.textContent('[data-probe=sub]')) === 'Library'
  );

  await until(page, (s) => document.querySelector(s)!.hasAttribute('data-glass-ready'), TA);
  await page.click(TA);
  await isOpen(page, A);
  await arrived(page, A);
  await page.click(`${A} [role=menuitemcheckbox]`);
  await gone(page, A);
  check(
    `${run} (d): the checkbox item toggles`,
    (await page.textContent('[data-probe=hidden]')) === 'true'
  );
  await page.click(TA);
  await isOpen(page, A);
  await arrived(page, A);
  await page.click(`${A} [role=menuitemradio]:has-text("Sort by date")`);
  await gone(page, A);
  check(
    `${run} (d): the radio item selects`,
    (await page.textContent('[data-probe=sort]')) === 'date'
  );
  await page.click(TA);
  await isOpen(page, A);
  await page.keyboard.press('Escape');
  check(`${run} (d): Escape closes`, await gone(page, A));
  check(
    `${run} (d): focus returns to the trigger`,
    await page.evaluate((s) => document.activeElement === document.querySelector(s), TA)
  );

  for (const variant of ['outline', 'gray']) {
    const T = trigger(variant);
    const C = content(variant);
    await until(page, (s) => document.querySelector(s)?.hasAttribute('data-glass-ready'), T);
    const t = await triggerGlass(page, T);
    check(
      `${run} (1): a ${variant} Button trigger has one canvas, the anchor's`,
      t.canvases === 1 && t.anchor && t.ready && t.painted,
      JSON.stringify(t)
    );
    await page.click(T);
    const ok = await until(
      page,
      (s) => window.__probe.painted(document.querySelector(s)?.firstElementChild),
      C
    );
    await arrived(page, C);
    const after = await triggerGlass(page, T);
    check(
      `${run} (1): its menu opens out of it, still one canvas`,
      ok && after.canvases === 1,
      JSON.stringify(after)
    );
    await shot(page, run, `1-${variant}-open`);
    await page.keyboard.press('Escape');
    await gone(page, C);
  }

  // A ghost trigger keeps its own look at rest: its glass shows only while its menu is out.
  const bare = (sel: string) =>
    page.evaluate((s) => {
      const el = document.querySelector(s)!;
      const canvas = el.querySelector(':scope > canvas');
      return {
        host: el.hasAttribute('data-glass-host'),
        anchor: el.hasAttribute('data-glass-anchor'),
        glass: canvas ? Number(getComputedStyle(canvas).opacity) : -1,
        painted: window.__probe.painted(canvas)
      };
    }, sel);
  const TI = trigger('icon');
  await page.hover(TI);
  const hoverFill = await until(
    page,
    (s) => getComputedStyle(document.querySelector(s)!).backgroundColor !== 'rgba(0, 0, 0, 0)',
    TI
  );
  const rest = await bare(TI);
  check(
    `${run} (2): a ghost icon trigger is the anchor but shows no glass at rest, and keeps its hover fill`,
    rest.anchor && !rest.host && rest.glass === 0 && hoverFill,
    JSON.stringify({ ...rest, hoverFill })
  );
  await page.click(TI);
  await arrived(page, content('icon'));
  const shown = await until(
    page,
    (s) => {
      const canvas = document.querySelector(`${s} > canvas`);
      return !!canvas && getComputedStyle(canvas).opacity === '1' && window.__probe.painted(canvas);
    },
    TI
  );
  check(
    `${run} (2): while its menu is out, its glass shows and carries the list`,
    shown,
    JSON.stringify(await bare(TI))
  );
  await shot(page, run, '2-icon-open');
  await page.keyboard.press('Escape');
  await gone(page, content('icon'));
  await page.mouse.move(1000, 600);
  const back = await until(
    page,
    (s) => getComputedStyle(document.querySelector(`${s} > canvas`)!).opacity === '0',
    TI
  );
  check(
    `${run} (2): once the menu is gone, the ghost trigger is plain again`,
    back,
    JSON.stringify(await bare(TI))
  );

  await scrolls(page, run);
  await detached(page, run);
  check(`${run} (e): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}

/** A menu capped by the room on screen (RowActionMenuShell's, 24 actions) scrolls to its last item. */
async function scrolls(page: Page, run: Run): Promise<void> {
  const T = trigger('row');
  await page.click(T);
  const C = '[data-slot=dropdown-menu-content]';
  await isOpen(page, C);
  // (The list only scrolls once every item has arrived: until then the library clips it.)
  await arrived(page, C);
  await until(page, (s) => !document.querySelector(s)!.hasAttribute('data-glass-arriving'), C);
  const scroller = await page.evaluate((s) => {
    const el = document.querySelector(s)!;
    const list = el.querySelector('[data-glass-list]') ?? el;
    const box = el.getBoundingClientRect();
    return {
      scrollable: list.scrollHeight > list.clientHeight + 1,
      onScreen: box.top >= 0 && box.bottom <= innerHeight
    };
  }, C);
  const list = `${C} [data-glass-list], ${C}:not([data-glass-popup])`;
  await page.hover(`${C} [role=menuitem]`);
  await page.mouse.wheel(0, 200);
  const wheeled = await until(page, (s) => document.querySelector(s)!.scrollTop > 0, list);
  await page.keyboard.press('End');
  const last = await until(
    page,
    (s) => {
      const item = [...document.querySelectorAll(`${s} [role=menuitem]`)].at(-1)!;
      const box = item.getBoundingClientRect();
      const port = (document.querySelector(`${s} [data-glass-list]`) ??
        document.querySelector(s))!.getBoundingClientRect();
      return (
        document.activeElement === item &&
        box.top >= port.top - 1 &&
        box.bottom <= port.bottom + 1 &&
        window.__probe.shown(item)
      );
    },
    C
  );
  check(
    `${run} (4): a height-capped menu stays on screen and scrolls (wheel, then End to its last item)`,
    scroller.scrollable && scroller.onScreen && wheeled && last,
    JSON.stringify({ ...scroller, wheeled, last })
  );
  await shot(page, run, '4-scrolled');
  await page.keyboard.press('Escape');
  await gone(page, C);
}

/** A menu opened at a point from a hidden trigger has no trigger to swell out of: it is a glass card. */
async function detached(page: Page, run: Run): Promise<void> {
  const D = content('detached');
  await page.click('[data-probe=open-detached]');
  const card = await until(
    page,
    (s) => {
      const el = document.querySelector(s);
      const canvas = el?.firstElementChild;
      if (!el?.hasAttribute('data-glass-ready') || !(canvas instanceof HTMLCanvasElement))
        return false;
      const box = canvas.getBoundingClientRect();
      return (
        box.width > el.getBoundingClientRect().width &&
        box.height > 0 &&
        window.__probe.painted(canvas)
      );
    },
    D
  );
  const marks = await page.evaluate(
    (s) =>
      document
        .querySelector(s)
        ?.getAttributeNames()
        .filter((name) => name.startsWith('data-glass')),
    D
  );
  check(
    `${run} (6): a menu opened at a point from a hidden trigger is a painted glass card around its items`,
    card,
    JSON.stringify(marks)
  );
  await shot(page, run, '6-detached');
  await page.keyboard.press('Escape');
  check(`${run} (6): Escape closes it`, await gone(page, D));
}

// ── The theme off ────────────────────────────────────────────────────────────────────────────────
{
  const run: Run = 'off';
  const { page, errors, done } = await open(run);
  check(
    `${run}: the Glass theme is off`,
    !(await page.evaluate(() => document.documentElement.hasAttribute('data-mh-glass')))
  );
  const marks = (sel: string) =>
    page.evaluate((s) => {
      const el = document.querySelector(s)!;
      return [el, ...el.querySelectorAll('*')].flatMap((n) => [
        ...(n.tagName === 'CANVAS' ? ['<canvas>'] : []),
        ...n.getAttributeNames().filter((a) => /^data-(mh-)?glass/.test(a))
      ]);
    }, sel);
  for (const name of ['a', 'outline', 'gray', 'icon']) {
    await page.click(trigger(name));
    await isOpen(page, content(name));
    await page.waitForTimeout(300);
    const found = [...(await marks(trigger(name))), ...(await marks(content(name)))];
    const html = await page.evaluate(
      ([t, c]) =>
        [
          document.querySelector(t!)!.outerHTML,
          document.querySelector(c!)!.outerHTML.replaceAll('><', '>\n<')
        ].join('\n'),
      [trigger(name), content(name)]
    );
    writeFileSync(join(out, `off-${name}.html`), `${html}\n`);
    check(
      `${run} (f): menu ${name} carries no glass (no canvas, no data-glass marks)`,
      found.length === 0,
      found.join(' ')
    );
    await page.keyboard.press('Escape');
    await gone(page, content(name));
  }
  await scrolls(page, run);
  check(`${run} (e): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}

// ── The theme on, without WebGL2 ─────────────────────────────────────────────────────────────────
{
  const run: Run = 'no-webgl2';
  const { page, errors, done } = await open(run);
  const A = content('a');
  await page.click(trigger('a'));
  await isOpen(page, A);
  const own = await page.evaluate((s) => {
    const el = document.querySelector(s)!;
    const style = getComputedStyle(el);
    return {
      glass: el.hasAttribute('data-glass-menu') || !!el.querySelector('canvas'),
      backdrop: style.backdropFilter,
      background: style.backgroundColor
    };
  }, A);
  check(
    `${run} (5): the menu opens in the app's own look, as with the theme off (no glass, no frost)`,
    !own.glass && own.backdrop === 'none' && own.background === 'rgb(255, 255, 255)',
    JSON.stringify(own)
  );
  await shot(page, run, 'open');
  await page.keyboard.press('Escape');
  check(`${run} (5): Escape closes it`, await gone(page, A));
  const t = await triggerGlass(page, trigger('outline'));
  check(
    `${run} (5): a Button trigger keeps its own look, with no glass on it`,
    !t.anchor && !t.ready && !t.painted,
    JSON.stringify(t)
  );
  await page.click(trigger('a'));
  await isOpen(page, A);
  await page.click(`${A} [role=menuitem]:has-text("Rename")`);
  await gone(page, A);
  check(
    `${run} (5): choosing an item works`,
    (await page.textContent('[data-probe=chosen]')) === 'Rename'
  );
  await scrolls(page, run);
  check(`${run} (e): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}

// ── The theme on, under reduced motion ───────────────────────────────────────────────────────────
{
  const run: Run = 'reduced';
  const { page, errors, done } = await open(run);
  const A = content('a');
  const TA = trigger('a');
  await until(page, (s) => document.querySelector(s)?.hasAttribute('data-glass-ready'), TA);
  await page.click(TA);
  const opened = (await isOpen(page, A)) && (await arrived(page, A));
  check(`${run} (5): the menu opens and every item shows`, opened);
  await shot(page, run, 'open');
  await page.keyboard.press('Escape');
  check(`${run} (5): Escape closes it`, await gone(page, A));
  check(
    `${run} (5): focus returns to the trigger`,
    await page.evaluate((s) => document.activeElement === document.querySelector(s), TA)
  );
  await page.click(TA);
  await isOpen(page, A);
  await arrived(page, A);
  await page.click(`${A} [role=menuitem]:has-text("Archive")`);
  check(
    `${run} (5): choosing an item runs it and closes`,
    (await gone(page, A)) && (await page.textContent('[data-probe=chosen]')) === 'Archive'
  );
  check(`${run} (e): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}

await browser.close();
console.log(failed ? `\n${failed} FAILED` : '\nALL PASSED');
process.exit(failed ? 1 : 0);
