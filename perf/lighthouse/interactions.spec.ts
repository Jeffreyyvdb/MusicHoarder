import { expect, test } from '@playwright/test';

// What must keep working on the public pages while they get faster.
test.use({ viewport: { width: 1440, height: 900 } });

test.beforeEach(async ({ page }) => {
  page.on('pageerror', (error) => {
    throw error;
  });
  await page.goto('/', { waitUntil: 'networkidle' });
});

test('nav section link scrolls to its section', async ({ page }) => {
  await page.getByRole('navigation', { name: 'Main' }).getByText('Review').click();
  await expect(page).toHaveURL(/#review$/);
  await expect(page.locator('#review')).toBeInViewport();
});

test('theme menu switches to dark and back, and picks the matching hero', async ({ page }) => {
  const toggle = page
    .getByRole('navigation', { name: 'Main' })
    .getByRole('button', { name: /theme/i });
  await toggle.click();
  await page
    .getByRole('menuitem', { name: 'Dark' })
    .or(page.getByRole('menuitemradio', { name: 'Dark' }))
    .click();
  await expect(page.locator('html')).toHaveClass(/dark/);
  await expect(page.locator('.mh-shot-override-dark')).toBeVisible();
  await expect(page.locator('.mh-shot-system')).toBeHidden();
  await page.reload();
  await expect(page.locator('html')).toHaveClass(/dark/);
});

test('copy button copies the command', async ({ page, context }) => {
  await context.grantPermissions(['clipboard-read', 'clipboard-write']);
  await page.getByRole('button', { name: 'Copy' }).first().click();
  await expect(page.getByRole('button', { name: 'Copied' })).toBeVisible();
  const command = await page
    .getByRole('region', { name: /command$/ })
    .first()
    .textContent();
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(command);
});

test('Sign in and the footer links navigate without a reload', async ({ page }) => {
  await page.evaluate(() => Object.assign(window, { stayed: true }));
  await page.getByRole('link', { name: 'Privacy' }).click();
  await expect(page).toHaveURL(/\/privacy$/);
  await page.getByRole('link', { name: 'Sign in' }).click();
  await expect(page).toHaveURL(/\/login$/);
  await expect(page.locator('input[type=email]')).toBeVisible();
  expect(await page.evaluate(() => 'stayed' in window)).toBe(true);
});

test('the demo button starts a demo sign-in', async ({ page }) => {
  const request = page.waitForRequest((r) => r.method() === 'POST' && /demo/.test(r.url()));
  await page.getByRole('main').getByRole('button', { name: 'Try the live demo' }).first().click();
  await request;
});

test('analytics records the page view', async ({ page }) => {
  test.skip(!(await page.locator('script[data-website-id]').count()), 'no analytics configured');
  const sent = page.waitForRequest(/\/api\/send$/);
  await page.reload();
  const { url } = (await sent).postDataJSON().payload;
  expect(new URL(url, page.url()).pathname).toBe('/');
});
