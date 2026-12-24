import { apiFetch } from '#lib/api/core.ts';

/**
 * Starts a read-only demo session for signed-out visitors on public pages without pulling in the
 * full authenticated `api-client.ts` module.
 */
export async function signInAsDemo(): Promise<void> {
  const response = await apiFetch('/api/auth/demo-login', {
    method: 'POST',
    cache: 'no-store'
  });
  if (!response.ok) {
    throw new Error(`Demo login failed (${response.status})`);
  }
}
