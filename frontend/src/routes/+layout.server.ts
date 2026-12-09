import { getVersion } from '#lib/api-client.ts';
import type { LayoutServerLoad } from './$types';

// Marketing root layout — dynamic so cookie-based behavior remains an option later.
export const prerender = false;

// Fetch the running build's version once during SSR and expose it as layout data so SSR routes
// (marketing nav/footer, structured data) render the real semver. Skip the `(app)` group even
// though `(app)/+layout.ts` sets `ssr = false` (SvelteKit still runs server loads on Node), so
// app startup never blocks on `/api/version`; `appVersionStore` loads it asynchronously after
// mount instead. Read `route.id` untracked so SvelteKit does not register a dependency and
// re-run this load via `__data.json` on client-side navigations. Falls back to null on failure
// so the nav degrades gracefully rather than breaking the page.
export const load: LayoutServerLoad = async ({ fetch, route, untrack }) => {
  if (untrack(() => route.id)?.startsWith('/(app)')) {
    return { appVersion: null };
  }
  let appVersion: string | null = null;
  try {
    appVersion = await getVersion(fetch);
  } catch {
    appVersion = null;
  }
  return { appVersion };
};
