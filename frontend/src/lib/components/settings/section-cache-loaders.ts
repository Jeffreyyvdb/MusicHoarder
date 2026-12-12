import type {
  PasskeyView,
  SoulseekStatus,
  SpotifyCredentialsResponse,
  SpotifyStatusResponse,
  StagedSourceReleasePreview,
  StagedSourceReleaseSnapshot,
  SyncStatus
} from '#lib/api-client.ts';
import type {
  AccountSectionCache,
  SourcesSectionCache
} from '#lib/components/settings/settings-state.svelte.ts';

export function syncSourcesLoadedFlag(cache: SourcesSectionCache): boolean {
  cache.loaded =
    cache.spotifyCredentialsLoaded &&
    cache.spotifyStatusLoaded &&
    cache.stagedStatusLoaded &&
    cache.soulseekLoaded &&
    cache.syncLoaded;
  return cache.loaded;
}

export function hasUnsettledSourcesEndpoints(cache: SourcesSectionCache): boolean {
  if (cache.loaded) return false;
  return (
    (!cache.spotifyCredentialsLoaded && !cache.spotifyCredentialsFailed) ||
    (!cache.spotifyStatusLoaded && !cache.spotifyStatusFailed) ||
    (!cache.stagedStatusLoaded && !cache.stagedStatusFailed) ||
    (!cache.soulseekLoaded && !cache.soulseekFailed) ||
    (!cache.syncLoaded && !cache.syncFailed)
  );
}

export async function fetchAndCacheSpotifyCredentials(
  cache: SourcesSectionCache,
  fetcher: () => Promise<SpotifyCredentialsResponse>,
  isCancelled?: () => boolean
): Promise<boolean> {
  try {
    const creds = await fetcher();
    if (isCancelled?.()) return false;
    cache.savedCredentials = creds;
    cache.spotifyCredentialsLoaded = true;
    cache.spotifyCredentialsFailed = false;
    return true;
  } catch {
    if (isCancelled?.()) return false;
    if (!cache.spotifyCredentialsLoaded) {
      cache.spotifyCredentialsFailed = true;
    }
    return false;
  }
}

export async function fetchAndCacheSpotifyStatus(
  cache: SourcesSectionCache,
  fetcher: () => Promise<SpotifyStatusResponse>,
  isCancelled?: () => boolean
): Promise<boolean> {
  try {
    const status = await fetcher();
    if (isCancelled?.()) return false;
    cache.spotifyStatus = status;
    cache.spotifyStatusLoaded = true;
    cache.spotifyStatusFailed = false;
    return true;
  } catch {
    if (isCancelled?.()) return false;
    if (!cache.spotifyStatusLoaded) {
      cache.spotifyStatusFailed = true;
    }
    return false;
  }
}

export async function fetchAndCacheStagedStatus(
  cache: SourcesSectionCache,
  fetcher: () => Promise<StagedSourceReleaseSnapshot>,
  isCancelled?: () => boolean
): Promise<boolean> {
  try {
    const snapshot = await fetcher();
    if (isCancelled?.()) return false;
    cache.stagedSnapshot = snapshot;
    cache.stagedStatusLoaded = true;
    cache.stagedStatusFailed = false;
    return true;
  } catch {
    if (isCancelled?.()) return false;
    if (!cache.stagedStatusLoaded) {
      cache.stagedStatusFailed = true;
    }
    return false;
  }
}

export async function fetchAndCacheSoulseekStatus(
  cache: SourcesSectionCache,
  fetcher: () => Promise<SoulseekStatus>,
  isCancelled?: () => boolean
): Promise<boolean> {
  try {
    const status = await fetcher();
    if (isCancelled?.()) return false;
    cache.soulseekStatus = status;
    cache.soulseekLoaded = true;
    cache.soulseekFailed = false;
    return true;
  } catch {
    if (isCancelled?.()) return false;
    if (!cache.soulseekLoaded) {
      cache.soulseekFailed = true;
    }
    return false;
  }
}

export async function fetchAndCacheSyncStatus(
  cache: SourcesSectionCache,
  fetcher: () => Promise<SyncStatus>,
  isCancelled?: () => boolean
): Promise<boolean> {
  try {
    const status = await fetcher();
    if (isCancelled?.()) return false;
    cache.syncStatus = status;
    cache.syncLoaded = true;
    cache.syncFailed = false;
    return true;
  } catch {
    if (isCancelled?.()) return false;
    if (!cache.syncLoaded) {
      cache.syncFailed = true;
    }
    return false;
  }
}

export async function fetchAndCacheStagedPreview(
  cache: SourcesSectionCache,
  fetcher: () => Promise<StagedSourceReleasePreview>,
  isCancelled?: () => boolean
): Promise<boolean> {
  try {
    const preview = await fetcher();
    if (isCancelled?.()) return false;
    cache.stagedPreview = preview;
    cache.stagedPreviewLoaded = true;
    cache.stagedPreviewFailed = false;
    return true;
  } catch {
    if (isCancelled?.()) return false;
    // Preserve an already-loaded healthy preview if a later background refresh fails.
    if (!cache.stagedPreviewLoaded) {
      cache.stagedPreviewFailed = true;
    }
    return false;
  }
}

export async function fetchAndCachePasskeys(
  cache: AccountSectionCache,
  fetcher: () => Promise<PasskeyView[]>
): Promise<boolean> {
  try {
    const list = await fetcher();
    cache.passkeys = list;
    cache.passkeysLoaded = true;
    cache.passkeysFailed = false;
    return true;
  } catch {
    if (!cache.passkeysLoaded) {
      cache.passkeysFailed = true;
    }
    return false;
  }
}
