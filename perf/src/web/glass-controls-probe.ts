// Checks the app's switches, sliders, progress bars and segmented controls under the Glass theme
// (frontend/src/lib/glass/glass-controls.svelte.ts) on the probe page `vite dev` serves at
// /dev/glass-controls, in headless Chromium on SwiftShader's WebGL2. Four runs: the theme on, the
// theme off, the theme on without WebGL2, and the theme on under reduced motion.
//
//   cd frontend && bunx vite dev --port 5431
//   cd perf && node src/web/glass-controls-probe.ts http://127.0.0.1:5431 [screenshot dir]
//
// Prints one PASS/FAIL line per check and exits 1 when any fails. With the theme off it writes each
// region's markup to `<dir>/off/` and compares it with `<dir>/baseline/`, when that exists, Svelte's
// empty comment anchors aside. GLASS_PROBE_BASELINE=1 writes `<dir>/baseline/` and stops: run it on
// the commit before the theme. Runs under Node, like preview-checks.ts. Chromium: PERF_CHROMIUM,
// else Playwright's own.
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { chromium, type Browser, type Page } from 'playwright-core';
import { withoutComments } from './glass-markup.ts';

const base = (process.argv[2] ?? '').replace(/\/+$/, '');
const out = process.argv[3] ?? join(process.env.HOME ?? '.', '.cache/glass-controls-probe');
if (!/^https?:\/\//.test(base)) {
  console.error('Usage: node src/web/glass-controls-probe.ts <vite dev url> [screenshot dir]');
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

/** A canvas's painted pixels: how many, and the rows and columns they span. */
type Paint = { count: number; width: number; height: number };

/** What the page keeps for the checks, put in place before any script of the app runs. */
type ControlsProbe = {
  paint: (canvas: Element | null | undefined) => Paint;
  /** The page's WebGL2 contexts. The theme's own test for WebGL2 makes one and gives it back at once. */
  webgl2: WebGL2RenderingContext[];
};
declare global {
  interface Window {
    __controls: ControlsProbe;
  }
}

/** The regions of the page whose markup must not change while the theme is off. */
const REGIONS = ['switches', 'sliders', 'seg', 'tabs', 'group', 'toggle-wrap', 'many'];

async function open(
  run: Run
): Promise<{ page: Page; errors: string[]; done: () => Promise<void> }> {
  const context = await browser.newContext({
    viewport: { width: 1100, height: 900 },
    reducedMotion: run === 'reduced' ? 'reduce' : 'no-preference'
  });
  await context.addInitScript(
    (on) => localStorage.setItem('mh:glass', on ? 'on' : 'off'),
    run !== 'off'
  );
  await context.addInitScript((stub) => {
    const getContext = HTMLCanvasElement.prototype.getContext;
    const probe: ControlsProbe = {
      paint: (canvas) => {
        const none = { count: 0, width: 0, height: 0 };
        if (!(canvas instanceof HTMLCanvasElement) || !canvas.width || !canvas.height) return none;
        const pixels = canvas
          .getContext('2d')
          ?.getImageData(0, 0, canvas.width, canvas.height).data;
        if (!pixels) return none;
        let count = 0;
        let [x0, y0, x1, y1] = [Infinity, Infinity, -1, -1];
        for (let i = 3; i < pixels.length; i += 4) {
          if ((pixels[i] ?? 0) < 8) continue;
          count++;
          const p = (i - 3) / 4;
          const x = p % canvas.width;
          const y = Math.floor(p / canvas.width);
          x0 = Math.min(x0, x);
          x1 = Math.max(x1, x);
          y0 = Math.min(y0, y);
          y1 = Math.max(y1, y);
        }
        return count ? { count, width: x1 - x0 + 1, height: y1 - y0 + 1 } : none;
      },
      webgl2: []
    };
    window.__controls = probe;
    HTMLCanvasElement.prototype.getContext = function (
      this: HTMLCanvasElement,
      kind: string,
      ...rest: unknown[]
    ) {
      if (kind === 'webgl2' && stub) return null;
      const made = (getContext as (...a: unknown[]) => unknown).call(this, kind, ...rest);
      if (made instanceof WebGL2RenderingContext && !probe.webgl2.includes(made)) {
        probe.webgl2.push(made);
      }
      return made;
    } as typeof getContext;
  }, run === 'no-webgl2');
  const page = await context.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(`pageerror: ${e.message.slice(0, 200)}`));
  page.on('console', (m) => {
    if (m.type() === 'error' && !/Failed to load resource/.test(m.text()))
      errors.push(m.text().slice(0, 200));
  });
  await page.goto(`${base}/dev/glass-controls`, { waitUntil: 'networkidle' });
  await page.waitForFunction(() => document.querySelector('[data-probe=switch-a]'));
  return { page, errors, done: () => context.close() };
}

const until = (
  page: Page,
  fn: (arg: string) => unknown,
  arg: string,
  timeout = 10_000
): Promise<boolean> =>
  page
    .waitForFunction(fn, arg, { timeout })
    .then(() => true)
    .catch(() => false);

const text = async (page: Page, name: string) =>
  (await page.textContent(`[data-probe=${name}]`))?.trim() ?? '';
/** A screenshot of the page, or of a region with room around it for a lens that swells past it. */
async function shot(page: Page, run: Run, name: string, sel?: string): Promise<void> {
  const box = sel ? await page.locator(sel).first().boundingBox() : null;
  const pad = 28;
  await page.screenshot({
    path: join(out, `${run}-${name}.png`),
    ...(box
      ? {
          clip: {
            x: Math.max(0, box.x - pad),
            y: Math.max(0, box.y - pad),
            width: box.width + pad * 2,
            height: box.height + pad * 2
          }
        }
      : {})
  });
}

const SW = '[data-probe=switch-a]';
const SW_SM = '[data-probe=switch-sm]';
const SW_OFF = '[data-probe=switch-disabled]';
const SW_FORM = '[data-probe=switch-form]';
const VOL = '[data-probe=volume] [role=slider]';
const SCRUB = '[data-probe=scrubber] [role=slider]';
const PROGRESS = '[data-probe=progress]';
const LINEAR = '[data-probe=linear]';
const SEG = '[data-probe=seg] [role=radiogroup]';
const TABS = '[data-probe=tabs] [role=tablist]';
const GROUP = '[data-probe=group] [role=group]';
const TOGGLE = '[data-probe=toggle]';

/** An element's glass: its canvas (first child), whether it is drawn, and how it looks under it. */
const glassOf = (page: Page, sel: string) =>
  page.evaluate((s) => {
    const el = document.querySelector(s)!;
    const canvas = el.querySelector(':scope > canvas');
    return {
      canvas: !!canvas,
      ready: el.hasAttribute('data-glass-ready'),
      paint: window.__controls.paint(canvas),
      background: getComputedStyle(el).backgroundColor
    };
  }, sel);

/** Whether the switch's own thumb, or a slider's own track, shows (its look kept). */
const ownLookShows = (page: Page, sel: string) =>
  page.evaluate((s) => {
    const el = document.querySelector(s)!;
    const own = [...el.children].filter((c) => c.tagName !== 'CANVAS' && c.tagName !== 'INPUT');
    return own.length > 0 && own.every((c) => getComputedStyle(c).visibility === 'visible');
  }, sel);

const checked = (page: Page, sel: string) =>
  page.evaluate((s) => document.querySelector(s)!.getAttribute('aria-checked'), sel);

/** A press on an element held at `from` (a share of its width), dragged to `to` and let go. */
async function drag(
  page: Page,
  sel: string,
  from: number,
  to: number,
  steps = 8,
  hold?: () => Promise<void>
): Promise<void> {
  const box = (await page.locator(sel).boundingBox())!;
  const y = box.y + box.height / 2;
  await page.mouse.move(box.x + box.width * from, y);
  await page.mouse.down();
  await page.mouse.move(box.x + box.width * to, y, { steps });
  await hold?.();
  await page.mouse.up();
}

/**
 * The switch in every run: tap, keyboard, form, disabled, and a drag. Drawn as glass, the knob
 * follows a drag and the switch ends where it is let go; with its own look a press is a click.
 */
async function switchBehaves(page: Page, run: Run, glass: boolean): Promise<void> {
  const before = await checked(page, SW);
  await page.click(SW);
  const flipped = (await checked(page, SW)) !== before;
  check(
    `${run} (switch): a tap flips it once, onCheckedChange once, bind:checked follows`,
    flipped &&
      (await text(page, 'flips')) === '1' &&
      (await text(page, 'wifi')) === String(before !== 'true'),
    `${before} → ${await checked(page, SW)}, flips ${await text(page, 'flips')}`
  );
  await page.focus(SW);
  await page.keyboard.press('Space');
  check(
    `${run} (switch): Space flips it back`,
    (await checked(page, SW)) === before && (await text(page, 'flips')) === '2'
  );

  // Off → dragged right past half way → on; on → dragged a little and let go → stays on (glass) or flips (a click).
  if ((await checked(page, SW_SM)) === 'true') await page.click(SW_SM);
  await drag(page, SW_SM, 0.25, 0.95);
  const draggedOn =
    (await checked(page, SW_SM)) === 'true' && (await text(page, 'small')) === 'true';
  await drag(page, SW_SM, 0.75, 0.6, 4);
  const after = await checked(page, SW_SM);
  check(
    glass
      ? `${run} (switch): dragged across it turns on; dragged a little and let go it stays on`
      : `${run} (switch): a press dragged across or a little is a click, as before the theme`,
    glass ? draggedOn && after === 'true' : draggedOn && after === 'false',
    JSON.stringify({ draggedOn, after })
  );

  await page.click(SW_FORM);
  const submits = await page.evaluate(() =>
    new FormData(document.querySelector('[data-probe=form]') as HTMLFormElement).get('notify')
  );
  check(
    `${run} (switch): in a form its hidden input submits its value`,
    submits === 'yes' && (await checked(page, SW_FORM)) === 'true',
    String(submits)
  );
  await page.click(SW_OFF, { force: true });
  check(
    `${run} (switch): a disabled switch does not flip`,
    (await checked(page, SW_OFF)) === 'true'
  );
}

/** The sliders and segmented controls still do their job: keys, clicks, values. */
async function controlsBehave(page: Page, run: Run): Promise<void> {
  await page.focus(VOL);
  const v0 = Number(await page.getAttribute(VOL, 'aria-valuenow'));
  await page.keyboard.press(v0 >= 50 ? 'ArrowLeft' : 'ArrowRight');
  const v1 = Number(await page.getAttribute(VOL, 'aria-valuenow'));
  check(`${run} (slider): an arrow key moves the volume`, v1 !== v0, `${v0} → ${v1}`);
  const box = (await page.locator(SCRUB).boundingBox())!;
  await page.mouse.click(box.x + box.width * 0.25, box.y + box.height / 2);
  const seeked = Number(await text(page, 'seeked'));
  check(
    `${run} (slider): a click a quarter along the scrubber seeks to a quarter`,
    Math.abs(seeked - 50) < 3,
    `seeked ${seeked}s of 200`
  );

  await page.click(`${SEG} [role=radio]:has-text("Month")`);
  const month =
    (await text(page, 'view')) === 'month' &&
    (await page.getAttribute(`${SEG} [role=radio]:has-text("Month")`, 'aria-checked')) === 'true';
  await page.keyboard.press('ArrowLeft');
  const week = (await text(page, 'view')) === 'week';
  check(
    `${run} (segmented): a click chooses, an arrow key moves the choice`,
    month && week,
    JSON.stringify({ month, week })
  );
  await page.click(`${TABS} [role=tab]:has-text("Lyrics")`);
  check(
    `${run} (segmented): a tablist switches its tab`,
    (await text(page, 'tab')) === 'lyrics' &&
      (await page.getAttribute(`${TABS} [role=tab]:has-text("Lyrics")`, 'aria-selected')) === 'true'
  );
  const other = (await text(page, 'lyrics')) === 'plain' ? 'Synced' : 'Plain';
  await page.click(`${GROUP} [role=radio]:has-text("${other}")`);
  check(
    `${run} (toggle group): a click chooses ${other}`,
    (await text(page, 'lyrics')) === other.toLowerCase() &&
      (await page.getAttribute(`${GROUP} [role=radio]:has-text("${other}")`, 'aria-checked')) ===
        'true'
  );
  await page.click(TOGGLE);
  check(
    `${run} (toggle): a click presses it`,
    (await text(page, 'bold')) === 'true' &&
      (await page.getAttribute(TOGGLE, 'aria-pressed')) === 'true'
  );
}

/** The markup of every region, Svelte's empty comment anchors taken out. */
const markup = (page: Page) =>
  page.evaluate(
    (regions) =>
      Object.fromEntries(
        regions.map((r) => [r, document.querySelector(`[data-probe=${r}]`)!.outerHTML])
      ),
    REGIONS
  );
const stripAnchors = withoutComments;
const anchors = (html: string) => (html.match(/<!--[^>]*-->/g) ?? []).length;

if (process.env.GLASS_PROBE_BASELINE) {
  const { page, done } = await open('off');
  await page.waitForTimeout(500);
  const dir = join(out, 'baseline');
  mkdirSync(dir, { recursive: true });
  for (const [name, html] of Object.entries(await markup(page)))
    writeFileSync(join(dir, `${name}.html`), `${html}\n`);
  await done();
  await browser.close();
  console.log(`baseline written to ${dir}`);
  process.exit(0);
}

// ── The theme on ─────────────────────────────────────────────────────────────────────────────────
{
  const run: Run = 'on';
  const { page, errors, done } = await open(run);
  check(
    `${run}: the Glass theme is on (<html data-mh-glass>)`,
    await page.evaluate(() => document.documentElement.hasAttribute('data-mh-glass'))
  );

  // The switch: glass knob and track drawn, its own thumb and fill hidden, its role and state kept.
  await until(page, (s) => document.querySelector(s)?.hasAttribute('data-glass-ready'), SW);
  const sw = await glassOf(page, SW);
  check(
    `${run} (switch): its glass is drawn on its own canvas, and its own fill gives way`,
    sw.canvas && sw.ready && sw.paint.count > 0 && sw.background === 'rgba(0, 0, 0, 0)',
    JSON.stringify(sw)
  );
  check(
    `${run} (switch): its own thumb is hidden under the glass`,
    !(await ownLookShows(page, SW))
  );
  check(
    `${run} (switch): still bits-ui's switch (role, aria-checked, data-state)`,
    await page.evaluate((s) => {
      const el = document.querySelector(s)!;
      return (
        el.getAttribute('role') === 'switch' &&
        el.getAttribute('aria-checked') === 'true' &&
        el.getAttribute('data-state') === 'checked'
      );
    }, SW)
  );
  await shot(page, run, 'switch', '[data-probe=switches]');
  await switchBehaves(page, run, true);
  // Held, the knob swells into the clear lens: the painted area grows taller than the resting track.
  const rest = sw.paint;
  const box = (await page.locator(SW).boundingBox())!;
  await page.mouse.move(box.x + box.width * 0.8, box.y + box.height / 2);
  await page.mouse.down();
  const swelled = await until(
    page,
    (s) => {
      const [sel, h] = s.split('|');
      return (
        window.__controls.paint(document.querySelector(`${sel} > canvas`)).height > Number(h) + 2
      );
    },
    `${SW}|${rest.height}`
  );
  await shot(page, run, 'switch-pressed', '[data-probe=switches]');
  const held = await page.evaluate(
    (s) => window.__controls.paint(document.querySelector(`${s} > canvas`)),
    SW
  );
  await page.mouse.move(box.x + 2, box.y + box.height / 2, { steps: 6 });
  await page.mouse.up();
  check(
    `${run} (switch): pressed, the knob swells into a lens taller than the track`,
    swelled,
    `rest ${rest.height}px → held ${held.height}px`
  );
  check(
    `${run} (switch): dragged from on to off, it turns off, onCheckedChange once more`,
    (await checked(page, SW)) === 'false' &&
      (await text(page, 'wifi')) === 'false' &&
      (await text(page, 'flips')) === '3'
  );

  // The sliders: the RangeSlider's track and glass thumb on the app's own element.
  for (const [name, sel] of [
    ['volume', VOL],
    ['scrubber', SCRUB]
  ] as const) {
    await until(page, (s) => document.querySelector(s)?.hasAttribute('data-glass-ready'), sel);
    const g = await glassOf(page, sel);
    check(
      `${run} (slider ${name}): glass track and thumb drawn on its canvas, its own track hidden`,
      g.canvas && g.ready && g.paint.count > 0 && !(await ownLookShows(page, sel)),
      JSON.stringify(g)
    );
  }
  await shot(page, run, 'sliders', '[data-probe=sliders]');
  {
    const restThumb = (await glassOf(page, SCRUB)).paint;
    const b = (await page.locator(SCRUB).boundingBox())!;
    await page.mouse.move(b.x + b.width * 0.5, b.y + b.height / 2);
    await page.mouse.down();
    const opened = await until(
      page,
      (s) => {
        const [sel, h] = s.split('|');
        return (
          window.__controls.paint(document.querySelector(`${sel} > canvas`)).height > Number(h) + 2
        );
      },
      `${SCRUB}|${restThumb.height}`
    );
    await shot(page, run, 'slider-pressed', '[data-probe=sliders]');
    await page.mouse.up();
    check(
      `${run} (slider): held, the thumb opens into the wide lens`,
      opened,
      JSON.stringify(restThumb)
    );
  }

  // Read-only progress: a glass track, the value still on the element for assistive tech.
  for (const [name, sel] of [
    ['Progress', PROGRESS],
    ['LinearProgress', `${LINEAR} [data-glass-track]`]
  ] as const) {
    const ready = await until(
      page,
      (s) => document.querySelector(s)?.hasAttribute('data-glass-ready'),
      sel
    );
    const g = ready ? await glassOf(page, sel) : null;
    check(
      `${run} (${name}): a glass track is drawn`,
      !!g && g.canvas && g.paint.count > 0,
      JSON.stringify(g)
    );
  }
  check(
    `${run} (progress): the values stay on the elements`,
    await page.evaluate(() => {
      const p = document.querySelector('[data-probe=progress]')!;
      const l = document.querySelector('[data-probe=linear] progress') as HTMLProgressElement;
      return (
        p.getAttribute('role') === 'progressbar' &&
        p.getAttribute('aria-valuenow') === '40' &&
        Math.abs(l.value - 0.65) < 1e-6
      );
    })
  );

  // Segmented: the chosen segment's lens travels to the next choice as glass.
  for (const [name, sel, next] of [
    ['SegmentedControl', SEG, 'Day'],
    ['ToggleGroup', GROUP, 'Plain']
  ] as const) {
    const lens = await page.evaluate((s) => {
      const root = document.querySelector(s)!;
      return {
        canvas: root.firstElementChild?.tagName === 'CANVAS',
        highlight: root.querySelectorAll('[data-glass-highlight]').length
      };
    }, sel);
    await page.evaluate((s) => {
      const root = document.querySelector(s) as HTMLElement;
      (window as unknown as { __moved: boolean }).__moved = false;
      new MutationObserver(() => {
        if ('glassMoving' in root.dataset)
          (window as unknown as { __moved: boolean }).__moved = true;
      }).observe(root, { attributes: true, attributeFilter: ['data-glass-moving'] });
    }, sel);
    await page.click(`${sel} [role=radio]:has-text("${next}")`);
    const travelled = await until(
      page,
      () => (window as unknown as { __moved: boolean }).__moved,
      ''
    );
    await page.waitForTimeout(120);
    if (name === 'SegmentedControl') await shot(page, run, 'segmented-travel', '[data-probe=seg]');
    const settled = await until(
      page,
      (s) => {
        const [group = '', n = ''] = s.split('|');
        const root = document.querySelector(group) as HTMLElement;
        const option = [...root.querySelectorAll('[role=radio]')].find((o) =>
          o.textContent?.includes(n)
        );
        return (
          !('glassMoving' in root.dataset) && !!option?.querySelector('[data-glass-highlight]')
        );
      },
      `${sel}|${next}`
    );
    check(
      `${run} (${name}): the lens canvas leads, one highlight in the chosen segment, and it travels as glass to the next`,
      lens.canvas && lens.highlight === 1 && travelled && settled,
      JSON.stringify({ ...lens, travelled, settled })
    );
  }
  check(
    `${run} (segmented): the app's own sliding thumb is hidden under the lens`,
    await page.evaluate((s) => {
      const thumb = document.querySelector(`${s} [data-slot=segmented-control-thumb]`);
      return !!thumb && getComputedStyle(thumb).visibility === 'hidden';
    }, SEG)
  );
  await shot(page, run, 'segmented', '[data-probe=seg]');
  await shot(page, run, 'group', '[data-probe=group]');

  // A lone toggle: glass while pressed, none while not.
  const t0 = await glassOf(page, TOGGLE);
  await page.click(TOGGLE);
  const pressedGlass = await until(
    page,
    (s) => document.querySelector(s)?.hasAttribute('data-glass-ready'),
    TOGGLE
  );
  await shot(page, run, 'toggle-pressed', '[data-probe=toggle-wrap]');
  await page.click(TOGGLE);
  const released = await until(page, (s) => !document.querySelector(`${s} > canvas`), TOGGLE);
  check(
    `${run} (toggle): glass only while pressed`,
    !t0.canvas && pressedGlass && released,
    JSON.stringify({ before: t0.canvas, pressedGlass, released })
  );
  await controlsBehave(page, run);

  // A page of 44 switches: one canvas each, all drawn by one shared WebGL2 context per renderer.
  await page.locator('[data-probe=many]').scrollIntoViewIfNeeded();
  await until(
    page,
    () =>
      [...document.querySelectorAll('[data-probe=many] [role=switch]')].every((s) =>
        s.hasAttribute('data-glass-ready')
      ),
    ''
  );
  const hosts = await page.evaluate(() => ({
    switches: document.querySelectorAll('[role=switch]').length,
    switchCanvases: document.querySelectorAll('[role=switch] > canvas').length,
    canvases: document.querySelectorAll('canvas').length,
    webgl2: window.__controls.webgl2.filter((gl) => !gl.isContextLost()).length
  }));
  check(
    `${run} (hosts): one canvas per switch, and at most two WebGL2 contexts for the whole page`,
    hosts.switchCanvases === hosts.switches && hosts.webgl2 <= 2,
    JSON.stringify(hosts)
  );
  await shot(page, run, 'many', '[data-probe=many]');
  await shot(page, run, 'page');
  await page.evaluate(() => document.documentElement.classList.add('dark'));
  await page.waitForTimeout(400);
  const highlightAlpha = await page
    .locator('[data-probe=group] [data-glass-highlight]')
    .evaluate((highlight) => {
      const context = document.createElement('canvas').getContext('2d')!;
      context.fillStyle = getComputedStyle(highlight).backgroundColor;
      context.fillRect(0, 0, 1, 1);
      return context.getImageData(0, 0, 1, 1).data[3]! / 255;
    });
  check(
    `${run} (toggle group): dark highlight keeps the 14% tint`,
    Math.abs(highlightAlpha - 0.14) < 0.01,
    String(highlightAlpha)
  );
  await shot(page, run, 'page-dark');
  const playback = page.locator('[data-probe=playback]');
  await playback.scrollIntoViewIfNeeded();
  await page.mouse.move(1, 1);
  await playback.locator('canvas').waitFor();
  await page.waitForTimeout(1200);
  const paints = await playback.evaluate(async (host) => {
    const input = host.previousElementSibling as HTMLInputElement;
    const canvas = host.querySelector('canvas')!;
    const context = canvas.getContext('2d')!;
    const original = context.drawImage;
    let count = 0;
    context.drawImage = ((...args: Parameters<typeof original>) => {
      count++;
      original.apply(context, args);
    }) as typeof original;
    const advance = async (position: number) => {
      input.value = String(position / host.clientWidth);
      input.dispatchEvent(new Event('input', { bubbles: true }));
      for (let frame = 0; frame < 6; frame++) await new Promise(requestAnimationFrame);
    };
    try {
      const start = canvas.toDataURL();
      await advance(100);
      for (let pixel = 101; pixel <= 110; pixel++) await advance(pixel);
      const changed = canvas.toDataURL() !== start;
      const moving = count;
      await advance(110.2);
      return { moving, still: count - moving, changed, attached: canvas.isConnected };
    } finally {
      context.drawImage = original;
    }
  });
  check(
    `${run} (playback): a seek and ten ticks paint at most once per position, then stop`,
    paints.attached &&
      paints.changed &&
      paints.moving > 0 &&
      paints.moving <= 11 &&
      paints.still === 0,
    JSON.stringify(paints)
  );
  check(`${run} (e): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}

// ── The theme off ────────────────────────────────────────────────────────────────────────────────
{
  const run: Run = 'off';
  const { page, errors, done } = await open(run);
  await page.waitForTimeout(500);
  check(
    `${run}: the Glass theme is off`,
    !(await page.evaluate(() => document.documentElement.hasAttribute('data-mh-glass')))
  );
  const found = await page.evaluate(() =>
    [...document.querySelectorAll('[data-probe] *')].flatMap((n) => [
      ...(n.tagName === 'CANVAS' ? ['<canvas>'] : []),
      ...n.getAttributeNames().filter((a) => /^data-(mh-)?glass/.test(a))
    ])
  );
  check(
    `${run} (f): no control carries glass (no canvas, no data-glass marks)`,
    found.length === 0,
    found.join(' ')
  );
  const now = await markup(page);
  const dir = join(out, 'off');
  mkdirSync(dir, { recursive: true });
  const baseline = join(out, 'baseline');
  for (const [name, html] of Object.entries(now)) {
    writeFileSync(join(dir, `${name}.html`), `${html}\n`);
    const file = join(baseline, `${name}.html`);
    if (!existsSync(file)) continue;
    const was = readFileSync(file, 'utf8').trimEnd();
    check(
      `${run} (f): ${name} renders as before the theme (anchors aside: ${anchors(was)} → ${anchors(html)})`,
      stripAnchors(was) === stripAnchors(html),
      stripAnchors(was) === stripAnchors(html) ? '' : 'see off/ against baseline/'
    );
  }
  await shot(page, run, 'page');
  await switchBehaves(page, run, false);
  await controlsBehave(page, run);
  check(`${run} (e): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}

// ── The theme on, without WebGL2 ─────────────────────────────────────────────────────────────────
{
  const run: Run = 'no-webgl2';
  const { page, errors, done } = await open(run);
  await page.waitForTimeout(800);
  const sw = await glassOf(page, SW);
  check(
    `${run} (3): the switch keeps its own look (thumb shown, fill kept, no glass drawn)`,
    !sw.ready &&
      sw.paint.count === 0 &&
      (await ownLookShows(page, SW)) &&
      sw.background !== 'rgba(0, 0, 0, 0)',
    JSON.stringify(sw)
  );
  for (const sel of [VOL, SCRUB]) {
    const g = await glassOf(page, sel);
    check(
      `${run} (3): slider ${sel} keeps its own track`,
      !g.ready && (await ownLookShows(page, sel)),
      JSON.stringify(g)
    );
  }
  check(
    `${run} (3): the segmented control keeps its own sliding thumb, with no lens`,
    await page.evaluate((s) => {
      const root = document.querySelector(s)!;
      const thumb = root.querySelector('[data-slot=segmented-control-thumb]');
      return (
        !!thumb &&
        getComputedStyle(thumb).visibility === 'visible' &&
        !root.querySelector('canvas, [data-glass-highlight]')
      );
    }, SEG)
  );
  await shot(page, run, 'page');
  await switchBehaves(page, run, false);
  await controlsBehave(page, run);
  check(`${run} (e): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}

// ── The theme on, under reduced motion ───────────────────────────────────────────────────────────
{
  const run: Run = 'reduced';
  const { page, errors, done } = await open(run);
  await until(page, (s) => document.querySelector(s)?.hasAttribute('data-glass-ready'), SW);
  check(`${run} (4): the switch's glass is drawn`, (await glassOf(page, SW)).paint.count > 0);
  await switchBehaves(page, run, true);
  await page.evaluate((s) => {
    const root = document.querySelector(s) as HTMLElement;
    (window as unknown as { __moved: boolean }).__moved = false;
    new MutationObserver(() => {
      if ('glassMoving' in root.dataset) (window as unknown as { __moved: boolean }).__moved = true;
    }).observe(root, { attributes: true, attributeFilter: ['data-glass-moving'] });
  }, SEG);
  await controlsBehave(page, run);
  check(
    `${run} (4): the segmented choice jumps, no lens travels`,
    !(await page.evaluate(() => (window as unknown as { __moved: boolean }).__moved))
  );
  await shot(page, run, 'page');
  check(`${run} (e): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}

await browser.close();
console.log(failed ? `\n${failed} FAILED` : '\nALL PASSED');
process.exit(failed ? 1 : 0);
