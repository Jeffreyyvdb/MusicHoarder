import { redirect } from '@sveltejs/kit';
import { probeSession } from '#lib/server/session.ts';
import { APP_HOME } from '#lib/app-home.ts';
import { isAdmin } from '#lib/auth/capabilities.ts';
import type { PageServerLoad } from './$types';

/**
 * Admin-only setup wizard gate.
 * - Unauthenticated visitors go to /login.
 * - Authenticated non-admin / demo users go to APP_HOME.
 * - Admins may visit /setup right after creating their account or relaunch it later from Settings.
 */
export const load: PageServerLoad = async ({ request }) => {
  const probe = await probeSession(request.headers.get('cookie'), {
    userAgent: request.headers.get('user-agent'),
    timeoutMs: 4000
  });

  if (probe.status !== 'authenticated') {
    redirect(303, '/login');
  }

  if (!isAdmin(probe.user)) {
    redirect(303, APP_HOME);
  }

  return {
    user: probe.user
  };
};
