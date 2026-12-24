// Checks the app's overlays under the Glass theme (frontend/src/lib/glass/glass-overlay.svelte.ts):
// dialogs, alert dialogs, bottom sheets, toasts and the command palette, on the probe page `vite dev`
// serves at /dev/glass-overlays, in headless Chromium on SwiftShader's WebGL2. Four runs: the theme
// on, the theme off, the theme on without WebGL2, and the theme on under reduced motion.
//
//   cd frontend && bunx vite dev --port 5433
//   cd perf && node src/web/glass-overlays-probe.ts http://127.0.0.1:5433 [out dir] [baseline dir]
//
// Prints one PASS/FAIL line per check, INFO lines with the frame cost of opening and closing each
// overlay over the scrolled page, and exits 1 when any check fails. With the theme off it writes each
// open overlay's markup to the out dir; given a baseline dir (the same files written by a build before
// the theme), it compares them. PROBE_RUNS=off,on,... runs only those. Runs under Node, like
// preview-checks.ts. Chromium: PERF_CHROMIUM, else Playwright's own.
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { chromium, type Browser, type BrowserContext, type Page } from 'playwright-core';
import { withoutComments } from './glass-markup.ts';

const base = (process.argv[2] ?? '').replace(/\/+$/, '');
const out = process.argv[3] ?? join(process.env.HOME ?? '.', '.cache/glass-overlays');
const baseline = process.argv[4];
if (!/^https?:\/\//.test(base)) {
  console.error(
    'Usage: node src/web/glass-overlays-probe.ts <vite dev url> [out dir] [baseline dir]'
  );
  process.exit(64);
}
mkdirSync(out, { recursive: true });

type Run = 'on' | 'off' | 'no-webgl2' | 'reduced';
const runs = (process.env.PROBE_RUNS ?? 'on,off,no-webgl2,reduced').split(',') as Run[];

let failed = 0;
function check(name: string, ok: boolean, detail = ''): void {
  if (!ok) failed++;
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? `  — ${detail}` : ''}`);
}
const info = (line: string) => console.log(`INFO  ${line}`);

const browser: Browser = await chromium.launch({
  ...(process.env.PERF_CHROMIUM ? { executablePath: process.env.PERF_CHROMIUM } : {}),
  args: [
    '--use-gl=angle',
    '--use-angle=swiftshader',
    '--enable-unsafe-swiftshader',
    '--ignore-gpu-blocklist'
  ]
});

/** What the page keeps for the checks, put in place before any script of the app runs. */
type OverlayProbe = {
  painted: (canvas: Element | null | undefined) => boolean;
  shown: (el: Element | null) => boolean;
  close: string[];
  frames: number[] | null;
  measures: number;
  rafs: number;
  draws: number;
  images: number;
  /** Every WebGL2 context that has drawn. */
  gls: Set<WebGL2RenderingContext>;
};
declare global {
  interface Window {
    __overlays: OverlayProbe;
  }
}

const DESKTOP = { width: 1100, height: 700 };
const PHONE = { width: 390, height: 844 };

async function open(
  run: Run,
  phone = false,
  dark = false
): Promise<{ page: Page; context: BrowserContext; errors: string[]; done: () => Promise<void> }> {
  const context = await browser.newContext({
    viewport: phone ? PHONE : DESKTOP,
    colorScheme: dark ? 'dark' : 'light',
    ...(phone ? { isMobile: true, hasTouch: true, deviceScaleFactor: 2 } : {}),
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
    window.__overlays = {
      painted: (canvas) => {
        if (!(canvas instanceof HTMLCanvasElement) || !canvas.width || !canvas.height) return false;
        const pixels = canvas
          .getContext('2d')
          ?.getImageData(0, 0, canvas.width, canvas.height).data;
        for (let i = 3; i < (pixels?.length ?? 0); i += 4) if (pixels?.[i]) return true;
        return false;
      },
      shown: (el) => !!el && parseFloat(getComputedStyle(el).opacity) > 0.98,
      close: [],
      frames: null,
      measures: 0,
      rafs: 0,
      draws: 0,
      images: 0,
      gls: new Set()
    };
    // What the glass costs whatever the GPU: its WebGL draw calls, and the page's pictures it takes
    // (each one draws the page's images that lie under the glass into a canvas).
    for (const name of ['drawArrays', 'drawElements'] as const) {
      const draw = WebGL2RenderingContext.prototype[name] as (...a: unknown[]) => void;
      (WebGL2RenderingContext.prototype[name] as unknown) = function (
        this: WebGL2RenderingContext,
        ...a: unknown[]
      ) {
        window.__overlays.draws++;
        window.__overlays.gls.add(this);
        return draw.apply(this, a);
      };
    }
    const drawImage = CanvasRenderingContext2D.prototype.drawImage as (...a: unknown[]) => void;
    (CanvasRenderingContext2D.prototype.drawImage as unknown) = function (
      this: CanvasRenderingContext2D,
      source: unknown,
      ...a: unknown[]
    ) {
      if (source instanceof HTMLImageElement) window.__overlays.images++;
      return drawImage.call(this, source, ...a);
    };
    document.addEventListener('glass-measure', () => window.__overlays.measures++, {
      capture: true
    });
    const raf = window.requestAnimationFrame;
    window.requestAnimationFrame = (cb) => {
      window.__overlays.rafs++;
      return raf.call(window, cb);
    };
  });
  const page = await context.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(`pageerror: ${e.message.slice(0, 200)}`));
  page.on('console', (m) => {
    if (m.type() === 'error' && !/Failed to load resource|\/api\//.test(m.text()))
      errors.push(m.text().slice(0, 200));
  });
  await page.goto(`${base}/dev/glass-overlays`, { waitUntil: 'networkidle' });
  await page.waitForFunction(() => document.querySelectorAll('img').length > 10);
  return { page, context, errors, done: () => context.close() };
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

const probe = (name: string) => `[data-probe=${name}]`;
const PALETTE = '[data-slot=dialog-content]:has([data-slot=command])';
const TOAST = '[data-sonner-toast]';
const gone = (page: Page, sel: string) => until(page, (s) => !document.querySelector(s), sel);
const isOpen = (page: Page, sel: string) =>
  until(page, (s) => document.querySelector(s)?.getAttribute('data-state') === 'open', sel);
/** The pane is liquid glass: its canvas first and painted, its own fill gone. */
const glassReady = (page: Page, sel: string) =>
  until(
    page,
    (s) => {
      const el = document.querySelector(s);
      return (
        !!el?.hasAttribute('data-glass-ready') &&
        window.__overlays.painted(el.firstElementChild) &&
        getComputedStyle(el).backgroundColor === 'rgba(0, 0, 0, 0)'
      );
    },
    sel
  );
const shot = (page: Page, run: Run, name: string) =>
  page.screenshot({ path: join(out, `${run}-${name}.png`) });

/** Records how an overlay closes: `ending` (bits-ui starts the close), `held` if its own animation then runs, and `left` (unmounted). */
const recordClose = (page: Page, sel: string) =>
  page.evaluate((s) => {
    const el = document.querySelector(s)!;
    const log = (window.__overlays.close = [] as string[]);
    const once = (word: string) => log.includes(word) || log.push(word);
    new MutationObserver(() => {
      if (!el.hasAttribute('data-ending-style') && el.getAttribute('data-state') !== 'closed')
        return;
      if (log.length) return;
      once('ending');
      requestAnimationFrame(() =>
        once(el.getAnimations().some((a) => a.playState === 'running') ? 'held' : 'not held')
      );
    }).observe(el, { attributes: true, attributeFilter: ['data-ending-style', 'data-state'] });
    new MutationObserver((_, observer) => {
      if (el.isConnected) return;
      once('left');
      observer.disconnect();
    }).observe(document.body, { childList: true, subtree: true });
  }, sel);
const closeOrder = (page: Page) =>
  until(page, () => window.__overlays.close.includes('left'), '').then(() =>
    page.evaluate(() => window.__overlays.close.join(', '))
  );

/**
 * Frame times while `act` opens or closes something, until `settled`: the longest frame and how many
 * ran past 50 ms. Then the GPU work the step left queued, drained so the next step does not pay for
 * it: SwiftShader runs draws on its own threads and nothing in a frame waits for them, so a phone
 * sheet dragged down leaves about half a minute of them for whatever reads pixels next.
 */
async function frames(
  page: Page,
  act: () => Promise<unknown>,
  settled: () => Promise<unknown>
): Promise<string> {
  await page.evaluate(() => {
    window.__overlays.draws = window.__overlays.images = 0;
    const times: number[] = (window.__overlays.frames = []);
    const tick = (t: number) => {
      if (window.__overlays.frames !== times) return;
      times.push(t);
      requestAnimationFrame(tick);
    };
    requestAnimationFrame(tick);
  });
  await act();
  await settled();
  await page.waitForTimeout(400);
  const { times, draws, images } = await page.evaluate(() => {
    const t = window.__overlays.frames ?? [];
    window.__overlays.frames = null;
    return { times: t, draws: window.__overlays.draws, images: window.__overlays.images };
  });
  const queued = await page.evaluate(() => {
    const start = performance.now();
    for (const gl of window.__overlays.gls)
      gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, new Uint8Array(4));
    return performance.now() - start;
  });
  const gaps = times.slice(1).map((t, i) => t - times[i]!);
  const max = Math.max(0, ...gaps);
  const long = gaps.filter((g) => g > 50).length;
  return `${gaps.length} frames, longest ${max.toFixed(0)} ms, ${long} over 50 ms; ${draws} WebGL draws, ${images} page images pictured; then ${queued.toFixed(0)} ms of its GPU work still queued`;
}

/** Every element under `sel` with its glass marks: a canvas or a data-glass / data-mh-glass attribute. */
const marks = (page: Page, sel: string) =>
  page.evaluate((s) => {
    const el = document.querySelector(s);
    if (!el) return ['(missing)'];
    return [el, ...el.querySelectorAll('*')].flatMap((n) => [
      ...(n.tagName === 'CANVAS' ? ['<canvas>'] : []),
      ...n.getAttributeNames().filter((a) => /^data-(mh-)?glass/.test(a))
    ]);
  }, sel);

/** An overlay's markup, with its portal's overlay sibling, one tag a line; Svelte's comment anchors kept apart. */
const markup = (page: Page, sel: string) =>
  page.evaluate((s) => {
    const el = document.querySelector(s)!;
    const overlay = el.previousElementSibling?.matches('[data-slot$=overlay]')
      ? el.previousElementSibling.outerHTML
      : '';
    return `${overlay}\n${el.outerHTML}`.replaceAll('><', '>\n<');
  }, sel);

const strip = (text: string) =>
  withoutComments(text)
    .split('\n')
    .map((line) => line.trim())
    .filter(Boolean)
    .join('\n');

function compare(name: string, html: string): void {
  writeFileSync(join(out, `off-${name}.html`), `${html}\n`);
  if (!baseline) return;
  const file = join(baseline, `off-${name}.html`);
  if (!existsSync(file))
    return check(`off (f): ${name} markup matches the baseline`, false, `no ${file}`);
  const was = readFileSync(file, 'utf8');
  const same = strip(was) === strip(html);
  let at = '';
  if (!same) {
    const a = strip(was).split('\n');
    const b = strip(html).split('\n');
    const i = a.findIndex((line, n) => line !== b[n]);
    at = `first difference at line ${i + 1}: ${JSON.stringify(a[i]?.slice(0, 160))} vs ${JSON.stringify(b[i]?.slice(0, 160))}`;
  }
  check(`off (f): ${name} markup matches the baseline (comment anchors aside)`, same, at);
  if (same && was.trim() !== html.trim())
    info(`off: ${name} differs from the baseline only in Svelte comment anchors`);
}

/** A pane's glass and its parts: a canvas first and painted, the pane left out of the page's picture, its own fill gone. */
const pane = (page: Page, sel: string) =>
  page.evaluate((s) => {
    const el = document.querySelector(s)!;
    const overlay = el.previousElementSibling?.matches('[data-slot$=overlay]')
      ? el.previousElementSibling
      : null;
    return {
      ready: el.hasAttribute('data-glass-ready'),
      painted: window.__overlays.painted(el.firstElementChild),
      canvases: el.querySelectorAll(':scope > canvas').length,
      skip: el.hasAttribute('data-glass-skip'),
      dimSkipped: overlay ? overlay.hasAttribute('data-glass-skip') : null,
      overflow: getComputedStyle(el).overflow,
      fill: getComputedStyle(el).backgroundColor,
      tone: el.getAttribute('data-glass-tone')
    };
  }, sel);

/** Opens a pane from its trigger over the page scrolled down, with the frame cost of opening and closing it. */
async function openPane(
  page: Page,
  run: Run,
  name: string,
  trigger: string,
  sel: string
): Promise<boolean> {
  await page.evaluate(() => scrollTo(0, 400));
  await page.waitForTimeout(200);
  let ready = false;
  // (A click in script: Playwright's own would scroll the trigger, at the top of the page, back into view.)
  const opening = await frames(
    page,
    () =>
      page.$eval(trigger, (el) => {
        (el as HTMLElement).focus({ preventScroll: true });
        (el as HTMLElement).click();
      }),
    async () => {
      await isOpen(page, sel);
      ready = run === 'on' ? await glassReady(page, sel) : true;
    }
  );
  info(
    `${run}: ${name} opens over the page scrolled to ${await page.evaluate(() => scrollY)} px: ${opening}`
  );
  return ready;
}
async function closePane(
  page: Page,
  run: Run,
  name: string,
  sel: string,
  act: () => Promise<unknown>
): Promise<string> {
  await recordClose(page, sel);
  const closing = await frames(page, act, () => gone(page, sel));
  info(`${run}: ${name} closes: ${closing}`);
  return closeOrder(page);
}

/** Dialog, long dialog, alert and palette: the checks every run makes. */
async function panes(page: Page, run: Run): Promise<void> {
  const glassy = run !== 'off';
  // Dialog: a field and its buttons, Escape and Command-Period.
  const D = probe('dialog');
  const opened = await openPane(page, run, 'dialog', probe('open-dialog'), D);
  const d = await pane(page, D);
  if (run === 'on')
    check(
      `${run} (a): the dialog is a glass pane (canvas first and painted, fill gone, overflow visible, pane and dim left out of the picture)`,
      opened && d.canvases === 1 && d.skip && d.dimSkipped === true && d.overflow === 'visible',
      JSON.stringify(d)
    );
  if (run === 'no-webgl2')
    check(
      `${run} (a): the dialog keeps its own look`,
      !d.ready && d.fill !== 'rgba(0, 0, 0, 0)',
      JSON.stringify(d)
    );
  await shot(page, run, 'a-dialog');
  await until(page, (s) => !!document.querySelector(s)?.contains(document.activeElement), D);
  await page.fill(probe('dialog-input'), 'Road trip');
  let order = await closePane(page, run, 'dialog', D, () => page.click(probe('dialog-save')));
  check(
    `${run} (a): typing and Save work, and bits-ui waits for the pane's own close animation`,
    (await page.textContent(probe('saved'))) === 'Road trip' &&
      order === (run === 'reduced' ? order : 'ending, held, left'),
    order
  );
  check(
    `${run} (a): focus returns to the trigger`,
    await until(
      page,
      (s) => document.activeElement === document.querySelector(s),
      probe('open-dialog')
    )
  );
  await page.click(probe('open-dialog'));
  await isOpen(page, D);
  await until(page, (s) => !!document.querySelector(s)?.contains(document.activeElement), D);
  await page.keyboard.press('Escape');
  check(`${run} (a): Escape closes it`, await gone(page, D));
  if (glassy) {
    await page.click(probe('open-dialog'));
    await isOpen(page, D);
    await until(page, (s) => !!document.querySelector(s)?.contains(document.activeElement), D);
    await page.keyboard.press('Meta+Period');
    const cancelled = await gone(page, D);
    check(`${run} (a): Command-Period cancels it`, cancelled);
    if (!cancelled) await page.keyboard.press('Escape').then(() => gone(page, D));
  }

  // A dialog longer than the screen: the body scrolls, the pane and its glass stay put.
  const L = probe('long');
  await openPane(page, run, 'long dialog', probe('open-long'), L);
  const before = await page.evaluate(
    (s) => document.querySelector(s)!.firstElementChild!.getBoundingClientRect().top,
    L
  );
  await page.hover(`${L} [data-probe=long-line]`);
  let scrolled = false;
  const scrolling = await frames(
    page,
    async () => {
      for (let i = 0; i < 30; i++) {
        await page.mouse.wheel(0, 100);
        await page.evaluate(() => new Promise(requestAnimationFrame));
      }
    },
    async () =>
      (scrolled = await until(
        page,
        (s) => {
          const last = [...document.querySelectorAll(`${s} [data-probe=long-line]`)]
            .at(-1)!
            .getBoundingClientRect();
          const box = document.querySelector(s)!.getBoundingClientRect();
          return last.bottom <= box.bottom + 1 && last.top >= box.top;
        },
        L
      ))
  );
  info(`${run}: a long dialog's body scrolls to its last line: ${scrolling}`);
  if (glassy)
    check(
      `${run} (b): scrolling the body draws no glass: nothing behind the pane changed`,
      / 0 WebGL draws, 0 page images/.test(scrolling),
      scrolling
    );
  const after = await page.evaluate(
    (s) => document.querySelector(s)!.firstElementChild!.getBoundingClientRect().top,
    L
  );
  const scroller = await page.evaluate((s) => {
    const el = document.querySelector(s)!;
    const body = el.querySelector('[data-slot=dialog-body]');
    return {
      body: !!body,
      bodyScrolled: (body?.scrollTop ?? 0) > 0,
      paneScrolled: el.scrollTop > 0
    };
  }, L);
  if (glassy)
    check(
      `${run} (b): a long dialog scrolls in its body to the last line, the pane and its canvas stay put`,
      scrolled &&
        scroller.body &&
        scroller.bodyScrolled &&
        !scroller.paneScrolled &&
        before === after,
      JSON.stringify({ scrolled, ...scroller, before, after })
    );
  else
    check(
      `${run} (b): a long dialog scrolls to its last line`,
      scrolled,
      JSON.stringify({ scrolled, ...scroller })
    );
  await shot(page, run, 'b-long');
  await page.keyboard.press('Escape');
  await gone(page, L);

  // Alert: Cancel, the action, a press outside does nothing, Escape.
  const A = probe('alert');
  const alertReady = await openPane(page, run, 'alert', probe('open-alert'), A);
  const a = await pane(page, A);
  if (run === 'on')
    check(
      `${run} (c): the alert is a glass pane`,
      alertReady && a.canvases === 1 && a.skip && a.dimSkipped === true && a.overflow === 'visible',
      JSON.stringify(a)
    );
  if (run === 'no-webgl2')
    check(
      `${run} (c): the alert keeps its own look`,
      !a.ready && a.fill !== 'rgba(0, 0, 0, 0)',
      JSON.stringify(a)
    );
  await shot(page, run, 'c-alert');
  await page.mouse.click(20, 20);
  await page.waitForTimeout(300);
  check(
    `${run} (c): a press outside the alert leaves it open`,
    await page.evaluate((s) => !!document.querySelector(s), A)
  );
  order = await closePane(page, run, 'alert', A, () => page.click(probe('alert-cancel')));
  check(
    `${run} (c): Cancel closes it, the close animation awaited`,
    (await page.textContent(probe('confirmed'))) === '' &&
      order === (run === 'reduced' ? order : 'ending, held, left'),
    order
  );
  await page.click(probe('open-alert'));
  await isOpen(page, A);
  await page.click(probe('alert-action'));
  check(
    `${run} (c): the action runs and closes it`,
    (await gone(page, A)) && (await page.textContent(probe('confirmed'))) === 'deleted'
  );
  await page.click(probe('open-alert'));
  await isOpen(page, A);
  await page.keyboard.press('Escape');
  check(`${run} (c): Escape closes it`, await gone(page, A));

  // The command palette: typing filters, the list scrolls inside the pane. (On a short window: the
  // probe page has no library, so the list is short.)
  const P = PALETTE;
  await openPane(page, run, 'palette', probe('open-palette'), P);
  const p = await pane(page, P);
  if (run === 'on') {
    const root = await page.evaluate(
      (s) => getComputedStyle(document.querySelector(`${s} [data-slot=command]`)!).backgroundColor,
      P
    );
    check(
      `${run} (f): the palette is a glass pane, the command list clear on it`,
      p.ready && p.painted && p.overflow === 'visible' && root === 'rgba(0, 0, 0, 0)',
      JSON.stringify({ ...p, root })
    );
  }
  if (run === 'no-webgl2')
    check(
      `${run} (f): the palette keeps its own look`,
      !p.ready && p.fill !== 'rgba(0, 0, 0, 0)',
      JSON.stringify(p)
    );
  await shot(page, run, 'f-palette');
  await page.setViewportSize({ width: DESKTOP.width, height: 200 });
  const list = `${P} [data-slot=command-list]`;
  await page.hover(`${list} [data-slot=command-item]`);
  await page.mouse.wheel(0, 2000);
  const listScrolled = await until(
    page,
    (s) => document.querySelector(s)!.scrollTop > 0,
    list,
    5000
  );
  const sizes = await page.evaluate(
    (s) => [document.querySelector(s)!.scrollHeight, document.querySelector(s)!.clientHeight],
    list
  );
  await page.keyboard.type('sett');
  const filtered = await until(
    page,
    (s) =>
      [...document.querySelectorAll(`${s} [data-slot=command-item]`)].some((el) =>
        /Settings/.test(el.textContent ?? '')
      ),
    list
  );
  const paneStill = await page.evaluate((s) => document.querySelector(s)!.scrollTop === 0, P);
  check(
    `${run} (f): the palette's list scrolls inside the pane and typing filters it`,
    listScrolled && filtered && paneStill,
    JSON.stringify({ listScrolled, sizes, filtered, paneStill })
  );
  await page.keyboard.press('Escape');
  check(`${run} (f): Escape closes the palette`, await gone(page, P));
  await page.setViewportSize(DESKTOP);
}

/** A straight finger path from `y0` to `y1` in `n` steps. */
const line = (
  x: number,
  y0: number,
  y1: number,
  n = 12
): [[number, number], ...[number, number][]] => [
  [x, y0],
  ...Array.from({ length: n }, (_, i): [number, number] => [x, y0 + ((y1 - y0) * (i + 1)) / n])
];

/** A bottom sheet on a phone: it slides up as glass, its list scrolls under a finger, a drag down dismisses it. */
async function sheetOnPhone(run: Run): Promise<void> {
  const { page, errors, done } = await open(run, true);
  const S = probe('sheet');
  await page.evaluate(() => scrollTo(0, 300));
  let ready = false;
  const opening = await frames(
    page,
    () => page.$eval(probe('open-sheet'), (el) => (el as HTMLElement).click()),
    async () => {
      await isOpen(page, S);
      ready = run === 'on' ? await glassReady(page, S) : true;
      await until(page, (s) => !document.querySelector(s)!.getAnimations().length, S);
    }
  );
  info(`${run}: the sheet slides up on a phone: ${opening}`);
  const glass = await pane(page, S);
  if (run === 'on')
    check(
      `${run} (d): the sheet is glass on a phone (painted, left out of the picture, the dim too)`,
      ready && glass.canvases === 1 && glass.skip && glass.dimSkipped === true,
      JSON.stringify(glass)
    );
  if (run === 'no-webgl2')
    check(
      `${run} (d): the sheet keeps its own look`,
      !glass.ready && glass.fill !== 'rgba(0, 0, 0, 0)',
      JSON.stringify(glass)
    );
  await shot(page, run, 'd-sheet-phone');

  const cdp = await page.context().newCDPSession(page);
  const touch = async (
    [[x0, y0], ...points]: [[number, number], ...[number, number][]],
    hold = 16
  ) => {
    await cdp.send('Input.dispatchTouchEvent', {
      type: 'touchStart',
      touchPoints: [{ x: x0, y: y0 }]
    });
    for (const [x, y] of points) {
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: [{ x, y }] });
      await page.waitForTimeout(hold);
    }
    await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
  };
  const viewport = `${S} [data-slot=scroll-area-viewport]`;
  const box = await page.evaluate((v) => {
    const r = document.querySelector(v)!.getBoundingClientRect();
    return { top: r.top, bottom: r.bottom, x: r.left + r.width / 2 };
  }, viewport);
  await touch(line(box.x, box.bottom - 40, box.top + 40, 16));
  const listScrolled = await until(
    page,
    (v) => document.querySelector(v)!.scrollTop > 50,
    viewport,
    3000
  );
  const stillOpen = await page.evaluate(
    (s) => document.querySelector(s)?.getAttribute('data-state') === 'open',
    S
  );
  check(
    `${run} (d): a finger scrolls the sheet's list (touch), the sheet stays`,
    listScrolled && stillOpen,
    JSON.stringify({
      scrollTop: await page.evaluate((v) => document.querySelector(v)!.scrollTop, viewport),
      stillOpen
    })
  );

  const measures = await page.evaluate(() => window.__overlays.measures);
  const grab = await page.evaluate((s) => {
    const r = document
      .querySelector(`${s} [data-slot=bottom-sheet-content] > div, ${s} > div`)!
      .getBoundingClientRect();
    return { x: r.left + r.width / 2, y: r.top + 24 };
  }, S);
  await recordClose(page, S);
  const dragging = await frames(
    page,
    () => touch(line(grab.x, grab.y, grab.y + 500, 20)),
    () => gone(page, S)
  );
  info(`${run}: the sheet is dragged down and dismissed: ${dragging}`);
  const followed = (await page.evaluate(() => window.__overlays.measures)) - measures;
  const order = await closeOrder(page);
  check(
    `${run} (d): dragging the sheet down dismisses it${run === 'on' ? ', its glass following the finger' : ''}`,
    order.endsWith('left') && (run !== 'on' || followed > 5),
    JSON.stringify({ order, followed })
  );

  // The palette on a phone fills the screen: under the theme, a pane of glass over the whole page.
  const palette = await openPane(page, run, 'palette (phone)', probe('open-palette'), PALETTE);
  const p = await pane(page, PALETTE);
  if (run === 'on')
    check(
      `${run} (f): on a phone the palette is a glass pane the size of the screen`,
      palette && p.canvases === 1 && p.overflow === 'visible',
      JSON.stringify(p)
    );
  await shot(page, run, 'f-palette-phone');
  await page.$eval(`${PALETTE} button:has-text("Cancel")`, (el) => (el as HTMLElement).click());
  check(`${run} (f): its Cancel closes it on a phone`, await gone(page, PALETTE));
  check(
    `${run} (e): no page errors on a phone`,
    errors.length === 0,
    errors.join(' | ').slice(0, 400)
  );
  await done();
}

/** The sheet as a centred dialog (md and up), and Done. */
async function sheetOnDesktop(page: Page, run: Run): Promise<void> {
  const S = probe('sheet');
  const ready = await openPane(page, run, 'sheet (centred)', probe('open-sheet'), S);
  const s = await pane(page, S);
  if (run === 'on')
    check(
      `${run} (d): a centred sheet is a glass pane`,
      ready && s.canvases === 1 && s.skip,
      JSON.stringify(s)
    );
  await shot(page, run, 'd-sheet');
  const order = await closePane(page, run, 'sheet (centred)', S, () =>
    page.click(probe('sheet-done'))
  );
  check(
    `${run} (d): Done runs and closes the sheet`,
    (await page.textContent(probe('sheet-result'))) === 'done' && order.endsWith('left'),
    order
  );
}

/** The popover: one card of glass over the page, in its own look without WebGL2. */
async function popover(page: Page, run: Run): Promise<void> {
  const sel = probe('popover');
  await page.click(probe('open-popover'));
  check(`${run} (g): the popover opens`, await isOpen(page, sel));
  if (run === 'no-webgl2') {
    await page.waitForTimeout(500);
    check(
      `${run} (g): the popover keeps its own look`,
      await page.$eval(
        sel,
        (el) =>
          !el.hasAttribute('data-glass-ready') &&
          getComputedStyle(el).backgroundColor !== 'rgba(0, 0, 0, 0)'
      )
    );
  } else {
    check(
      `${run} (g): the popover is glass (canvas first and painted, its own fill gone, its shadow kept)`,
      await until(
        page,
        (s) => {
          const el = document.querySelector(s);
          if (!el?.hasAttribute('data-glass-ready')) return false;
          const style = getComputedStyle(el);
          return (
            window.__overlays.painted(el.firstElementChild) &&
            style.backgroundColor === 'rgba(0, 0, 0, 0)' &&
            style.boxShadow !== 'none'
          );
        },
        sel
      )
    );
  }
  await shot(page, run, 'g-popover');
  await page.keyboard.press('Escape');
  check(`${run} (g): Escape closes the popover`, await gone(page, sel));
}

/** Toasts: glass that shows, follows its toast as the stack moves, and only on toasts that show. */
async function toasts(page: Page, run: Run): Promise<void> {
  // (The list of toasts, opened, covers the button that makes them.)
  const make = () => page.$eval(probe('toast'), (el) => (el as HTMLElement).click());
  await make();
  const T = `${TOAST}[data-front=true]`;
  const shown = await until(
    page,
    (s) => document.querySelector(s)?.getAttribute('data-mounted') === 'true',
    T
  );
  await page.mouse.move(20, 300);
  if (run === 'on') {
    const ready = await glassReady(page, T);
    check(
      `${run} (e): a toast is glass (canvas first and painted, its own fill gone), the list left out of the picture`,
      shown &&
        ready &&
        (await page.evaluate(
          () => !!document.querySelector('[data-sonner-toaster][data-glass-skip]')
        ))
    );
  } else {
    const t = await page.evaluate(
      (s) => ({
        ready: document.querySelector(s)!.hasAttribute('data-glass-ready'),
        fill: getComputedStyle(document.querySelector(s)!).backgroundColor
      }),
      T
    );
    check(
      `${run} (e): a toast shows${run === 'no-webgl2' ? ' in its own look' : ''}`,
      shown && (run !== 'no-webgl2' || (!t.ready && t.fill !== 'rgba(0, 0, 0, 0)')),
      JSON.stringify(t)
    );
  }
  for (let i = 0; i < 4; i++) await make();
  await page.waitForTimeout(600);
  const counts = await page.evaluate(() => ({
    toasts: document.querySelectorAll('[data-sonner-toast]').length,
    shown: document.querySelectorAll('[data-sonner-toast]:not([data-visible=false])').length,
    hosts: document.querySelectorAll('[data-sonner-toast][data-glass-host]').length,
    canvases: document.querySelectorAll('[data-sonner-toast] > canvas').length
  }));
  if (run !== 'off')
    check(
      `${run} (e): five toasts: glass only on those that show`,
      counts.hosts === counts.shown &&
        counts.canvases === counts.shown &&
        counts.shown < counts.toasts,
      JSON.stringify(counts)
    );
  await shot(page, run, 'e-toasts');
  // Hovering opens the pile into a list: every toast moves, and its glass follows it.
  const measures = await page.evaluate(() => window.__overlays.measures);
  const front = await page.evaluate(() =>
    document.querySelector('[data-sonner-toast][data-front=true]')!.getBoundingClientRect()
  );
  await page.mouse.move(front.left + front.width / 2, front.top + front.height / 2);
  const expanded = await until(
    page,
    () => document.querySelector('[data-sonner-toast]')?.getAttribute('data-expanded') === 'true',
    ''
  );
  await page.waitForTimeout(700);
  const followed = (await page.evaluate(() => window.__overlays.measures)) - measures;
  if (run === 'on') {
    const painted = await page.evaluate(() =>
      [...document.querySelectorAll('[data-sonner-toast][data-glass-host]')].every((el) =>
        window.__overlays.painted(el.firstElementChild)
      )
    );
    check(
      `${run} (e): opening the pile moves the toasts and their glass follows them`,
      expanded && followed > 3 && painted,
      JSON.stringify({ expanded, followed, painted })
    );
  }
  if (run === 'no-webgl2')
    check(
      `${run} (e): without WebGL2 nothing follows the toasts`,
      followed === 0,
      JSON.stringify({ followed })
    );
  await shot(page, run, 'e-toasts-open');
  await page.click(`${TOAST}[data-front=true] [data-button]`);
  check(
    `${run} (e): a toast's action runs`,
    await until(page, (s) => document.querySelector(s)?.textContent === '1', probe('undone'))
  );
  await page.mouse.move(20, 300);
  if (run === 'no-webgl2') {
    await page.waitForTimeout(1200);
    const rafs = await page.evaluate(async () => {
      const from = window.__overlays.rafs;
      await new Promise((done) => setTimeout(done, 1000));
      return window.__overlays.rafs - from;
    });
    check(
      `${run} (e): with the toasts at rest, nothing runs frame by frame`,
      rafs < 5,
      `${rafs} frames requested in a second`
    );
  }
}

// ── The theme on ─────────────────────────────────────────────────────────────────────────────────
/** PROBE_PHONE=only: the phone's sheet alone, for a quick look at its frame cost. */
const phoneOnly = process.env.PROBE_PHONE === 'only';

if (runs.includes('on') && !phoneOnly) {
  const run: Run = 'on';
  const { page, errors, done } = await open(run);
  check(
    `${run}: the Glass theme is on (<html data-mh-glass>)`,
    await page.evaluate(() => document.documentElement.hasAttribute('data-mh-glass'))
  );
  await panes(page, run);
  await sheetOnDesktop(page, run);
  await popover(page, run);
  await toasts(page, run);
  // The heaviest the page gets: an alert over five toasts.
  await page.click(probe('open-alert'));
  await glassReady(page, probe('alert'));
  info(
    `${run}: glass hosts on the page with an alert open over five toasts: ${await page.evaluate(() => document.querySelectorAll('[data-glass-host]').length)} (buttons included)`
  );
  await page.keyboard.press('Escape');
  check(`${run} (e): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}
if (runs.includes('on')) await sheetOnPhone('on');

// In dark mode the glass is tinted black and the text goes white with it.
if (runs.includes('on') && !phoneOnly) {
  const run: Run = 'on';
  const { page, errors, done } = await open(run, false, true);
  await openPane(page, run, 'alert (dark)', probe('open-alert'), probe('alert'));
  const tone = await pane(page, probe('alert'));
  const ink = await page.evaluate(
    (s) => getComputedStyle(document.querySelector(`${s} [data-slot=alert-dialog-title]`)!).color,
    probe('alert')
  );
  check(
    `${run} (c): in dark mode the alert's glass is dark and its title white`,
    tone.tone === 'dark' && ink === 'rgb(255, 255, 255)',
    JSON.stringify({ tone: tone.tone, ink })
  );
  await shot(page, run, 'dark-alert');
  await page.keyboard.press('Escape');
  await gone(page, probe('alert'));
  await page.$eval(probe('toast'), (el) => (el as HTMLElement).click());
  await glassReady(page, `${TOAST}[data-front=true]`);
  await shot(page, run, 'dark-toast');
  check(
    `${run} (e): no page errors in dark mode`,
    errors.length === 0,
    errors.join(' | ').slice(0, 400)
  );
  await done();
}

// ── The theme on without WebGL2, and under reduced motion ────────────────────────────────────────
for (const run of ['no-webgl2', 'reduced'] as const) {
  if (!runs.includes(run)) continue;
  if (!phoneOnly) {
    const { page, errors, done } = await open(run);
    check(
      `${run}: the Glass theme is on`,
      await page.evaluate(() => document.documentElement.hasAttribute('data-mh-glass'))
    );
    await panes(page, run);
    await sheetOnDesktop(page, run);
    await popover(page, run);
    await toasts(page, run);
    check(`${run} (e): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
    await done();
  }
  await sheetOnPhone(run);
}

// ── The theme off ────────────────────────────────────────────────────────────────────────────────
if (runs.includes('off')) {
  const run: Run = 'off';
  const { page, errors, done } = await open(run);
  check(
    `${run}: the Glass theme is off`,
    !(await page.evaluate(() => document.documentElement.hasAttribute('data-mh-glass')))
  );
  const overlays: [string, string, string][] = [
    ['dialog', probe('open-dialog'), probe('dialog')],
    ['long', probe('open-long'), probe('long')],
    ['alert', probe('open-alert'), probe('alert')],
    ['sheet', probe('open-sheet'), probe('sheet')],
    ['palette', probe('open-palette'), PALETTE]
  ];
  for (const [name, trigger, sel] of overlays) {
    await page.click(trigger);
    await isOpen(page, sel);
    await page.waitForTimeout(500);
    const found = await marks(page, sel);
    check(
      `${run} (f): ${name} carries no glass (no canvas, no data-glass marks)`,
      found.length === 0,
      found.join(' ')
    );
    compare(name, await markup(page, sel));
    await shot(page, run, name);
    await page.keyboard.press('Escape');
    await gone(page, sel);
  }
  await page.click(probe('toast'));
  await until(
    page,
    (s) => document.querySelector(s)?.getAttribute('data-mounted') === 'true',
    TOAST
  );
  await page.mouse.move(1000, 650);
  await page.waitForTimeout(800);
  const found = await marks(page, '[data-sonner-toaster]');
  check(`${run} (f): a toast carries no glass`, found.length === 0, found.join(' '));
  compare(
    'toast',
    await page.evaluate((s) => document.querySelector(s)!.outerHTML.replaceAll('><', '>\n<'), TOAST)
  );
  await shot(page, run, 'toast');
  check(`${run} (e): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();

  const phone = await open(run, true);
  for (const [name, trigger, sel] of overlays.filter(([n]) => n === 'sheet' || n === 'palette')) {
    await phone.page.click(trigger);
    await isOpen(phone.page, sel);
    await phone.page.waitForTimeout(600);
    compare(`${name}-phone`, await markup(phone.page, sel));
    await shot(phone.page, run, `${name}-phone`);
    await phone.page.keyboard.press('Escape');
    await gone(phone.page, sel);
  }
  check(
    `${run} (e): no page errors on a phone`,
    phone.errors.length === 0,
    phone.errors.join(' | ').slice(0, 400)
  );
  await phone.done();
}

await browser.close();
console.log(failed ? `\n${failed} FAILED` : '\nALL PASSED');
process.exit(failed ? 1 : 0);
