import { redirect } from '@sveltejs/kit';
import { probeSession, probeSetupStatus } from '#lib/server/session.ts';
import { APP_HOME } from '#lib/app-home.ts';
import { isDemo } from '#lib/auth/capabilities.ts';
import type { PageServerLoad } from './$types';

/**
 * Send owners who already have a valid session straight into the app. Without this, /login
 * happily re-authenticates someone who was never signed out — which is exactly what makes the
 * app feel like it forgets you on every visit.
 *
 * Three deliberate exceptions:
 *  - a Demo session still gets the form, since it's the only way to sign in as the owner from a
 *    stale demo tab (see the demo passkey fix in #204);
 *  - `?switch` opts out of the redirect entirely, so a signed-in owner can still reach the form;
 *  - `?reauth=1` renders the login form so users can refresh stale proxy or session cookies when
 *    recovering expired offline downloads.
 */
export const load: PageServerLoad = async ({ request, url }) => {
  // The app shell (mobile/) adds this to its user agent. It cannot use passkeys (see
  // isPasskeySupported), so the page words its sign-in without them from the first frame.
  const inApp = /\bMusicHoarderApp\b/.test(request.headers.get('user-agent') ?? '');
  const [probe, setupStatus] = await Promise.all([
    probeSession(request.headers.get('cookie'), {
      userAgent: request.headers.get('user-agent'),
      timeoutMs: 4000
    }),
    probeSetupStatus({ timeoutMs: 4000 })
  ]);

  if (url.searchParams.has('switch')) {
    // "Add account" mode: the form renders even while signed in, with a banner explaining the
    // current account stays signed in (the account switcher parks it on login).
    return {
      inApp,
      switching: true,
      currentUser: probe.status === 'authenticated' ? probe.user : null,
      setupRequired: false,
      passwordLoginEnabled: setupStatus.passwordLoginEnabled
    };
  }

  // Members share the admin's front door: both land on the Listen home (the endpoints scope to
  // the caller). Asked through isDemo, never the wire role string, which is legacy vocabulary.
  if (
    probe.status === 'authenticated' &&
    !isDemo(probe.user) &&
    url.searchParams.get('reauth') !== '1'
  ) {
    throw redirect(303, APP_HOME);
  }

  return {
    inApp,
    switching: false,
    currentUser: null,
    setupRequired: setupStatus.setupRequired,
    passwordLoginEnabled: setupStatus.passwordLoginEnabled
  };
};
