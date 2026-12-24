import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { ProviderCategoryDto, ProviderModuleDto, SettingsResponse } from '#lib/api-client.ts';

const SRC = join(import.meta.dirname, '..', '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(join(SRC, relativePath), 'utf8');
}

const apiMocks = vi.hoisted(() => ({
  fetchSettings: vi.fn(),
  fetchProviderModules: vi.fn(),
  fetchSpotifyCredentials: vi.fn(),
  fetchSpotifyStatus: vi.fn(),
  fetchPurgeStatus: vi.fn(),
  fetchStagedSourceStatus: vi.fn(),
  fetchStagedSourcePreview: vi.fn(),
  listAccounts: vi.fn(),
  listPasskeys: vi.fn(),
  soulseekGetStatus: vi.fn(),
  syncGetStatus: vi.fn()
}));

const featuresMock = vi.hoisted(() => ({
  syncFromProviderModule: vi.fn()
}));

const pageState = vi.hoisted(() => ({
  url: new URL('http://localhost/settings'),
  data: {
    user: {
      id: 'admin-1',
      email: 'admin@example.com',
      displayName: 'Admin',
      role: 'Admin',
      isAdmin: true,
      capabilities: []
    } as Record<string, unknown>,
    appVersion: '2.5.0'
  }
}));

const mobileState = vi.hoisted(() => ({ current: false }));

const lazyCalls = vi.hoisted(
  () =>
    [] as Array<{
      active: boolean;
      keepMounted?: boolean;
      loadSource: string;
    }>
);

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('#lib/analytics/tracking-choice.svelte.ts', () => ({
  trackingChoice: { available: false, allowed: false, set: vi.fn() }
}));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({
  beforeNavigate: vi.fn(),
  goto: vi.fn(),
  replaceState: vi.fn(),
  refreshAll: vi.fn()
}));
vi.mock('$app/state', () => ({
  page: pageState
}));
vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    get current() {
      return mobileState.current;
    }
  }
}));
vi.mock('#lib/stores/features.svelte.ts', () => ({
  featuresStore: featuresMock
}));
vi.mock('#lib/api-client.ts', async (importOriginal) => {
  const actual = await importOriginal<typeof import('#lib/api-client.ts')>();
  return {
    ...actual,
    fetchSettings: apiMocks.fetchSettings,
    fetchProviderModules: apiMocks.fetchProviderModules,
    fetchSpotifyCredentials: apiMocks.fetchSpotifyCredentials,
    fetchSpotifyStatus: apiMocks.fetchSpotifyStatus,
    fetchPurgeStatus: apiMocks.fetchPurgeStatus,
    fetchStagedSourceStatus: apiMocks.fetchStagedSourceStatus,
    fetchStagedSourcePreview: apiMocks.fetchStagedSourcePreview,
    listAccounts: apiMocks.listAccounts,
    listPasskeys: apiMocks.listPasskeys,
    soulseek: {
      ...actual.soulseek,
      getStatus: apiMocks.soulseekGetStatus
    },
    sync: {
      ...actual.sync,
      getStatus: apiMocks.syncGetStatus
    }
  };
});
vi.mock('#lib/components/LazyOverlay.svelte', () => ({
  default: (
    _renderer: unknown,
    props: {
      active: boolean;
      keepMounted?: boolean;
      load: () => Promise<unknown>;
    }
  ) => {
    lazyCalls.push({
      active: props.active,
      keepMounted: props.keepMounted,
      loadSource: props.load.toString()
    });
  }
}));

const { createSettingsState } = await import('./settings-state.svelte.ts');
const {
  fetchAndCachePasskeys,
  fetchAndCacheSoulseekStatus,
  fetchAndCacheSpotifyCredentials,
  fetchAndCacheSpotifyStatus,
  fetchAndCacheStagedPreview,
  fetchAndCacheStagedStatus,
  fetchAndCacheSyncStatus,
  hasUnsettledSourcesEndpoints,
  syncSourcesLoadedFlag
} = await import('./section-cache-loaders.ts');
const { default: SettingsV2 } = await import('#lib/components/v2/SettingsV2.svelte');

const SAMPLE_SETTINGS: SettingsResponse = {
  paths: {
    sourceDirectory: '/music/source',
    destinationDirectory: '/music/library',
    fpcalcPath: '/usr/bin/fpcalc'
  },
  spotify: {
    oAuthRedirectBaseUrl: 'http://127.0.0.1:5142',
    scopes: ['user-library-read']
  },
  providers: {
    acoustId: true,
    musicBrainzWeb: true,
    spotifyApi: false,
    tracker: false,
    deezer: true,
    appleMusic: false
  },
  lyricsTranscription: {
    enabled: false,
    autoSync: false,
    autoSyncChosen: false
  },
  lyricsTranslation: {
    enabled: false
  },
  qualityGrading: {
    enabled: false
  },
  downloads: {
    enabled: true,
    releaseStagedSources: false,
    autoDownloadMusicVideos: false
  }
} as unknown as SettingsResponse;

const SAMPLE_CATEGORIES: ProviderCategoryDto[] = [
  {
    id: 'enrichment',
    label: 'Enrichment',
    description: 'Metadata lookup sources.',
    supportsOrdering: true,
    providers: [
      {
        id: 'enrichment:spotify',
        category: 'enrichment',
        displayName: 'Spotify',
        description: 'Spotify metadata.',
        enabled: true,
        defaultEnabled: true,
        enabledOverridden: false,
        priority: 100,
        defaultPriority: 100,
        priorityOverridden: false,
        supportsOrdering: true,
        ready: true,
        readinessReason: null,
        settingsTab: 'sources',
        settingsGroup: null,
        updatedAtUtc: null
      }
    ]
  }
];

function resetAllMocks() {
  for (const fn of Object.values(apiMocks)) fn.mockReset();
  featuresMock.syncFromProviderModule.mockReset();
  lazyCalls.length = 0;
  mobileState.current = false;
  pageState.url = new URL('http://localhost/settings');
  pageState.data.user = {
    id: 'admin-1',
    email: 'admin@example.com',
    displayName: 'Admin',
    role: 'Admin',
    isAdmin: true,
    capabilities: []
  };
}

describe('SettingsState shared loaders and synchronization', () => {
  beforeEach(resetAllMocks);

  it('skips fetchSettings and fetchProviderModules for non-admin users', async () => {
    const state = createSettingsState();

    expect(await state.ensureSettings(false)).toBeNull();
    expect(await state.ensureProviderModules(false)).toBeNull();
    expect(apiMocks.fetchSettings).not.toHaveBeenCalled();
    expect(apiMocks.fetchProviderModules).not.toHaveBeenCalled();
  });

  it('deduplicates concurrent fetchSettings calls and caches across section switches', async () => {
    let resolveSettings!: (value: SettingsResponse) => void;
    apiMocks.fetchSettings.mockImplementation(
      () =>
        new Promise<SettingsResponse>((resolve) => {
          resolveSettings = resolve;
        })
    );

    const state = createSettingsState();
    const first = state.ensureSettings(true);
    const second = state.ensureSettings(true);

    expect(apiMocks.fetchSettings).toHaveBeenCalledTimes(1);
    resolveSettings(SAMPLE_SETTINGS);
    const [a, b] = await Promise.all([first, second]);
    expect(a).toEqual(SAMPLE_SETTINGS);
    expect(b).toEqual(SAMPLE_SETTINGS);

    // Revisiting another section reuses cached settings without refetching.
    const third = await state.ensureSettings(true);
    expect(third).toEqual(SAMPLE_SETTINGS);
    expect(apiMocks.fetchSettings).toHaveBeenCalledTimes(1);
  });

  it('supports retrying failed fetchSettings and fetchProviderModules calls', async () => {
    apiMocks.fetchSettings
      .mockRejectedValueOnce(new Error('offline'))
      .mockResolvedValueOnce(SAMPLE_SETTINGS);
    apiMocks.fetchProviderModules
      .mockRejectedValueOnce(new Error('offline'))
      .mockResolvedValueOnce({ categories: SAMPLE_CATEGORIES });

    const state = createSettingsState();

    expect(await state.ensureSettings(true)).toBeNull();
    expect(state.settingsFailed).toBe(true);
    // Does not refetch automatically while failed until retrySettings is called.
    expect(await state.ensureSettings(true)).toBeNull();
    expect(apiMocks.fetchSettings).toHaveBeenCalledTimes(1);

    expect(await state.retrySettings(true)).toEqual(SAMPLE_SETTINGS);
    expect(state.settingsFailed).toBe(false);
    expect(apiMocks.fetchSettings).toHaveBeenCalledTimes(2);

    expect(await state.ensureProviderModules(true)).toBeNull();
    expect(state.providersFailed).toBe(true);
    expect(await state.retryProviderModules(true)).toEqual(SAMPLE_CATEGORIES);
    expect(state.providersFailed).toBe(false);
    expect(apiMocks.fetchProviderModules).toHaveBeenCalledTimes(2);
  });

  it('syncSettingsForModule updates featuresStore and shared settings state', () => {
    const state = createSettingsState();
    state.settings = structuredClone(SAMPLE_SETTINGS);

    const spotifyMod = {
      id: 'enrichment:spotify',
      enabled: true,
      ready: true
    } as ProviderModuleDto;
    state.syncSettingsForModule(spotifyMod);
    expect(featuresMock.syncFromProviderModule).toHaveBeenCalledWith(
      'enrichment:spotify',
      true,
      true
    );
    expect(state.settings?.providers.spotifyApi).toBe(true);

    state.syncSettingsForModule({
      id: 'lyrics:ai-transcription',
      enabled: true,
      ready: true
    } as ProviderModuleDto);
    expect(state.settings?.lyricsTranscription.enabled).toBe(true);

    state.syncSettingsForModule({
      id: 'lyrics:ai-translation',
      enabled: true,
      ready: false
    } as ProviderModuleDto);
    expect(state.settings?.lyricsTranslation?.enabled).toBe(false);

    state.syncSettingsForModule({
      id: 'ai-grading:chat',
      enabled: true,
      ready: true
    } as ProviderModuleDto);
    expect(state.settings?.qualityGrading.enabled).toBe(true);
  });
});

describe('unsaved text survives leaving a section', () => {
  beforeEach(resetAllMocks);

  // Each render is a fresh mount, which is what coming back to a section does.
  it('keeps the typed Spotify credentials', async () => {
    const { default: SourcesSection } = await import('./SourcesSection.svelte');
    const settingsState = createSettingsState();
    settingsState.sources.loaded = true;
    settingsState.drafts.clientId = 'typed-client-id';
    settingsState.drafts.clientSecret = 'typed-secret';

    const { body } = render(SourcesSection, { props: { admin: true, demo: false, settingsState } });
    expect(body).toContain('typed-client-id');
    expect(body).toContain('typed-secret');
  });

  it('keeps the account name being edited ', async () => {
    const { default: AccountSection } = await import('./AccountSection.svelte');
    const settingsState = createSettingsState();
    const props = { admin: true, demo: false, settingsState };
    expect(render(AccountSection, { props }).body).not.toContain('id="account-name"');

    settingsState.drafts.accountName = 'Typed name';
    const { body } = render(AccountSection, { props });
    expect(body).toContain('id="account-name"');
    expect(body).toContain('Typed name');
  });
});

describe('SettingsV2 lazy panel activation and section-scoped loading', () => {
  beforeEach(resetAllMocks);

  it('non-admin member opening /settings activates only AccountSection and fires zero admin API calls', () => {
    pageState.data.user = {
      id: 'member-1',
      email: 'member@example.com',
      displayName: 'Member',
      role: 'Member',
      isAdmin: false,
      capabilities: []
    };
    pageState.url = new URL('http://localhost/settings');

    const { body } = render(SettingsV2);
    expect(body).toBeTruthy();

    expect(lazyCalls).toHaveLength(1);
    expect(lazyCalls[0]?.active).toBe(true);
    expect(lazyCalls[0]?.loadSource).toContain('AccountSection.svelte');

    for (const [name, fn] of Object.entries(apiMocks)) {
      expect(fn, `${name} should not be called by SettingsV2 shell`).not.toHaveBeenCalled();
    }
  });

  it('admin on mobile root activates zero lazy panels and fires zero API calls', () => {
    mobileState.current = true;
    pageState.url = new URL('http://localhost/settings');

    const { body } = render(SettingsV2);
    expect(body).toBeTruthy();

    expect(lazyCalls).toHaveLength(0);
    for (const [name, fn] of Object.entries(apiMocks)) {
      expect(fn, `${name} should not be called on mobile root`).not.toHaveBeenCalled();
    }
  });

  it.each([
    ['account', 'AccountSection.svelte', false],
    ['playback', 'PlaybackSection.svelte', false],
    ['preferences', 'PreferencesSection.svelte', false],
    ['sources', 'SourcesSection.svelte', false],
    ['providers', 'ProvidersSection.svelte', true],
    ['output', 'OutputSection.svelte', false],
    ['people', 'PeopleCard.svelte', false],
    ['whats-new', 'WhatsNewSection.svelte', false],
    ['instance', 'InstanceSettingsCard.svelte', true]
  ] as const)(
    'admin opening ?tab=%s activates only %s with keepMounted=%s',
    (tab, expectedFile, expectedKeepMounted) => {
      pageState.url = new URL(`http://localhost/settings?tab=${tab}`);

      const { body } = render(SettingsV2);
      expect(body).toBeTruthy();

      expect(lazyCalls).toHaveLength(1);
      expect(lazyCalls[0]?.active).toBe(true);
      expect(lazyCalls[0]?.keepMounted).toBe(expectedKeepMounted);
      expect(lazyCalls[0]?.loadSource).toContain(expectedFile);
    }
  );

  it('updates and diagnostics stay inline in the shell with zero lazy panels or API calls', () => {
    for (const tab of ['updates', 'diagnostics']) {
      lazyCalls.length = 0;
      pageState.url = new URL(`http://localhost/settings?tab=${tab}`);

      const { body } = render(SettingsV2);
      expect(body).toBeTruthy();

      expect(lazyCalls).toHaveLength(0);
      for (const [name, fn] of Object.entries(apiMocks)) {
        expect(fn, `${name} should not be called on ?tab=${tab}`).not.toHaveBeenCalled();
      }
    }
  });

  it('keeps heavy section components and admin APIs out of SettingsV2 static imports', () => {
    const shell = readSrc('lib/components/v2/SettingsV2.svelte');
    const forbiddenStaticImports = [
      'PeopleCard.svelte',
      'ProviderModulesPanel.svelte',
      'InstanceSettingsCard.svelte',
      'YouTubeCookiesCard.svelte',
      'MusicVideoAuditCard.svelte',
      'StagedSourceReleaseBanner.svelte',
      'PurgeStatusBanner.svelte',
      'InstallAppCard.svelte',
      'fetchSpotifyCredentials',
      'fetchSpotifyStatus',
      'fetchPurgeStatus',
      'fetchStagedSourceStatus',
      'listPasskeys',
      'listAccounts',
      'soulseek.getStatus',
      'sync.getStatus'
    ];

    // Check only static import statements (dynamic import(...) inside LazyOverlay is expected).
    const staticImportLines = shell
      .split('\n')
      .filter((line) => /^\s*import\s+/.test(line))
      .join('\n');

    for (const token of forbiddenStaticImports) {
      expect(staticImportLines).not.toContain(token);
    }

    // ProvidersSection must be gated behind showProvidersShell, not unconditionally mounted.
    expect(shell).toContain('{#if showProvidersShell}');
    expect(shell).toContain('keepMounted={true}');
  });

  it('scopes each section component to only its own API endpoints', () => {
    const account = readSrc('lib/components/settings/AccountSection.svelte');
    expect(account).toContain('listAccounts');
    expect(account).toContain('listPasskeys');
    expect(account).not.toContain('pushState');
    expect(account).not.toContain('ScrobblingCard');
    expect(account).not.toContain('fetchSpotifyCredentials');
    expect(account).not.toContain('fetchPurgeStatus');
    expect(account).not.toContain('fetchProviderModules');
    expect(account).not.toContain('soulseek.getStatus');

    const preferences = readSrc('lib/components/settings/PreferencesSection.svelte');
    expect(preferences).toContain('ScrobblingCard');
    expect(preferences).toContain('pushState');
    expect(preferences).not.toContain('fetchSpotifyCredentials');
    expect(preferences).not.toContain('fetchPurgeStatus');
    expect(preferences).not.toContain('fetchProviderModules');
    expect(preferences).not.toContain('listPasskeys');

    const sources = readSrc('lib/components/settings/SourcesSection.svelte');
    expect(sources).toContain('ensureSettings');
    expect(sources).toContain('fetchSpotifyCredentials');
    expect(sources).toContain('fetchSpotifyStatus');
    expect(sources).toContain('fetchStagedSourceStatus');
    expect(sources).toContain('fetchStagedSourcePreview');
    expect(sources).toContain('soulseek.getStatus');
    expect(sources).toContain('sync.getStatus');
    expect(sources).not.toContain('fetchPurgeStatus');
    expect(sources).not.toContain('listPasskeys');

    const providers = readSrc('lib/components/settings/ProvidersSection.svelte');
    expect(providers).toContain('ensureProviderModules');
    expect(providers).toContain('ensureSettings');
    expect(providers).not.toContain('fetchSpotifyCredentials');
    expect(providers).not.toContain('fetchPurgeStatus');
    expect(providers).not.toContain('listPasskeys');

    const output = readSrc('lib/components/settings/OutputSection.svelte');
    expect(output).toContain('ensureSettings');
    expect(output).toContain('fetchPurgeStatus');
    expect(output).not.toContain('fetchSpotifyCredentials');
    expect(output).not.toContain('fetchProviderModules');
    expect(output).not.toContain('listPasskeys');

    const loaders = readSrc('lib/components/settings/section-cache-loaders.ts');
    const stateSrc = readSrc('lib/components/settings/settings-state.svelte.ts');
    for (const src of [loaders, stateSrc]) {
      expect(src).not.toContain('fetchSpotifyCredentials');
      expect(src).not.toContain('fetchSpotifyStatus');
      expect(src).not.toContain('fetchStagedSourceStatus');
      expect(src).not.toContain('fetchStagedSourcePreview');
      expect(src).not.toContain('soulseek.getStatus');
      expect(src).not.toContain('sync.getStatus');
      expect(src).not.toContain('listPasskeys');
    }
  });
});

describe('Settings per-endpoint failure tracking and retry recovery', () => {
  beforeEach(resetAllMocks);

  it('tracks Spotify credentials and status failures without caching synthetic defaults and recovers on retry', async () => {
    const state = createSettingsState();
    apiMocks.fetchSpotifyCredentials
      .mockRejectedValueOnce(new Error('timeout'))
      .mockResolvedValueOnce({ clientId: 'cid-123', hasClientSecret: true });
    apiMocks.fetchSpotifyStatus.mockRejectedValueOnce(new Error('timeout')).mockResolvedValueOnce({
      connected: true,
      hasCredentials: true,
      tokenExpired: false,
      canSaveLikes: true,
      reconnectNeeded: false,
      loginExpiresSoon: false,
      connectedAt: '2026-01-10T00:00:00Z'
    });

    expect(
      await fetchAndCacheSpotifyCredentials(state.sources, apiMocks.fetchSpotifyCredentials)
    ).toBe(false);
    expect(await fetchAndCacheSpotifyStatus(state.sources, apiMocks.fetchSpotifyStatus)).toBe(
      false
    );
    expect(state.sources.savedCredentials).toBeNull();
    expect(state.sources.spotifyStatus).toBeNull();
    expect(state.sources.spotifyCredentialsLoaded).toBe(false);
    expect(state.sources.spotifyCredentialsFailed).toBe(true);
    expect(state.sources.spotifyStatusLoaded).toBe(false);
    expect(state.sources.spotifyStatusFailed).toBe(true);
    expect(syncSourcesLoadedFlag(state.sources)).toBe(false);

    // Retry succeeds and populates real data.
    expect(
      await fetchAndCacheSpotifyCredentials(state.sources, apiMocks.fetchSpotifyCredentials)
    ).toBe(true);
    expect(await fetchAndCacheSpotifyStatus(state.sources, apiMocks.fetchSpotifyStatus)).toBe(true);
    expect(state.sources.savedCredentials).toEqual({
      clientId: 'cid-123',
      hasClientSecret: true
    });
    expect(state.sources.spotifyStatus?.connected).toBe(true);
    expect(state.sources.spotifyCredentialsLoaded).toBe(true);
    expect(state.sources.spotifyCredentialsFailed).toBe(false);
    expect(state.sources.spotifyStatusLoaded).toBe(true);
    expect(state.sources.spotifyStatusFailed).toBe(false);
  });

  it('isolates Soulseek and sync failures so healthy endpoints stay cached across revisits', async () => {
    const state = createSettingsState();
    apiMocks.fetchSpotifyCredentials.mockResolvedValueOnce({
      clientId: 'cid',
      hasClientSecret: true
    });
    apiMocks.fetchSpotifyStatus.mockResolvedValueOnce({
      connected: true,
      hasCredentials: true,
      tokenExpired: false,
      canSaveLikes: true,
      reconnectNeeded: false,
      loginExpiresSoon: false
    });
    apiMocks.fetchStagedSourceStatus.mockResolvedValueOnce({ status: 'idle' });
    apiMocks.soulseekGetStatus
      .mockRejectedValueOnce(new Error('503'))
      .mockResolvedValueOnce({ configured: true, connected: true, version: '0.22' });
    apiMocks.syncGetStatus.mockResolvedValueOnce({
      mode: 'Push',
      outbox: { synced: 12, pending: 1, uploading: 0, failed: 0, skippedRemoteBetter: 2 }
    });

    await Promise.all([
      fetchAndCacheSpotifyCredentials(state.sources, apiMocks.fetchSpotifyCredentials),
      fetchAndCacheSpotifyStatus(state.sources, apiMocks.fetchSpotifyStatus),
      fetchAndCacheStagedStatus(state.sources, apiMocks.fetchStagedSourceStatus),
      fetchAndCacheSoulseekStatus(state.sources, apiMocks.soulseekGetStatus),
      fetchAndCacheSyncStatus(state.sources, apiMocks.syncGetStatus)
    ]);
    syncSourcesLoadedFlag(state.sources);

    // Partial failure: healthy endpoints stay cached, failed endpoint is marked failed,
    // and revisiting does not treat settled endpoints as unsettled.
    expect(state.sources.loaded).toBe(false);
    expect(hasUnsettledSourcesEndpoints(state.sources)).toBe(false);
    expect(state.sources.soulseekFailed).toBe(true);
    expect(state.sources.soulseekLoaded).toBe(false);
    expect(state.sources.soulseekStatus).toBeNull();
    expect(state.sources.syncLoaded).toBe(true);
    expect(state.sources.syncFailed).toBe(false);
    expect(state.sources.syncStatus?.mode).toBe('Push');

    // Retrying only Soulseek recovers and completes sources.loaded without touching syncStatus.
    expect(await fetchAndCacheSoulseekStatus(state.sources, apiMocks.soulseekGetStatus)).toBe(true);
    expect(syncSourcesLoadedFlag(state.sources)).toBe(true);
    expect(state.sources.soulseekStatus).toEqual({
      configured: true,
      connected: true,
      version: '0.22'
    });
    expect(state.sources.syncStatus?.mode).toBe('Push');
  });

  it('tracks initial staged preview failure and preserves healthy preview if a later refresh fails', async () => {
    const state = createSettingsState();
    const preview = {
      eligible: 4,
      eligibleBytes: 4096,
      released: 2,
      releasedBytes: 2048,
      graceMinutes: 15,
      unavailableReason: null
    };
    apiMocks.fetchStagedSourcePreview
      .mockRejectedValueOnce(new Error('network error'))
      .mockResolvedValueOnce(preview)
      .mockRejectedValueOnce(new Error('transient background failure'));

    // Initial failure sets stagedPreviewFailed so UI renders inline retry instead of Loading…
    expect(await fetchAndCacheStagedPreview(state.sources, apiMocks.fetchStagedSourcePreview)).toBe(
      false
    );
    expect(state.sources.stagedPreview).toBeNull();
    expect(state.sources.stagedPreviewLoaded).toBe(false);
    expect(state.sources.stagedPreviewFailed).toBe(true);

    // Retry recovers.
    expect(await fetchAndCacheStagedPreview(state.sources, apiMocks.fetchStagedSourcePreview)).toBe(
      true
    );
    expect(state.sources.stagedPreview).toEqual(preview);
    expect(state.sources.stagedPreviewLoaded).toBe(true);
    expect(state.sources.stagedPreviewFailed).toBe(false);

    // A later background refresh failure keeps the healthy cached preview intact.
    expect(await fetchAndCacheStagedPreview(state.sources, apiMocks.fetchStagedSourcePreview)).toBe(
      false
    );
    expect(state.sources.stagedPreview).toEqual(preview);
    expect(state.sources.stagedPreviewLoaded).toBe(true);
    expect(state.sources.stagedPreviewFailed).toBe(false);
  });

  it('tracks passkey load failure and recovers on retry', async () => {
    const state = createSettingsState();
    const passkey = {
      id: 'pk-1',
      displayName: 'MacBook Pro',
      createdAtUtc: '2026-01-01T00:00:00Z',
      lastUsedAtUtc: null
    };
    apiMocks.listPasskeys
      .mockRejectedValueOnce(new Error('offline'))
      .mockResolvedValueOnce([passkey]);

    expect(await fetchAndCachePasskeys(state.account, apiMocks.listPasskeys)).toBe(false);
    expect(state.account.passkeysLoaded).toBe(false);
    expect(state.account.passkeysFailed).toBe(true);
    expect(state.account.passkeys).toEqual([]);

    expect(await fetchAndCachePasskeys(state.account, apiMocks.listPasskeys)).toBe(true);
    expect(state.account.passkeysLoaded).toBe(true);
    expect(state.account.passkeysFailed).toBe(false);
    expect(state.account.passkeys).toEqual([passkey]);
  });

  it('renders inline LoadErrorState rows in SourcesSection instead of false defaults', async () => {
    const { default: SourcesSection } = await import('./SourcesSection.svelte');
    const settingsState = createSettingsState();
    settingsState.settings = structuredClone(SAMPLE_SETTINGS);
    settingsState.settingsLoaded = true;
    settingsState.sources.spotifyCredentialsFailed = true;
    settingsState.sources.spotifyStatusFailed = true;
    settingsState.sources.soulseekFailed = true;
    settingsState.sources.syncLoaded = true;
    settingsState.sources.syncStatus = {
      mode: 'Push',
      outbox: { synced: 5, pending: 0, uploading: 0, failed: 0, skippedRemoteBetter: 0 }
    } as never;
    settingsState.sources.stagedStatusFailed = true;
    settingsState.sources.stagedPreviewFailed = true;

    const { body } = render(SourcesSection, { props: { admin: true, demo: false, settingsState } });

    expect(body).toContain('Couldn’t load Spotify status');
    expect(body).toContain('Couldn’t load Soulseek status');
    expect(body).toContain('Couldn’t load staged copies waiting');
    expect(body).toContain('Couldn’t load release status');
    expect(body).toContain('Try again');
    // Healthy sync card still renders its real status.
    expect(body).toContain('Push');
    // Failed Spotify and Soulseek cards must not render synthetic defaults.
    expect(body).not.toContain('Not configured');
    expect(body).not.toContain('Unavailable');
    // Failed staged preview must not stay on Loading…
    expect(body).not.toContain('Loading…');
  });
});
