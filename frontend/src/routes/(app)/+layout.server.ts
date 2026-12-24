import { error, redirect } from '@sveltejs/kit';
import { probeSession, SESSION_COOKIE } from '#lib/server/session.ts';
import { APP_HOME } from '#lib/app-home.ts';
import { isPathAllowedFor } from '#lib/nav.ts';
import { SESSION_DEPENDENCY } from '#lib/auth/session-watch.ts';
import type { LayoutServerLoad } from './$types';

/**
 * Auth gate for every (app) route. Despite `(app)/+layout.ts` setting `ssr = false`, server load
 * functions still run on Node — that's where we want auth.
 *
 * Only a 401 from the API means "signed out". A timeout, a 5xx, or an API that is mid-restart
 * means "we couldn't check" — that surfaces an error page with a retry instead of a redirect to
 * /login, because bouncing to the sign-in form makes people re-authenticate a session that was
 * never actually invalid.
 *
 * It runs once per document load, NOT once per navigation: the pathname is read untracked, so
 * SvelteKit has no reason to re-run it (and make the browser wait on `__data.json` plus an API
 * round trip) before it can render the next page. Client-side navigations are guarded by the
 * universal load in `+layout.ts`, and `createSessionWatch` (`#lib/auth/session-watch.ts`) re-asks
 * about the session in the background, re-running this load through {@link SESSION_DEPENDENCY}
 * only when the API says it is gone.
 */
export const load: LayoutServerLoad = async ({ request, cookies, url, depends, untrack }) => {
  depends(SESSION_DEPENDENCY);
  const probe = await probeSession(request.headers.get('cookie'), {
    userAgent: request.headers.get('user-agent'),
    timeoutMs: 8000
  });

  if (probe.status === 'authenticated') {
    // What a non-admin may open is DERIVED from the nav groups they can see, so the sidebar and
    // this guard cannot disagree. Deep-linking outside it bounces home rather than rendering
    // pages full of empty or 403ing panels. Cosmetic only — the API enforces the real rules.
    const pathname = untrack(() => url.pathname);
    if (!isPathAllowedFor(pathname, probe.user)) {
      redirect(303, APP_HOME);
    }
    return { user: probe.user };
  }

  if (probe.status === 'anonymous') {
    // The cookie of a deleted account stays: it is the app's only proof that the songs it keeps
    // offline for that account may go (`#lib/auth/deleted-accounts.ts`).
    if (probe.accountDeleted) redirect(303, '/login?error=deleted');
    // Drop any stale cookie so the browser stops sending an invalid session. Deliberately only
    // the active-session cookie: the parked-accounts cookie (mh_session_alts) stays, so accounts
    // remembered by the switcher survive an active-session expiry — the next login parks/dedupes
    // against them server-side.
    cookies.delete(SESSION_COOKIE, { path: '/' });
    redirect(303, '/login');
  }

  error(503, "Couldn't reach MusicHoarder to check your session — you're still signed in.");
};
