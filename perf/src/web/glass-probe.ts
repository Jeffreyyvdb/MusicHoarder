// Shared harness for the Glass theme probes: Chromium on SwiftShader, PASS/FAIL lines, waiting
// for a page condition, and collecting script errors.
import { chromium, type Browser, type BrowserContext, type Page } from 'playwright-core';

export type Run = 'on' | 'off' | 'no-webgl2' | 'reduced';

export let failed = 0;
export function check(name: string, ok: boolean, detail = ''): void {
  if (!ok) failed++;
  console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? `  — ${detail}` : ''}`);
}

export async function launchGlassBrowser(): Promise<Browser> {
  return chromium.launch({
    ...(process.env.PERF_CHROMIUM ? { executablePath: process.env.PERF_CHROMIUM } : {}),
    args: [
      '--use-gl=angle',
      '--use-angle=swiftshader',
      '--enable-unsafe-swiftshader',
      '--ignore-gpu-blocklist'
    ]
  });
}

export function until(timeout: number) {
  return (page: Page, fn: (arg: string) => unknown, arg = '', wait = timeout): Promise<boolean> =>
    page
      .waitForFunction(fn, arg, { timeout: wait })
      .then(() => true)
      .catch(() => false);
}

export function watchErrors(
  page: Page,
  errors: string[],
  ignore: RegExp = /Failed to load resource/
): void {
  page.on('pageerror', (e) => errors.push(`pageerror: ${e.message.slice(0, 200)}`));
  page.on('console', (m) => {
    if (m.type() === 'error' && !ignore.test(m.text())) errors.push(m.text().slice(0, 200));
  });
}

export async function stubNoWebgl2(context: BrowserContext): Promise<void> {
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

/** The painted test, installed by each probe's own init script after this one. */
export async function installPainted(
  context: BrowserContext,
  key: '__fieldsProbe' | '__probe' | '__overlays'
): Promise<void> {
  await context.addInitScript((name) => {
    const current =
      (
        window as unknown as Record<
          string,
          { painted?: (canvas: Element | null | undefined) => boolean }
        >
      )[name] ?? {};
    current.painted = (canvas) => {
      if (!(canvas instanceof HTMLCanvasElement) || !canvas.width || !canvas.height) return false;
      const pixels = canvas.getContext('2d')?.getImageData(0, 0, canvas.width, canvas.height).data;
      for (let i = 3; i < (pixels?.length ?? 0); i += 4) if (pixels?.[i]) return true;
      return false;
    };
    (
      window as unknown as Record<
        string,
        { painted?: (canvas: Element | null | undefined) => boolean }
      >
    )[name] = current;
  }, key);
}

export async function finishProbe(browser: Browser): Promise<never> {
  await browser.close();
  console.log(failed ? `\n${failed} FAILED` : '\nALL PASSED');
  process.exit(failed ? 1 : 0);
}
