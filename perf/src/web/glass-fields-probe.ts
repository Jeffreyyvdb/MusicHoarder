// Checks the app's text fields (Input, Textarea, InputGroup, SearchField) under the Glass theme
// (frontend/src/lib/glass/field.svelte.ts, GlassField.svelte) on the probe page `vite dev` serves at
// /dev/glass-fields, in headless Chromium on SwiftShader's WebGL2. Four runs: the theme on, the
// theme off, the theme on without WebGL2, and the theme on under reduced motion.
//
//   cd frontend && bunx vite dev --port 5432 --strictPort --host 127.0.0.1
//   cd perf && node src/web/glass-fields-probe.ts http://127.0.0.1:5432 [screenshot dir] [baseline off.html]
//
// Prints one PASS/FAIL line per check and exits 1 when any fails. With the theme off it writes the
// page's markup to <screenshot dir>/off.html and, when a baseline file (the same capture taken
// before the theme) is given, compares the two with Svelte's comment anchors left out. Runs under
// Node, like glass-menu-probe.ts. Chromium: PERF_CHROMIUM, else Playwright's own.
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { chromium, type Browser, type Page } from 'playwright-core';
import { withoutComments } from './glass-markup.ts';

const base = (process.argv[2] ?? '').replace(/\/+$/, '');
const out = process.argv[3] ?? join(process.env.HOME ?? '.', '.cache/glass-fields-probe');
const baseline = process.argv[4];
if (!/^https?:\/\//.test(base)) {
  console.error(
    'Usage: node src/web/glass-fields-probe.ts <vite dev url> [screenshot dir] [baseline off.html]'
  );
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

declare global {
  interface Window {
    __fieldsProbe: {
      painted: (canvas: Element | null | undefined) => boolean;
      host: (name: string) => HTMLElement | null;
    };
  }
}

/** Every field of the probe page that is a glass host, by the `data-probe` of the element inside it. */
const BODIES = [
  'plain',
  'typed',
  'invalid',
  'disabled',
  'search-type',
  'flex',
  'radius',
  'textarea',
  'textarea-invalid',
  'group',
  'group-invalid',
  'group-textarea',
  'search',
  'search-typed'
];

async function open(
  run: Run
): Promise<{ page: Page; errors: string[]; done: () => Promise<void> }> {
  const context = await browser.newContext({
    viewport: { width: 1100, height: 1250 },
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
    window.__fieldsProbe = {
      painted: (canvas) => {
        if (!(canvas instanceof HTMLCanvasElement) || !canvas.width || !canvas.height) return false;
        const pixels = canvas
          .getContext('2d')
          ?.getImageData(0, 0, canvas.width, canvas.height).data;
        for (let i = 3; i < (pixels?.length ?? 0); i += 4) if (pixels?.[i]) return true;
        return false;
      },
      host: (name) => {
        const el = document.querySelector(`[data-probe=${name}]`);
        return el?.closest(
          '[data-slot=glass-field],[data-slot=search-field],[data-slot=input-group]'
        ) as HTMLElement | null;
      }
    };
  });
  const page = await context.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(`pageerror: ${e.message.slice(0, 200)}`));
  page.on('console', (m) => {
    if (m.type() === 'error' && !/Failed to load resource/.test(m.text()))
      errors.push(m.text().slice(0, 200));
  });
  await page.goto(`${base}/dev/glass-fields`, { waitUntil: 'networkidle' });
  await page.waitForFunction(() => document.querySelector('[data-probe=plain]'));
  return { page, errors, done: () => context.close() };
}

const until = (
  page: Page,
  fn: (arg: string) => unknown,
  arg = '',
  timeout = 20_000
): Promise<boolean> =>
  page
    .waitForFunction(fn, arg, { timeout })
    .then(() => true)
    .catch(() => false);

/** Markup without Svelte's comment anchors or its line breaks, to compare two builds. */
const strip = (html: string) => withoutComments(html).replace(/\s+/g, ' ').trim();

const shot = (page: Page, run: Run, name: string) =>
  page.screenshot({ path: join(out, `${run}-${name}.png`) });
const text = (page: Page, name: string) => page.textContent(`[data-probe=${name}]`);
const probeSel = (name: string) => `[data-probe=${name}]`;

/** The glass state of a field's host, in the page. */
const glassState = (page: Page, name: string) =>
  page.evaluate((n) => {
    const host = window.__fieldsProbe.host(n);
    if (!host) return null;
    const control = host.querySelector('input,textarea')!;
    const cs = getComputedStyle(control);
    return {
      slot: host.getAttribute('data-slot'),
      canvases: host.querySelectorAll(':scope > canvas').length,
      canvasFirst: host.firstElementChild?.tagName === 'CANVAS',
      ready: host.hasAttribute('data-glass-ready'),
      painted: window.__fieldsProbe.painted(host.firstElementChild),
      tone: host.getAttribute('data-glass-tone'),
      hostBg: getComputedStyle(host).backgroundColor,
      controlBg: cs.backgroundColor,
      controlBorder: cs.borderTopColor,
      controlColor: cs.color
    };
  }, name);

const ring = (page: Page, name: string) =>
  page.evaluate((n) => getComputedStyle(window.__fieldsProbe.host(n)!, '::after').boxShadow, name);

/** The colour of the app's own focus outline on a field's control and on its body, '' where none shows. */
const outlines = (page: Page, name: string) =>
  page.evaluate((n) => {
    const [control = '', body = ''] = [
      document.querySelector(`[data-probe=${n}]`)!,
      window.__fieldsProbe.host(n)!
    ].map((el) => {
      const { outlineStyle, outlineColor } = getComputedStyle(el);
      return outlineStyle === 'none' || outlineColor === 'rgba(0, 0, 0, 0)' ? '' : outlineColor;
    });
    return { control, body };
  }, name);

const allReady = (page: Page) =>
  until(
    page,
    (names) =>
      (JSON.parse(names) as string[]).every(
        (n) =>
          window.__fieldsProbe.host(n)?.hasAttribute('data-glass-ready') &&
          window.__fieldsProbe.painted(window.__fieldsProbe.host(n)!.firstElementChild)
      ),
    JSON.stringify(BODIES),
    30_000
  );

// ── The theme on ─────────────────────────────────────────────────────────────────────────────────
{
  const run: Run = 'on';
  const { page, errors, done } = await open(run);
  check(
    `${run}: the Glass theme is on (<html data-mh-glass>)`,
    await page.evaluate(() => document.documentElement.hasAttribute('data-mh-glass'))
  );
  // Fields beyond the first screen hold no glass yet; scroll the probe's top into view only.
  const ready = await allReady(page);
  check(`${run} (a): every field in view is glass: canvas first, painted, data-glass-ready`, ready);
  const states: Record<string, Awaited<ReturnType<typeof glassState>>> = {};
  for (const n of BODIES) states[n] = await glassState(page, n);
  const bad = BODIES.filter((n) => {
    const s = states[n];
    return !s || s.canvases !== 1 || !s.canvasFirst || !s.ready || !s.painted || !s.tone;
  });
  check(
    `${run} (a): each host has exactly one canvas, first, and a tone for its text`,
    bad.length === 0,
    bad.join(' ')
  );
  check(
    `${run} (a): a bare Input and Textarea sit in a glass-field wrapper; a group and a search field are their own host`,
    [
      'plain',
      'typed',
      'invalid',
      'disabled',
      'search-type',
      'flex',
      'radius',
      'textarea',
      'textarea-invalid'
    ].every((n) => states[n]?.slot === 'glass-field') &&
      states.group?.slot === 'input-group' &&
      states.search?.slot === 'search-field',
    BODIES.map((n) => `${n}:${states[n]?.slot}`).join(' ')
  );
  const clear = (n: string) =>
    states[n]?.controlBg === 'rgba(0, 0, 0, 0)' && states[n]?.controlBorder === 'rgba(0, 0, 0, 0)';
  check(
    `${run} (a): a bare control's own fill and border are gone once the glass draws`,
    ['plain', 'typed', 'invalid', 'textarea', 'search-type', 'flex', 'radius'].every(clear),
    JSON.stringify(states.plain)
  );
  const tonePairs = BODIES.map((n) => [n, states[n]?.tone, states[n]?.hostBg] as const);
  check(
    `${run} (a): the host's own fill is dropped by the library`,
    tonePairs.every(([, , bg]) => bg === 'rgba(0, 0, 0, 0)'),
    tonePairs.map((p) => p.join(':')).join(' ')
  );
  const file = await page.evaluate(() => {
    const el = document.querySelector('[data-probe=file]')!;
    return {
      wrapped: !!el.closest('[data-slot=glass-field]'),
      canvas: !!el.parentElement!.querySelector(':scope > canvas')
    };
  });
  check(
    `${run} (a): a file input is left alone, as before`,
    !file.wrapped && !file.canvas,
    JSON.stringify(file)
  );
  await shot(page, run, 'a-fields');

  const geo = await page.evaluate(() => {
    const row = document.querySelector('[data-probe=flex-row]')!.getBoundingClientRect();
    const wrap = window.__fieldsProbe.host('flex')!;
    const w = wrap.getBoundingClientRect();
    const btn = document.querySelector('[data-probe=flex-button]')!.getBoundingClientRect();
    const input = document.querySelector('[data-probe=flex]') as HTMLElement;
    const rad = window.__fieldsProbe.host('radius')!;
    const radInput = document.querySelector('[data-probe=radius]') as HTMLElement;
    const ws = wrap.className;
    return {
      rowFilled: Math.abs(w.width + btn.width + 8 - row.width) < 2,
      inputFillsWrapper: Math.abs(input.getBoundingClientRect().width - w.width) < 1,
      mono: getComputedStyle(input).fontFamily.includes('mono'),
      flexOnWrapper: /flex-1/.test(ws) && !/flex-1/.test(input.className),
      radiusCopied:
        rad.style.borderRadius === getComputedStyle(radInput).borderRadius &&
        rad.style.borderRadius !== '',
      marginOnWrapper:
        getComputedStyle(rad).marginTop === '8px' && getComputedStyle(radInput).marginTop === '0px',
      heightKept:
        Math.abs(rad.getBoundingClientRect().height - radInput.getBoundingClientRect().height) <
          0.5 && radInput.getBoundingClientRect().height >= 32
    };
  });
  check(
    `${run} (b): placement classes (flex-1, mt-2) move to the wrapper, the control keeps its look (font, height, rounded-2xl) and the wrapper is exactly as tall`,
    Object.values(geo).every(Boolean),
    JSON.stringify(geo)
  );

  const tall = await page.evaluate(() =>
    [...document.querySelectorAll('[data-slot=glass-field]')]
      .filter(
        (w) =>
          Math.abs(
            w.getBoundingClientRect().height -
              w.querySelector('input,textarea')!.getBoundingClientRect().height
          ) >= 0.5
      )
      .map((w) => w.querySelector('input,textarea')?.getAttribute('data-probe') ?? 'row')
  );
  check(
    `${run} (b): every wrapper is exactly as tall as its control (no line-box gap under an inline input or textarea)`,
    tall.length === 0,
    tall.join(' ')
  );

  // Behaviour: values, forms, keyboard, clear button, addons.
  await page.click(probeSel('plain'));
  await page.keyboard.type('Aphex');
  check(`${run} (c): typing reaches the bound value`, (await text(page, 'v-plain')) === 'Aphex');
  await page.keyboard.press('Enter');
  check(
    `${run} (c): Enter submits the form with the field's name and value`,
    await until(
      page,
      () => document.querySelector('[data-probe=v-submitted]')!.textContent === 'Aphex'
    )
  );
  await page.focus(probeSel('plain'));
  const focusRing = await ring(page, 'plain');
  check(
    `${run} (d): the focus ring shows on the glass (pseudo-element ring from --ring)`,
    focusRing !== 'none' && focusRing.includes('0px 0px 0px'),
    focusRing
  );
  const twice = await outlines(page, 'plain');
  check(
    `${run} (d): the glass ring is the only ring (the field's own outline is clear)`,
    twice.control === '' && twice.body === '',
    JSON.stringify(twice)
  );
  await shot(page, run, 'd-focus');
  await page.focus(probeSel('typed'));
  await page.keyboard.press('Tab');
  const tabbed = await page.evaluate(() => document.activeElement?.getAttribute('data-probe'));
  check(`${run} (d): Tab moves on to the next field`, tabbed === 'invalid', String(tabbed));
  const invalid = await ring(page, 'invalid');
  const textarea = await ring(page, 'textarea-invalid');
  const groupInvalid = await ring(page, 'group-invalid');
  const okRing = await ring(page, 'typed');
  check(
    `${run} (d): aria-invalid shows a destructive ring on Input, Textarea and a group, and a valid blurred field none`,
    [invalid, textarea, groupInvalid].every((r) => r !== 'none') &&
      okRing === 'none' &&
      invalid !== focusRing,
    JSON.stringify({ invalid, textarea, groupInvalid, okRing })
  );
  await shot(page, run, 'd-invalid');
  await page.focus(probeSel('group-input'));
  check(
    `${run} (d): a focused group input rings its group`,
    (await ring(page, 'group')) !== 'none'
  );
  await page.focus(probeSel('search'));
  check(
    `${run} (d): a focused search field rings its capsule`,
    (await ring(page, 'search')) !== 'none'
  );
  check(
    `${run} (d): the disabled field is dimmed as a whole and cannot be focused`,
    await page.evaluate(() => {
      const host = window.__fieldsProbe.host('disabled')!;
      const input = document.querySelector('[data-probe=disabled]') as HTMLInputElement;
      input.focus();
      return (
        getComputedStyle(host).opacity === '0.5' &&
        getComputedStyle(input).opacity === '1' &&
        document.activeElement !== input
      );
    })
  );

  await page.click(probeSel('search'));
  await page.keyboard.type('Boards');
  const clearBtn =
    '[data-slot=search-field]:has([data-probe=search]) button[aria-label="Clear search"]';
  const showsClear = await until(page, (s) => !!document.querySelector(s), clearBtn);
  const clearInside = await page.evaluate((s) => {
    const btn = document.querySelector(s) as HTMLElement;
    const host = btn.closest('[data-slot=search-field]')!;
    const box = btn.getBoundingClientRect();
    return (
      btn.firstElementChild !== null &&
      host.contains(document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2))
    );
  }, clearBtn);
  check(
    `${run} (e): the search clear button appears with a query and is clickable over the glass`,
    showsClear && clearInside
  );
  await shot(page, run, 'e-search-typed');
  await page.click(clearBtn);
  const afterClear = await page.evaluate(() => ({
    focus: document.activeElement?.getAttribute('data-probe'),
    value: (document.querySelector('[data-probe=search]') as HTMLInputElement).value
  }));
  check(
    `${run} (e): the clear button empties the query, runs onclear and gives the caret back`,
    afterClear.value === '' &&
      afterClear.focus === 'search' &&
      (await text(page, 'v-cleared')) === '1',
    JSON.stringify(afterClear)
  );

  await page.click(probeSel('group-button'));
  check(
    `${run} (f): a button in a group addon still works`,
    (await text(page, 'v-cleared')) === '2'
  );
  await page.mouse.click(
    ...(await page.evaluate(() => {
      const box = document
        .querySelector('[data-probe=group] [data-align=inline-start]')!
        .getBoundingClientRect();
      return [box.left + box.width / 2, box.top + box.height / 2] as [number, number];
    }))
  );
  check(
    `${run} (f): pressing a group's addon focuses its input`,
    await page.evaluate(() => document.activeElement?.getAttribute('data-probe') === 'group-input')
  );
  await page.keyboard.type('https://x.y');
  check(
    `${run} (f): a group's input binds its value`,
    (await text(page, 'v-url')) === 'https://x.y'
  );
  await page.click(probeSel('textarea'));
  await page.keyboard.press('Control+End');
  await page.keyboard.type('!');
  check(
    `${run} (f): a Textarea takes input and binds`,
    (await text(page, 'v-note')) === 'A few lines\nof notes.!'
  );

  // Legible text: the text's colour follows the tone the glass reports.
  const tones = await page.evaluate(
    (names) =>
      names.map((n) => {
        const host = window.__fieldsProbe.host(n)!;
        const control = host.querySelector('input,textarea') as HTMLElement;
        return [n, host.getAttribute('data-glass-tone'), getComputedStyle(control).color] as const;
      }),
    BODIES.filter((n) => !n.endsWith('invalid'))
  );
  const toneOk = tones.every(([, tone, color]) =>
    tone === 'dark'
      ? color === 'rgb(255, 255, 255)'
      : tone === 'light'
        ? color === 'rgb(23, 23, 23)'
        : false
  );
  check(
    `${run} (g): the field's text takes the glass's tone (white on dark, near-black on light)`,
    toneOk,
    tones.map((t) => t.join(':')).join(' ')
  );

  // Host count on a page with many fields: only those near the viewport hold glass.
  const count = () =>
    page.evaluate(() => {
      const hosts = document.querySelectorAll(
        '[data-glass-field] > canvas:first-child, [data-glass-host] > canvas:first-child'
      ).length;
      const fields = document.querySelectorAll('[data-glass-field]').length;
      const canvasHosts = [...document.querySelectorAll('[data-glass-field]')].filter(
        (el) => el.firstElementChild?.tagName === 'CANVAS'
      ).length;
      const near = [...document.querySelectorAll('[data-glass-field]')].filter((el) => {
        const r = el.getBoundingClientRect();
        return r.bottom > -120 && r.top < innerHeight + 120;
      }).length;
      return {
        hosts,
        fields,
        canvasHosts,
        near,
        total: document.querySelectorAll(
          '[data-slot=glass-field],[data-slot=search-field],[data-slot=input-group]'
        ).length
      };
    });
  await page.evaluate(() => scrollTo(0, 0));
  await page.waitForTimeout(800);
  const top = await count();
  await page.evaluate(() => scrollTo(0, document.body.scrollHeight));
  await page.waitForTimeout(800);
  const bottom = await count();
  check(
    `${run} (h): glass hosts are bounded by the viewport, not by the number of fields`,
    top.canvasHosts === top.near &&
      bottom.canvasHosts === bottom.near &&
      top.canvasHosts < top.total &&
      bottom.canvasHosts < bottom.total,
    JSON.stringify({ top, bottom })
  );
  await shot(page, run, 'h-bottom');

  check(`${run} (i): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}

// ── The theme off ────────────────────────────────────────────────────────────────────────────────
{
  const run: Run = 'off';
  const { page, errors, done } = await open(run);
  check(
    `${run}: the Glass theme is off`,
    !(await page.evaluate(() => document.documentElement.hasAttribute('data-mh-glass')))
  );
  const found = await page.evaluate(() => {
    const marks: string[] = [];
    for (const n of document.querySelectorAll('*')) {
      if (n.tagName === 'CANVAS') marks.push('<canvas>');
      if (n.getAttribute('data-slot') === 'glass-field') marks.push('glass-field');
      for (const a of n.getAttributeNames()) if (/^data-(mh-)?glass/.test(a)) marks.push(a);
    }
    return marks;
  });
  check(
    `${run} (j): no canvas, no wrapper, no data-glass marks anywhere`,
    found.length === 0,
    found.join(' ')
  );
  const html = await page.evaluate(
    () =>
      document.querySelector('form')!.outerHTML.replaceAll('><', '>\n<') +
      '\n' +
      document.querySelector('[data-probe=many]')!.outerHTML.replaceAll('><', '>\n<')
  );
  writeFileSync(join(out, 'off.html'), html);
  if (baseline && existsSync(baseline)) {
    const same = strip(html) === strip(readFileSync(baseline, 'utf8'));
    check(
      `${run} (j): the markup equals the baseline captured before the theme (comment anchors aside)`,
      same
    );
  } else {
    console.log('SKIP  off (j): no baseline file given');
  }
  await page.click(probeSel('plain'));
  await page.keyboard.type('ok');
  check(`${run} (j): typing works`, (await text(page, 'v-plain')) === 'ok');
  await shot(page, run, 'a-fields');
  check(`${run} (i): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}

// ── The theme on, without WebGL2 ─────────────────────────────────────────────────────────────────
{
  const run: Run = 'no-webgl2';
  const { page, errors, done } = await open(run);
  await page.waitForTimeout(1500);
  const states: Record<string, Awaited<ReturnType<typeof glassState>>> = {};
  for (const n of BODIES) states[n] = await glassState(page, n);
  check(
    `${run} (k): nothing is drawn (no host ready or painted)`,
    BODIES.every((n) => states[n] && !states[n]!.ready && !states[n]!.painted),
    JSON.stringify(Object.fromEntries(BODIES.map((n) => [n, states[n]?.ready])))
  );
  check(
    `${run} (k): the app's own field look stays: a filled control with its border, a group and a search field with their fill`,
    ['plain', 'textarea', 'invalid', 'search-type'].every(
      (n) =>
        states[n]!.controlBg !== 'rgba(0, 0, 0, 0)' &&
        states[n]!.controlBorder !== 'rgba(0, 0, 0, 0)'
    ) &&
      states.group!.hostBg !== 'rgba(0, 0, 0, 0)' &&
      states.search!.hostBg !== 'rgba(0, 0, 0, 0)',
    JSON.stringify({
      plain: states.plain,
      group: states.group?.hostBg,
      search: states.search?.hostBg
    })
  );
  await page.focus(probeSel('plain'));
  const own = await outlines(page, 'plain');
  check(
    `${run} (k): focus shows the field's own ring, and no pseudo-element ring is added`,
    own.control !== '' && (await ring(page, 'plain')) === 'none',
    JSON.stringify(own)
  );
  await page.focus(probeSel('group-input'));
  check(
    `${run} (k): a focused group keeps its own ring`,
    (await outlines(page, 'group-input')).body !== '' && (await ring(page, 'group')) === 'none'
  );
  await page.click(probeSel('search'));
  await page.keyboard.type('x');
  check(
    `${run} (k): typing and the clear button work`,
    (await until(
      page,
      () => !!document.querySelector('[data-slot=search-field] button[aria-label="Clear search"]')
    )) &&
      (await page.click(
        '[data-slot=search-field]:has([data-probe=search]) button[aria-label="Clear search"]'
      ),
      (await text(page, 'v-query')) === '')
  );
  await shot(page, run, 'a-fields');
  check(`${run} (i): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}

// ── The theme on, under reduced motion ───────────────────────────────────────────────────────────
{
  const run: Run = 'reduced';
  const { page, errors, done } = await open(run);
  check(`${run} (l): the fields are glass`, await allReady(page));
  await page.click(probeSel('plain'));
  await page.keyboard.type('calm');
  check(`${run} (l): typing works`, (await text(page, 'v-plain')) === 'calm');
  check(
    `${run} (l): the ring shows with no transition`,
    (await ring(page, 'plain')) !== 'none' &&
      parseFloat(
        await page.evaluate(
          () => getComputedStyle(window.__fieldsProbe.host('plain')!, '::after').transitionDuration
        )
      ) < 0.001
  );
  await shot(page, run, 'a-fields');
  check(`${run} (i): no page errors`, errors.length === 0, errors.join(' | ').slice(0, 400));
  await done();
}

await browser.close();
console.log(failed ? `\n${failed} FAILED` : '\nALL PASSED');
process.exit(failed ? 1 : 0);
