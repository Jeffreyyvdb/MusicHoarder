import { API_PREFIX } from '#lib/library-requests.ts';

/**
 * Starts a read-only demo session for signed-out visitors on public pages without pulling in the
 * full authenticated `api-client.ts` module.
 */
export async function signInAsDemo(): Promise<void> {
  const response = await fetch(`${API_PREFIX}/api/auth/demo-login`, {
    method: 'POST',
    cache: 'no-store'
  });
  if (!response.ok) {
    throw new Error(`Demo login failed (${response.status})`);
  }
}
