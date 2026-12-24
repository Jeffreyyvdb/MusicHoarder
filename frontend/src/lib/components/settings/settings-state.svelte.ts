import {
  fetchProviderModules,
  fetchSettings,
  type AccountView,
  type AppAlertCategory,
  type PasskeyView,
  type ProviderCategoryDto,
  type ProviderModuleDto,
  type PurgeSnapshot,
  type ScrobblingStatusResponse,
  type SettingsResponse,
  type SoulseekStatus,
  type SpotifyCredentialsResponse,
  type SpotifyStatusResponse,
  type StagedSourceReleasePreview,
  type StagedSourceReleaseSnapshot,
  type SyncStatus
} from '#lib/api-client.ts';
import { createOptimisticCommitter } from '#lib/components/settings/optimistic.ts';
import type { PushState } from '#lib/push/web-push.ts';
import { featuresStore } from '#lib/stores/features.svelte.ts';
import { qualityProgressStore } from '#lib/stores/quality-progress.svelte.ts';

export type AccountSectionCache = {
  browserAccounts: AccountView[] | null;
  accountsFailed: boolean;
  passkeys: PasskeyView[];
  passkeysLoaded: boolean;
  passkeysFailed: boolean;
  pushStatus: PushState | null;
  pushAppAlertCategories: AppAlertCategory[] | null;
  pushLoadedForUserId: string | null;
  scrobblingStatus: ScrobblingStatusResponse | null;
  scrobblingLoaded: boolean;
  scrobblingFailed: boolean;
};

export type SourcesSectionCache = {
  loaded: boolean;
  savedCredentials: SpotifyCredentialsResponse | null;
  spotifyCredentialsLoaded: boolean;
  spotifyCredentialsFailed: boolean;
  spotifyStatus: SpotifyStatusResponse | null;
  spotifyStatusLoaded: boolean;
  spotifyStatusFailed: boolean;
  stagedSnapshot: StagedSourceReleaseSnapshot | null;
  stagedStatusLoaded: boolean;
  stagedStatusFailed: boolean;
  stagedPreview: StagedSourceReleasePreview | null;
  stagedPreviewLoaded: boolean;
  stagedPreviewFailed: boolean;
  stagedSeen: string | null;
  soulseekStatus: SoulseekStatus | null;
  soulseekLoaded: boolean;
  soulseekFailed: boolean;
  syncStatus: SyncStatus | null;
  syncLoaded: boolean;
  syncFailed: boolean;
};

export type OutputSectionCache = {
  loaded: boolean;
  purgeSnapshot: PurgeSnapshot | null;
  purgeSeen: string | null;
};

/** Text typed but not saved yet. `accountName` is null while the name is not being edited. */
export type SettingsDrafts = {
  clientId: string;
  clientSecret: string;
  passkeyName: string;
  accountName: string | null;
};

/**
 * Shared reactive state for `/settings` sections.
 *
 * Scoped per `SettingsV2` mount via `createSettingsState()` so in-session section switches reuse
 * cached responses without refetching while leaving `/settings` or running unit tests starts
 * clean. Deduplicates concurrent `fetchSettings` and `fetchProviderModules` calls across sections
 * and keeps cross-section `updateSettings` writes serialized in user order.
 */
export class SettingsState {
  settings = $state<SettingsResponse | null>(null);
  settingsLoading = $state(false);
  settingsFailed = $state(false);
  settingsLoaded = $state(false);

  providerCategories = $state<ProviderCategoryDto[] | null>(null);
  providersLoading = $state(false);
  providersFailed = $state(false);
  providersLoaded = $state(false);

  // A panel unmounts when another section opens, so what is typed in it lives here: in memory
  // only (one of these is a secret), and gone when `/settings` closes.
  drafts = $state<SettingsDrafts>({
    clientId: '',
    clientSecret: '',
    passkeyName: '',
    accountName: null
  });

  // Per-section in-session caches. Populated and mutated only by each lazy section panel so
  // section-specific API modules stay out of the `/settings` shell bundle.
  account: AccountSectionCache = {
    browserAccounts: null,
    accountsFailed: false,
    passkeys: [],
    passkeysLoaded: false,
    passkeysFailed: false,
    pushStatus: null,
    pushAppAlertCategories: null,
    pushLoadedForUserId: null,
    scrobblingStatus: null,
    scrobblingLoaded: false,
    scrobblingFailed: false
  };

  sources: SourcesSectionCache = {
    loaded: false,
    savedCredentials: null,
    spotifyCredentialsLoaded: false,
    spotifyCredentialsFailed: false,
    spotifyStatus: null,
    spotifyStatusLoaded: false,
    spotifyStatusFailed: false,
    stagedSnapshot: null,
    stagedStatusLoaded: false,
    stagedStatusFailed: false,
    stagedPreview: null,
    stagedPreviewLoaded: false,
    stagedPreviewFailed: false,
    stagedSeen: null,
    soulseekStatus: null,
    soulseekLoaded: false,
    soulseekFailed: false,
    syncStatus: null,
    syncLoaded: false,
    syncFailed: false
  };

  output: OutputSectionCache = {
    loaded: false,
    purgeSnapshot: null,
    purgeSeen: null
  };

  readonly commitSetting = createOptimisticCommitter<boolean>();

  private settingsPromise: Promise<SettingsResponse | null> | null = null;
  private providersPromise: Promise<ProviderCategoryDto[] | null> | null = null;
  private writeQueue: Promise<unknown> = Promise.resolve();

  inOrder<T>(write: () => Promise<T>): Promise<T> {
    const run = this.writeQueue.then(write, write);
    this.writeQueue = run.catch(() => {});
    return run;
  }

  ensureSettings(admin: boolean, options?: { force?: boolean }): Promise<SettingsResponse | null> {
    if (!admin) return Promise.resolve(null);
    const force = options?.force ?? false;
    if (this.settingsPromise) return this.settingsPromise;
    if (!force && (this.settingsLoaded || this.settingsFailed)) {
      return Promise.resolve(this.settings);
    }

    this.settingsLoading = true;
    this.settingsFailed = false;

    const promise = fetchSettings()
      .then((resp) => {
        this.settings = resp;
        this.settingsLoaded = true;
        this.settingsFailed = false;
        return resp;
      })
      .catch(() => {
        this.settingsFailed = true;
        return null;
      })
      .finally(() => {
        this.settingsLoading = false;
        if (this.settingsPromise === promise) this.settingsPromise = null;
      });

    this.settingsPromise = promise;
    return promise;
  }

  retrySettings(admin: boolean): Promise<SettingsResponse | null> {
    return this.ensureSettings(admin, { force: true });
  }

  ensureProviderModules(
    admin: boolean,
    options?: { force?: boolean }
  ): Promise<ProviderCategoryDto[] | null> {
    if (!admin) return Promise.resolve(null);
    const force = options?.force ?? false;
    if (this.providersPromise) return this.providersPromise;
    if (!force && (this.providersLoaded || this.providersFailed)) {
      return Promise.resolve(this.providerCategories);
    }

    this.providersLoading = true;
    this.providersFailed = false;

    const promise = fetchProviderModules()
      .then((catalog) => {
        this.providerCategories = catalog.categories;
        this.providersLoaded = true;
        this.providersFailed = false;
        return catalog.categories;
      })
      .catch(() => {
        this.providersFailed = true;
        return null;
      })
      .finally(() => {
        this.providersLoading = false;
        if (this.providersPromise === promise) this.providersPromise = null;
      });

    this.providersPromise = promise;
    return promise;
  }

  retryProviderModules(admin: boolean): Promise<ProviderCategoryDto[] | null> {
    return this.ensureProviderModules(admin, { force: true });
  }

  async refreshProviderModules(): Promise<void> {
    try {
      const catalog = await fetchProviderModules();
      this.providerCategories = catalog.categories;
      this.providersLoaded = true;
      this.providersFailed = false;
    } catch {
      // Leave existing provider state in place on transient error.
    }
  }

  syncSettingsForModule = (mod: ProviderModuleDto): void => {
    featuresStore.syncFromProviderModule(mod.id, mod.enabled, mod.ready);
    if (!this.settings) return;
    const enrichmentKeys = {
      'enrichment:acoustid': 'acoustId',
      'enrichment:musicbrainz': 'musicBrainzWeb',
      'enrichment:spotify': 'spotifyApi',
      'enrichment:tracker': 'tracker',
      'enrichment:deezer': 'deezer',
      'enrichment:apple-music': 'appleMusic'
    } as const;
    for (const [id, key] of Object.entries(enrichmentKeys)) {
      if (mod.id === id) {
        this.settings = {
          ...this.settings,
          providers: { ...this.settings.providers, [key]: mod.enabled }
        };
        return;
      }
    }
    if (mod.id === 'lyrics:ai-transcription') {
      this.settings = {
        ...this.settings,
        lyricsTranscription: {
          ...this.settings.lyricsTranscription,
          enabled: mod.enabled && mod.ready
        }
      };
    } else if (mod.id === 'lyrics:ai-translation') {
      this.settings = {
        ...this.settings,
        lyricsTranslation: { enabled: mod.enabled && mod.ready }
      };
    } else if (mod.id === 'ai-grading:chat') {
      this.settings = {
        ...this.settings,
        qualityGrading: { ...this.settings.qualityGrading, enabled: mod.enabled }
      };
      if (typeof document !== 'undefined') void qualityProgressStore.refresh();
    }
  };
}

export function createSettingsState(): SettingsState {
  return new SettingsState();
}
