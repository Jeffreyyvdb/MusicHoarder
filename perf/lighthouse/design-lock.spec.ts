import { expect, test } from '@playwright/test';

const PAGES = ['/', '/login', '/about', '/contact', '/privacy', '/delete-account'];
// Phones also at the densities they pick their image files with: an iPhone's 3x, a Pixel's 2.625x.
const VIEWPORTS = [
  { width: 390, height: 844, scale: 1 },
  { width: 390, height: 844, scale: 3 },
  { width: 412, height: 915, scale: 2.625 },
  { width: 1440, height: 900, scale: 1 }
];

for (const colorScheme of ['light', 'dark'] as const) {
  for (const { scale, ...viewport } of VIEWPORTS) {
    test.describe(`${colorScheme} ${viewport.width}@${scale}x`, () => {
      test.use({ colorScheme, viewport, deviceScaleFactor: scale });
      for (const path of PAGES) {
        test(path, async ({ page }) => {
          const failed: string[] = [];
          page.on('response', (r) => r.status() >= 500 && failed.push(`${r.status()} ${r.url()}`));
          await page.goto(path, { waitUntil: 'networkidle' });
          // Scroll to trigger lazy content, then wait for fonts and images.
          await page.evaluate(async () => {
            for (let y = 0; y < document.body.scrollHeight; y += 400) {
              window.scrollTo({ top: y, behavior: 'instant' });
              await new Promise((r) => setTimeout(r, 100));
            }
            window.scrollTo({ top: 0, behavior: 'instant' });
            await document.fonts.ready;
            const shown = [...document.images].filter((i) => i.checkVisibility());
            await Promise.all(
              shown.map((i) =>
                i.complete
                  ? 0
                  : new Promise((r) => {
                      i.addEventListener('load', r);
                      i.addEventListener('error', r);
                    })
              )
            );
            // They decode off the main thread, so a loaded one can still be missing from the shot.
            await Promise.all(shown.map((i) => i.decode()));
          });
          expect(failed, 'no server errors').toEqual([]);
          await expect(page).toHaveScreenshot({
            fullPage: true,
            animations: 'disabled',
            maxDiffPixelRatio: 0.001,
            scale: 'device'
          });
        });
      }
    });
  }
}
