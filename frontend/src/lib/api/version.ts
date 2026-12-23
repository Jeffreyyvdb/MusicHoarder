import { throwIfFailed } from '#lib/api/core.ts';
import { API_PREFIX } from '#lib/library-requests.ts';

// The running build's version (clean semver, matching the GitHub release / Docker tag). Accepts an
// optional fetch so the root layout load can pass SvelteKit's instance (required during SSR).
export async function getVersion(fetchFn: typeof fetch = fetch, timeoutMs = 3000): Promise<string> {
  const response = await fetchFn(`${API_PREFIX}/api/version`, {
    cache: 'no-store',
    signal: AbortSignal.timeout(timeoutMs)
  });
  await throwIfFailed('/api/version', response);
  const body = (await response.json()) as { version: string };
  return body.version;
}

// Running build vs latest published release, from the backend's cached GitHub check. `latest` is null
// until the first successful poll (or when the check is disabled / GitHub is unreachable), in which
// case `updateAvailable` is false and no banner shows.
export interface LatestVersionInfo {
  current: string;
  latest: string | null;
  updateAvailable: boolean;
  releaseUrl: string | null;
  publishedAt: string | null;
}

export async function fetchLatestVersion(): Promise<LatestVersionInfo> {
  const response = await fetch(`${API_PREFIX}/api/version/latest`, { cache: 'no-store' });
  await throwIfFailed('/api/version/latest', response);
  return (await response.json()) as LatestVersionInfo;
}
