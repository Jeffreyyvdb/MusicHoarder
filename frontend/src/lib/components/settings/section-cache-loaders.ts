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

/** The keys of `Cache` whose value is a flag, and so can hold "loaded" or "failed". */
type FlagKey<Cache> = {
  [K in keyof Cache]-?: Cache[K] extends boolean ? K : never;
}[keyof Cache];

/**
 * Builds the loader for one endpoint of a section cache. A failure is only recorded while nothing is
 * loaded yet, so a background refresh that fails keeps the healthy value.
 */
function cacheLoader<Cache, Key extends keyof Cache>(
  value: Key,
  loaded: FlagKey<Cache>,
  failed: FlagKey<Cache>
) {
  return async (
    cache: Cache,
    fetcher: () => Promise<NonNullable<Cache[Key]>>,
    isCancelled?: () => boolean
  ): Promise<boolean> => {
    const setFlag = (key: FlagKey<Cache>, on: boolean) => {
      cache[key] = on as Cache[FlagKey<Cache>];
    };
    try {
      const answer = await fetcher();
      if (isCancelled?.()) return false;
      cache[value] = answer;
      setFlag(loaded, true);
      setFlag(failed, false);
      return true;
    } catch {
      if (!isCancelled?.() && !cache[loaded]) setFlag(failed, true);
      return false;
    }
  };
}

export const fetchAndCacheSpotifyCredentials = cacheLoader<SourcesSectionCache, 'savedCredentials'>(
  'savedCredentials',
  'spotifyCredentialsLoaded',
  'spotifyCredentialsFailed'
);
export const fetchAndCacheSpotifyStatus = cacheLoader<SourcesSectionCache, 'spotifyStatus'>(
  'spotifyStatus',
  'spotifyStatusLoaded',
  'spotifyStatusFailed'
);
export const fetchAndCacheStagedStatus = cacheLoader<SourcesSectionCache, 'stagedSnapshot'>(
  'stagedSnapshot',
  'stagedStatusLoaded',
  'stagedStatusFailed'
);
export const fetchAndCacheSoulseekStatus = cacheLoader<SourcesSectionCache, 'soulseekStatus'>(
  'soulseekStatus',
  'soulseekLoaded',
  'soulseekFailed'
);
export const fetchAndCacheSyncStatus = cacheLoader<SourcesSectionCache, 'syncStatus'>(
  'syncStatus',
  'syncLoaded',
  'syncFailed'
);
export const fetchAndCacheStagedPreview = cacheLoader<SourcesSectionCache, 'stagedPreview'>(
  'stagedPreview',
  'stagedPreviewLoaded',
  'stagedPreviewFailed'
);
export const fetchAndCachePasskeys = cacheLoader<AccountSectionCache, 'passkeys'>(
  'passkeys',
  'passkeysLoaded',
  'passkeysFailed'
);
