import { getVersion } from '#lib/api-client.ts';
import type { LayoutLoad } from './$types';

// Marketing root layout — dynamic so cookie-based behavior remains an option later.
export const prerender = false;

// Fetch the running build's version once during SSR and expose it as layout data so SSR routes
// (marketing nav/footer, structured data) render the real semver. On the client (including the
// `(app)` group where ssr = false), return null immediately so startup never blocks on
// `/api/version`; `appVersionStore` loads it asynchronously after mount instead. Falls back to
// null on failure so the nav degrades gracefully rather than breaking the page.
export const load: LayoutLoad = async ({ fetch }) => {
  let appVersion: string | null = null;
  if (typeof window !== 'undefined') return { appVersion };
  try {
    appVersion = await getVersion(fetch);
  } catch {
    appVersion = null;
  }
  return { appVersion };
};
