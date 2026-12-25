import { throwIfFailed } from '#lib/api/core.ts';
import { API_PREFIX } from '#lib/library-requests.ts';

export type AuthRole = 'Admin' | 'Demo' | 'Member';

export interface AuthMe {
  id: string;
  email: string;
  role: AuthRole;
  displayName: string | null;
  hasPassword?: boolean;
  emailDeliveryConfigured?: boolean;
  downloadsEnabled?: boolean;
}

export async function fetchCurrentUser(): Promise<AuthMe | null> {
  const response = await fetch(`${API_PREFIX}/api/auth/me`, { cache: 'no-store' });
  if (response.status === 401) return null;
  await throwIfFailed('/api/auth/me', response);
  return (await response.json()) as AuthMe;
}
