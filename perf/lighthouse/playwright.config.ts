import { defineConfig } from '@playwright/test';

// URL=<site> bunx playwright test -c lighthouse     (from perf/; edge.mjs serves a local build)
export default defineConfig({
  testDir: '.',
  fullyParallel: true,
  workers: 6,
  reporter: 'line',
  // Docker networks coming and going abort requests (ERR_NETWORK_CHANGED). A real change fails twice.
  retries: 1,
  // A full-page shot of the landing page at 3x takes seconds.
  expect: { timeout: 25_000 },
  timeout: 60_000,
  use: {
    baseURL: process.env.URL,
    ignoreHTTPSErrors: true,
    // edge.mjs's certificate is self-signed, and a service worker needs one the browser trusts.
    launchOptions: {
      args: ['--ignore-certificate-errors'],
      ...(process.env.PERF_CHROMIUM && { executablePath: process.env.PERF_CHROMIUM })
    }
  }
});
