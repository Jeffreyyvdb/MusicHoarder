// Checks a deployed instance (a PR preview, or production) for what the Modern Web Guidance audit
// put in place, in headless Chromium: the security headers, the report-only CSP and its report
// endpoint, the landing hero's loading, the login field's passkey autofill, focus outlines under
// forced colors, and — signed in as the demo account — one <main> and only native progress bars on
// the app pages, with no CSP violations or script errors anywhere.
//
//   node src/web/preview-checks.ts https://pr-123-preview.example.com
//
// Prints one PASS/FAIL line per check and exits 1 when any fails. Runs under Node (like run.ts),
// since Playwright loses its browser pipe under Bun. Chromium: PERF_CHROMIUM, else the one
// `node node_modules/playwright-core/cli.js install chromium` puts in place.
import {
  chromium,
  type Browser,
  type BrowserContext,
  type Page,
  type Response
} from 'playwright-core';

const base = (process.argv[2] ?? '').replace(/\/+$/, '');
if (!/^https?:\/\//.test(base)) {
  console.error('Usage: node src/web/preview-checks.ts <base url>');
  process.exit(64);
}

const results: { name: string; ok: boolean }[] = [];
function check(name: string, ok: boolean, detail = ''): void {
  results.push({ name, ok });
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? `  — ${detail}` : ''}`);
}

async function finish(browser?: Browser): Promise<never> {
  await browser?.close();
  const failed = results.filter((r) => !r.ok).length;
  console.log(`\n${results.length - failed} passed, ${failed} failed`);
  process.exit(failed ? 1 : 0);
}

// ── 1. Response headers ──────────────────────────────────────────────────────────────────────────
const isHttps = base.startsWith('https://');
for (const path of ['/', '/login', '/api/mh/api/auth/me']) {
  const res = await fetch(base + path, { headers: { accept: 'text/html' }, redirect: 'manual' });
  const h = res.headers;
  const want: Record<string, (v: string | null) => boolean> = {
    'x-content-type-options': (v) => v === 'nosniff',
    'referrer-policy': (v) => v === 'strict-origin-when-cross-origin',
    'x-frame-options': (v) => v === 'DENY',
    'content-security-policy': (v) => !!v?.includes("frame-ancestors 'none'"),
    'cross-origin-opener-policy': (v) => v === 'same-origin-allow-popups',
    'permissions-policy': (v) => !!v?.includes('camera=()'),
    ...(isHttps
      ? { 'strict-transport-security': (v: string | null) => /^max-age=\d+/.test(v ?? '') }
      : {})
  };
  const wrong = Object.entries(want)
    .filter(([name, ok]) => !ok(h.get(name)))
    .map(([name]) => name);
  check(
    `headers on ${path} (${res.status})`,
    wrong.length === 0,
    wrong.length ? `missing or wrong: ${wrong.join(', ')}` : ''
  );
  if (!path.startsWith('/api/')) {
    const policy = h.get('content-security-policy-report-only') ?? '';
    check(
      `report-only CSP on ${path}`,
      /script-src [^;]*'nonce-/.test(policy) &&
        policy.includes('report-uri /api/csp-report') &&
        (h.get('reporting-endpoints') ?? '').includes('/api/csp-report'),
      policy ? '' : 'no Content-Security-Policy-Report-Only header'
    );
  }
}

// ── 2. CSP report endpoint ───────────────────────────────────────────────────────────────────────
{
  const res = await fetch(base + '/api/csp-report', {
    method: 'POST',
    headers: { 'content-type': 'application/csp-report' },
    body: JSON.stringify({
      'csp-report': {
        'document-uri': `${base}/preview-checks`,
        'effective-directive': 'img-src',
        'blocked-uri': 'inline',
        disposition: 'report'
      }
    })
  });
  check('POST /api/csp-report answers 204', res.status === 204, `got ${res.status}`);
}

const browser = await chromium.launch(
  process.env.PERF_CHROMIUM ? { executablePath: process.env.PERF_CHROMIUM } : {}
);

interface Watched {
  page: Page;
  violations: string[];
  errors: string[];
}

/** A page that records CSP violations (report-only still fires the event) and script errors. */
async function watched(context: BrowserContext): Promise<Watched> {
  const page = await context.newPage();
  const violations: string[] = [];
  const errors: string[] = [];
  await page.exposeFunction('__mhCspViolation', (v: string) => violations.push(v));
  await page.addInitScript(() => {
    document.addEventListener('securitypolicyviolation', (e) =>
      (window as unknown as { __mhCspViolation: (v: string) => void }).__mhCspViolation(
        `${e.effectiveDirective} ${e.blockedURI} @ ${location.pathname}`
      )
    );
  });
  page.on('console', (m) => {
    if (m.type() === 'error') errors.push(m.text().slice(0, 160));
  });
  page.on('pageerror', (e) => errors.push(`pageerror: ${e.message.slice(0, 160)}`));
  return { page, violations, errors };
}

/** Failed resource loads (an API 401/404) are not script errors; they are reported, not counted. */
function scriptErrors(errors: string[]): string[] {
  return errors.filter((e) => !/Failed to load resource/.test(e));
}

async function backAfterDeployStaysInDocument(
  context: BrowserContext,
  cut: 'hang' | 'offline'
): Promise<void> {
  const phone = await context.newPage();
  await phone.setViewportSize({ width: 393, height: 852 });
  await phone.addInitScript(() => Object.defineProperty(navigator, 'standalone', { value: true }));
  const overview = phone.locator('[data-mh-content] a[href="/library"]').first();
  let deployNoticed = false;
  const result = await (async () => {
    await phone.goto(base + '/overview', { waitUntil: 'networkidle' });
    await overview.evaluate((el) => (el as HTMLElement).click());
    await phone.waitForURL('**/library');
    await phone.route('**/_app/version.json', (route) =>
      route.fulfill({ json: { version: 'newer-deploy' } })
    );
    await Promise.all([
      phone.waitForRequest('**/_app/version.json'),
      phone.evaluate(() => dispatchEvent(new Event('focus')))
    ]);
    await phone.getByText('A new version of MusicHoarder is ready').waitFor({ timeout: 5000 });
    deployNoticed = true;
    await phone.evaluate(() => {
      Object.assign(window, { __mhSameDocument: true });
    });
    if (cut === 'hang') await phone.route('**/*', () => {});
    else await context.setOffline(true);
    await phone.evaluate(() => history.back());
    await overview.waitFor({ timeout: 5000 });
    if (cut === 'offline') await phone.waitForTimeout(3000);
    return phone.evaluate(() => ({
      path: location.pathname,
      sameDocument: '__mhSameDocument' in window,
      offlinePage: document.title.startsWith('Offline')
    }));
  })().catch((e: unknown) => ({
    error: e instanceof Error ? e.message.split('\n')[0] : String(e)
  }));
  check(
    `Back with requests ${cut === 'hang' ? 'hanging' : 'failing (offline)'} after a deploy lands on the loaded Overview`,
    !('error' in result) &&
      result.path === '/overview' &&
      result.sameDocument &&
      !result.offlinePage,
    deployNoticed
      ? JSON.stringify(result)
      : `the faked deploy never raised the update toast: ${JSON.stringify(result)}`
  );
  await context.setOffline(false);
  await phone.close();
}

// ── 3. Landing and login, light and dark ─────────────────────────────────────────────────────────
for (const scheme of ['light', 'dark'] as const) {
  const context = await browser.newContext({
    colorScheme: scheme,
    viewport: { width: 1280, height: 900 }
  });
  await context.addInitScript(() => {
    if (document.body) {
      document.documentElement.dataset.firstDark = document.documentElement.classList.contains(
        'dark'
      )
        ? '1'
        : '0';
      return;
    }
    const observer = new MutationObserver(() => {
      if (!document.body) return;
      document.documentElement.dataset.firstDark = document.documentElement.classList.contains(
        'dark'
      )
        ? '1'
        : '0';
      observer.disconnect();
    });
    observer.observe(document.documentElement, { childList: true });
  });
  const { page, violations, errors } = await watched(context);
  const heroFiles = new Set<string>();
  page.on('request', (r) => {
    if (r.url().includes('/screenshots/hero')) heroFiles.add(r.url().split('/').pop() ?? '');
  });

  await page.goto(base + '/', { waitUntil: 'networkidle' });
  const landing = await page.evaluate(() => {
    const hero = [
      ...document.querySelectorAll<HTMLImageElement>('img[src*="/screenshots/hero"]')
    ].find((img) => img.offsetParent !== null);
    return {
      dark: document.documentElement.dataset.firstDark === '1',
      heroFile: hero?.currentSrc.split('/').pop() ?? null,
      fetchpriority: hero?.getAttribute('fetchpriority') ?? null,
      loading: hero?.getAttribute('loading') ?? null
    };
  });
  check(
    `[${scheme}] theme class matches the scheme on the first frame`,
    landing.dark === (scheme === 'dark')
  );
  const heroPattern = scheme === 'dark' ? /^hero-dark/ : /^hero(-\d+)?\.(avif|webp)$/;
  check(
    `[${scheme}] hero shows the theme's file, eager, high priority`,
    heroPattern.test(landing.heroFile ?? '') &&
      landing.fetchpriority === 'high' &&
      landing.loading === null,
    JSON.stringify(landing)
  );
  check(`[${scheme}] one hero file downloaded`, heroFiles.size === 1, [...heroFiles].join(', '));

  await page.goto(base + '/login', { waitUntil: 'networkidle' });
  if ((await page.locator('#setup-email').count()) > 0) {
    const emailAuto = await page.getAttribute('#setup-email', 'autocomplete');
    const passwordAuto = await page.getAttribute('#setup-password', 'autocomplete');
    check(
      `[${scheme}] first-run setup fields have expected autocomplete`,
      emailAuto === 'email' && passwordAuto === 'new-password',
      `email=${emailAuto}, password=${passwordAuto}`
    );
  } else {
    const autocomplete = await page.getAttribute('#login-email', 'autocomplete');
    check(
      `[${scheme}] login email field offers passkeys`,
      autocomplete === 'email webauthn',
      String(autocomplete)
    );
  }
  check(
    `[${scheme}] no CSP violations on / and /login`,
    violations.length === 0,
    violations.join(' | ')
  );
  check(
    `[${scheme}] no script errors on / and /login`,
    scriptErrors(errors).length === 0,
    scriptErrors(errors).join(' | ')
  );
  await context.close();
}

// ── 4. Focus outline under forced colors ─────────────────────────────────────────────────────────
for (const forcedColors of ['none', 'active'] as const) {
  const context = await browser.newContext({ forcedColors });
  const page = await context.newPage();
  await page.goto(base + '/login', { waitUntil: 'networkidle' });
  await page.locator('#setup-email, #login-email').first().focus();
  let focusedSubmit = false;
  for (let i = 0; i < 6; i++) {
    await page.keyboard.press('Tab');
    focusedSubmit = await page.evaluate(
      () => document.activeElement?.matches('button[type="submit"]') ?? false
    );
    if (focusedSubmit) break;
  }
  const style = await page.evaluate(() =>
    document.activeElement ? getComputedStyle(document.activeElement).outlineStyle : ''
  );
  check(
    `focused button outline, forced colors ${forcedColors}`,
    focusedSubmit && style !== 'none',
    `focusedSubmit=${focusedSubmit}, outline-style: ${style}`
  );
  await context.close();
}

// ── 5. App pages, signed in as the demo account ──────────────────────────────────────────────────
{
  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  const { page, violations, errors } = await watched(context);
  await page.goto(base + '/login', { waitUntil: 'networkidle' });
  const demo = page.getByRole('button', { name: /demo/i }).first();
  if ((await demo.count()) === 0) {
    check('demo sign-in available', false, 'no demo button on /login');
    await finish(browser);
  }
  const signedIn = await Promise.all([
    page.waitForURL((u) => !u.pathname.startsWith('/login'), { timeout: 30_000 }),
    demo.click()
  ]).then(
    () => true,
    () => false
  );
  check('demo sign-in', signedIn, new URL(page.url()).pathname);
  if (!signedIn) await finish(browser);

  // A Chromium (app) document preloads the library (frontend `#lib/server/library-preload`), and the
  // store's fetch() takes the preload: one Resource Timing entry per list, started by the `link`.
  // A second, `fetch`-initiated entry would mean the store asked for a different URL than the
  // header preloads, and every cold start downloads the library twice.
  {
    const libraryUrls = ['/api/mh/songs?includeDeleted=false', '/api/mh/api/albums'];
    const doc = await page.goto(base + '/overview', { waitUntil: 'networkidle' });
    const link = (await doc?.allHeaders())?.link ?? '';
    check(
      'app document preloads the library',
      libraryUrls.every((url) => link.includes(`<${url}>; rel=preload; as=fetch; crossorigin`)),
      link ? `Link: ${link}` : 'no Link header'
    );
    const initiators = await page.evaluate(
      (urls) =>
        urls.map((url) =>
          performance
            .getEntriesByType('resource')
            .filter((e) => {
              const u = new URL(e.name);
              return u.pathname + u.search === url;
            })
            .map((e) => (e as PerformanceResourceTiming).initiatorType)
        ),
      libraryUrls
    );
    check(
      'library preload used, downloaded once',
      initiators.every((list) => list.length === 1 && list[0] === 'link'),
      JSON.stringify(initiators)
    );
  }

  for (const path of [
    '/overview',
    '/library',
    '/artists',
    '/tracks',
    '/playlists',
    '/listening',
    '/inbox?tab=review',
    '/discover',
    '/wishlist',
    '/add',
    '/settings'
  ]) {
    // A page the demo may open must stay open and get every read it asks for. A failing music
    // source is not this check's business, so only the API's own refusals count.
    const refused: string[] = [];
    const onResponse = (res: Response) => {
      if (res.status() === 401 || res.status() === 403) refused.push(new URL(res.url()).pathname);
    };
    page.on('response', onResponse);
    await page.goto(base + path, { waitUntil: 'networkidle' });
    await page.waitForTimeout(500);
    page.off('response', onResponse);
    const info = await page.evaluate(() => ({
      path: location.pathname,
      mains: document.querySelectorAll('main').length,
      handMadeBars: document.querySelectorAll('[role="progressbar"]:not(progress)').length,
      progress: document.querySelectorAll('progress').length
    }));
    check(
      `${path}: one <main>, no hand-made progress bars`,
      info.mains === 1 && info.handMadeBars === 0,
      JSON.stringify(info)
    );
    check(
      `${path}: open to the demo`,
      info.path === new URL(path, base).pathname && refused.length === 0,
      JSON.stringify({ path: info.path, refused })
    );
  }
  {
    // Admin pages are not the demo's: the route guard sends it home.
    const reached: string[] = [];
    for (const path of [
      '/pipeline',
      '/manage',
      '/history',
      '/stats',
      '/quality',
      '/playlist-sync',
      '/shares',
      '/unused-files'
    ]) {
      await page.goto(base + path, { waitUntil: 'domcontentloaded' });
      // The guard runs in the browser, so the address changes only after the app shell has loaded.
      const home = page.waitForURL('**/overview', { timeout: 10_000, waitUntil: 'commit' });
      if (
        !(await home.then(
          () => true,
          () => false
        ))
      )
        reached.push(path);
    }
    check('demo: admin pages lead back to the Overview', reached.length === 0, reached.join(', '));
  }
  {
    // The instance's keys are admin-only: the demo, which any visitor can open, is folded away from them.
    await page.goto(base + '/settings?tab=instance', { waitUntil: 'networkidle' });
    await page.waitForTimeout(500);
    const leaked = await page.getByText('Keys and integrations').count();
    check(
      'demo: Settings hides Keys and integrations',
      leaked === 0 && !page.url().includes('tab=instance'),
      page.url()
    );
  }
  {
    type Reachable = { controls: string[]; heads: string[] };
    const reachable = (): Promise<Reachable> =>
      page.evaluate(() => {
        const interactive =
          'a[href], button, input, select, textarea, summary, [role="button"], [role="slider"], [role="tab"], [role="switch"], [role="checkbox"], [role="menuitem"], [tabindex]:not([tabindex="-1"])';
        const controls: string[] = [];
        const heads: string[] = [];
        for (const [selector, target, withRole] of [
          [interactive, controls, true],
          ['[data-mh-tracks-head] > *', heads, false]
        ] as const) {
          for (const el of document.querySelectorAll(selector)) {
            if (el.closest('[aria-hidden="true"], [inert]')) continue;
            if (!el.checkVisibility({ opacityProperty: true, visibilityProperty: true })) continue;
            const box = el.getBoundingClientRect();
            if (box.width <= 0 || box.height <= 0) continue;
            const label = (el.getAttribute('aria-label') ?? el.textContent ?? '')
              .replace(/\s+/g, ' ')
              .trim()
              .toLowerCase()
              .replace(/\d+:\d\d/g, '0:00');
            if (withRole) {
              target.push(`${el.getAttribute('role') ?? el.tagName.toLowerCase()}:${label}`);
            } else if (label) {
              target.push(label);
            }
          }
        }
        return { controls: [...new Set(controls)], heads };
      });
    const pause = page
      .locator('[data-mh-np="keys"]')
      .getByRole('button', { name: 'Pause', exact: true });
    const withSkin = async (on: boolean, ready: () => Promise<void>): Promise<Reachable> => {
      await page.evaluate((value) => localStorage.setItem('mh:hardware', value), on ? 'on' : 'off');
      await page.reload({ waitUntil: 'load' });
      await page.waitForFunction(
        (want) =>
          (document.documentElement.dataset.mhSkin === 'hardware') === want &&
          (!want ||
            getComputedStyle(document.documentElement).getPropertyValue('--mh-desk') !== ''),
        on
      );
      await ready();
      if (on && (await page.locator('[data-mh-np="keys"]').isVisible())) {
        await page.getByRole('region', { name: 'MH-1 Player' }).waitFor({ timeout: 5000 });
      }
      // The sidebar's shelves and version line arrive after the track list. A playing stream may
      // keep the network busy, so this wait is bounded.
      await page.waitForLoadState('networkidle', { timeout: 5000 }).catch(() => {});
      await page.waitForTimeout(500);
      const snapshot = await reachable();
      if (await pause.isVisible()) await pause.click();
      return snapshot;
    };
    const tracksList = async () => {
      await page.locator('[data-mh-tracks] > [role="listitem"]').first().waitFor();
    };
    // Preview databases have demo rows without their audio files. Serve a minute of silent
    // PCM so the browser can play a real stream and exercise the loaded player's controls.
    const audio = Buffer.alloc(44 + 60 * 8_000, 128);
    audio.write('RIFF', 0);
    audio.writeUInt32LE(audio.length - 8, 4);
    audio.write('WAVEfmt ', 8);
    audio.writeUInt32LE(16, 16);
    audio.writeUInt16LE(1, 20);
    audio.writeUInt16LE(1, 22);
    audio.writeUInt32LE(8_000, 24);
    audio.writeUInt32LE(8_000, 28);
    audio.writeUInt16LE(1, 32);
    audio.writeUInt16LE(8, 34);
    audio.write('data', 36);
    audio.writeUInt32LE(audio.length - 44, 40);
    const stream = /\/api\/mh\/songs\/\d+\/stream(?:\?|$)/;
    await page.route(stream, (route) => {
      const range = /^bytes=(\d+)-(\d*)$/.exec(route.request().headers().range ?? '');
      if (!range) return route.fulfill({ contentType: 'audio/wav', body: audio });
      const first = Number(range[1]);
      const last = range[2] ? Math.min(Number(range[2]), audio.length - 1) : audio.length - 1;
      return route.fulfill({
        status: 206,
        contentType: 'audio/wav',
        headers: { 'content-range': `bytes ${first}-${last}/${audio.length}` },
        body: audio.subarray(first, last + 1)
      });
    });
    const nowPlaying = (width: number, height: number, playing: boolean) => async () => {
      await page.setViewportSize({ width: 1280, height: 900 });
      const row = page.locator('[data-mh-tracks="wide"] > [role="listitem"]').first();
      if (playing) {
        await row.hover();
        await row.getByRole('button', { name: 'Play track', exact: true }).click();
        await row.getByRole('button', { name: 'Pause track', exact: true }).waitFor();
        await page
          .getByRole('button', { name: /Open now playing/ })
          .first()
          .click();
      } else {
        const main = row.locator('button[data-row-main]');
        await main.focus();
        await main.press('Enter');
      }
      await page.locator('[data-mh-np="keys"]').first().waitFor();
      await page.setViewportSize({ width, height });
      if (playing) await pause.waitFor();
    };
    const SKIN_SCENES: {
      name: string;
      width: number;
      height: number;
      ready: () => Promise<void>;
    }[] = [
      { name: 'tracks, 700 wide', width: 700, height: 900, ready: tracksList },
      { name: 'tracks, 1000 wide', width: 1000, height: 900, ready: tracksList },
      { name: 'tracks, 1200 wide', width: 1200, height: 900, ready: tracksList },
      { name: 'tracks, 1500 wide', width: 1500, height: 900, ready: tracksList },
      {
        name: 'Now Playing, browsed, 1280×800',
        width: 1280,
        height: 800,
        ready: nowPlaying(1280, 800, false)
      },
      {
        name: 'Now Playing, browsed, 390×844',
        width: 390,
        height: 844,
        ready: nowPlaying(390, 844, false)
      },
      {
        name: 'Now Playing, playing, 1280×800',
        width: 1280,
        height: 800,
        ready: nowPlaying(1280, 800, true)
      },
      {
        name: 'Now Playing, playing, 390×844',
        width: 390,
        height: 844,
        ready: nowPlaying(390, 844, true)
      }
    ];
    await page.setViewportSize({ width: 1280, height: 900 });
    await page.goto(base + '/tracks', { waitUntil: 'networkidle' });
    for (const scene of SKIN_SCENES) {
      await page.setViewportSize({ width: scene.width, height: scene.height });
      const result = await (async () => {
        const off = await withSkin(false, scene.ready);
        const on = await withSkin(true, scene.ready);
        return {
          controls: off.controls.filter((c) => !on.controls.includes(c)),
          heads: off.heads.filter((h) => !on.heads.includes(h)),
          counted: off.controls.length
        };
      })().catch((e: unknown) => ({
        error: e instanceof Error ? e.message.split('\n')[0] : String(e)
      }));
      if ('error' in result) {
        check(`skin keeps everything: ${scene.name}`, false, result.error);
      } else {
        const gone = [...result.controls, ...result.heads.map((h) => `column head "${h}"`)];
        check(
          `skin keeps everything: ${scene.name}`,
          gone.length === 0 && result.counted > 0,
          gone.length
            ? `missing with the hardware skin on: ${gone.slice(0, 12).join(' | ')}`
            : `${result.counted} controls`
        );
      }
    }
    await page.unroute(stream);
    await page.evaluate(() => localStorage.removeItem('mh:hardware'));
    await page.setViewportSize({ width: 1280, height: 900 });
  }

  // Installed iOS apps have no browser Back gesture. Exercise the interactive page stack:
  // cancelling must keep the route; committing must reveal live content and remove all copies.
  await page.setViewportSize({ width: 393, height: 852 });
  await page.addInitScript(() => Object.defineProperty(navigator, 'standalone', { value: true }));
  await page.goto(base + '/overview', { waitUntil: 'networkidle' });
  const swipeTargets = [
    { path: '/playlists', heading: 'Playlists' },
    { path: '/listening', heading: 'Listening' },
    { path: '/tracks', heading: 'Tracks' }
  ] as const;
  await page
    .locator(swipeTargets.map((t) => `[data-mh-content] a[href="${t.path}"]`).join(', '))
    .first()
    .waitFor();
  let swipeTarget: (typeof swipeTargets)[number] | null = null;
  for (const candidate of swipeTargets) {
    if ((await page.locator(`[data-mh-content] a[href="${candidate.path}"]`).count()) > 0) {
      swipeTarget = candidate;
      break;
    }
  }
  if (!swipeTarget) {
    throw new Error(
      `No swipe-back target link found on /overview (tried ${swipeTargets.map((t) => t.path).join(', ')})`
    );
  }
  const scrollTop = await page
    .locator('[data-mh-content] [data-scroll-area-viewport]')
    .first()
    .evaluate((el) => {
      el.scrollTop = el.scrollHeight;
      return el.scrollTop;
    });
  // Playwright's click would scroll this link back into view, changing the saved offset.
  await page
    .locator(`[data-mh-content] a[href="${swipeTarget.path}"]`)
    .first()
    .evaluate((el) => (el as HTMLElement).click());
  await page.waitForURL(`**${swipeTarget.path}`);
  await page.getByRole('heading', { name: swipeTarget.heading, exact: true }).first().waitFor();
  // The loading skeleton can be taller than the page that replaces it, which would move the
  // scroll offset under the gesture.
  await page.waitForFunction(
    () => !document.querySelector('[data-mh-content] [data-slot="skeleton"]')
  );
  const outgoingTop = await page
    .locator('[data-mh-content] [data-scroll-area-viewport]')
    .first()
    .evaluate((el) => {
      // A demo account's page may fit the screen, and then there is no offset to keep.
      (el.firstElementChild as HTMLElement).style.minHeight = '1600px';
      el.scrollTop = el.scrollHeight;
      return el.scrollTop;
    });
  const touch = (eventType: string, clientX: number) =>
    page.evaluate(
      ({ type, x }) => {
        const node = document.querySelector('[data-mh-content]')!;
        const point = new Touch({ identifier: 7, target: node, clientX: x, clientY: 300 });
        node.dispatchEvent(
          new TouchEvent(type, {
            bubbles: true,
            cancelable: true,
            touches: type === 'touchend' || type === 'touchcancel' ? [] : [point],
            changedTouches: [point]
          })
        );
        // Sample synchronously: the outgoing copy only lives for the 220ms settle.
        return [...document.querySelectorAll('[data-mh-back-preview]')]
          .at(-1)
          ?.querySelector('[data-scroll-area-viewport]')?.scrollTop;
      },
      { type: eventType, x: clientX }
    );
  await touch('touchstart', 5);
  await touch('touchmove', 180);
  const drag = await page.evaluate(() => {
    const node = document.querySelector<HTMLElement>('[data-mh-content]')!;
    const copy = document.querySelector<HTMLElement>('[data-mh-back-preview]');
    return {
      x: new DOMMatrix(getComputedStyle(node).transform).m41,
      inert: copy?.inert,
      hidden: copy?.getAttribute('aria-hidden'),
      scroll: copy?.querySelector('[data-scroll-area-viewport]')?.scrollTop
    };
  });
  check(
    'swipe Back follows the finger and reveals an inert page at its old scroll position',
    drag.x === 175 && drag.inert === true && drag.hidden === 'true' && drag.scroll === scrollTop,
    JSON.stringify(drag)
  );
  await touch('touchcancel', 180);
  await page.waitForFunction(() => !document.querySelector('[data-mh-back-preview]'));
  check('cancelled swipe Back keeps the page', new URL(page.url()).pathname === swipeTarget.path);
  await touch('touchstart', 5);
  await touch('touchmove', 220);
  const leavingTop = await touch('touchend', 220);
  check(
    'outgoing swipe copy keeps the bottom scroll offset',
    outgoingTop > 0 && leavingTop === outgoingTop,
    `${leavingTop} vs ${outgoingTop}`
  );
  await page.waitForURL('**/overview');
  await page.waitForFunction(
    () =>
      !document.querySelector('[data-mh-back-preview]') &&
      document.querySelector<HTMLElement>('[data-mh-content]')?.style.opacity === ''
  );
  check('committed swipe Back returns to the live page without lingering layers', true);

  check(
    'no CSP violations on app pages',
    violations.length === 0,
    [...new Set(violations)].slice(0, 6).join(' | ')
  );
  check(
    'no script errors on app pages',
    scriptErrors(errors).length === 0,
    scriptErrors(errors).slice(0, 6).join(' | ')
  );
  const failedLoads = errors.length - scriptErrors(errors).length;
  if (failedLoads) console.log(`note: ${failedLoads} failed resource loads (not counted)`);

  for (const cut of ['hang', 'offline'] as const)
    await backAfterDeployStaysInDocument(context, cut);
  await context.close();
}

await finish(browser);
