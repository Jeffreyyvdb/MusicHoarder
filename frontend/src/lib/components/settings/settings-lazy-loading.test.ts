import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type {
  PasskeyView,
  ProviderCategoryDto,
  ProviderModuleDto,
  SettingsResponse
} from '#lib/api-client.ts';
import { ADMIN, MEMBER } from '#lib/testing/test-page.ts';

const apiMocks = vi.hoisted(() => ({
  fetchSettings: vi.fn(),
  fetchProviderModules: vi.fn(),
  fetchSpotifyCredentials: vi.fn(),
  fetchSpotifyStatus: vi.fn(),
  fetchStagedSourceStatus: vi.fn(),
  fetchStagedSourcePreview: vi.fn(),
  soulseekGetStatus: vi.fn(),
  syncGetStatus: vi.fn(),
  listPasskeys: vi.fn()
}));

const featuresMock = vi.hoisted(() => ({
  syncFromProviderModule: vi.fn()
}));

const pageState = await vi.hoisted(async () => {
  const { ADMIN, testPage } = await import('#lib/testing/test-page.ts');
  const page = testPage('/settings', {
    ...ADMIN,
    id: 'admin-1',
    email: 'admin@example.com',
    displayName: 'Admin',
    capabilities: []
  });
  return { ...page, data: { ...page.data, appVersion: '2.5.0' } };
});

const mobileState = vi.hoisted(() => ({ current: false }));

const lazyCalls = vi.hoisted(
  () =>
    [] as Array<{
      active: boolean;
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
    fetchProviderModules: apiMocks.fetchProviderModules
  };
});
vi.mock('#lib/components/LazyOverlay.svelte', () => ({
  default: (
    _renderer: unknown,
    props: {
      active: boolean;
      load: () => Promise<unknown>;
    }
  ) => {
    lazyCalls.push({
      active: props.active,
      loadSource: props.load.toString()
    });
  }
}));

const { SettingsState } = await import('./settings-state.svelte.ts');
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
    ...ADMIN,
    id: 'admin-1',
    email: 'admin@example.com',
    displayName: 'Admin',
    capabilities: []
  };
}

describe('SettingsState shared loaders and synchronization', () => {
  beforeEach(resetAllMocks);

  it('skips fetchSettings and fetchProviderModules for non-admin users', async () => {
    const state = new SettingsState();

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

    const state = new SettingsState();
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

    const state = new SettingsState();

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
    const state = new SettingsState();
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

    state.syncSettingsForModule({
      id: 'lyrics:ai-transcription',
      enabled: true,
      ready: true
    } as ProviderModuleDto);
    expect(state.settings?.lyricsTranscription.enabled).toBe(true);
  });
});

describe('unsaved text survives leaving a section', () => {
  beforeEach(resetAllMocks);

  // Each render is a fresh mount, which is what coming back to a section does.
  it('keeps the typed Spotify credentials', async () => {
    const { default: SourcesSection } = await import('./SourcesSection.svelte');
    const settingsState = new SettingsState();
    settingsState.sources.loaded = true;
    settingsState.drafts.clientId = 'typed-client-id';
    settingsState.drafts.clientSecret = 'typed-secret';

    const { body } = render(SourcesSection, { props: { settingsState } });
    expect(body).toContain('typed-client-id');
    expect(body).toContain('typed-secret');
  });

  it('keeps the account name being edited ', async () => {
    const { default: AccountSection } = await import('./AccountSection.svelte');
    const settingsState = new SettingsState();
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

  it('non-admin member opening /settings activates only AccountSection', () => {
    pageState.data.user = {
      ...MEMBER,
      id: 'member-1',
      email: 'member@example.com',
      displayName: 'Member'
    };
    pageState.url = new URL('http://localhost/settings');

    // Server rendering runs only when the body is read.
    void render(SettingsV2).body;
    expect(lazyCalls).toHaveLength(1);
    expect(lazyCalls[0]?.active).toBe(true);
    expect(lazyCalls[0]?.loadSource).toContain('AccountSection.svelte');
  });

  it('admin on mobile root activates zero lazy panels', () => {
    mobileState.current = true;
    pageState.url = new URL('http://localhost/settings');

    // Server rendering runs only when the body is read.
    void render(SettingsV2).body;
    expect(lazyCalls).toHaveLength(0);
  });

  it.each([
    ['account', 'AccountSection.svelte'],
    ['playback', 'PlaybackSection.svelte'],
    ['preferences', 'PreferencesSection.svelte'],
    ['sources', 'SourcesSection.svelte'],
    ['providers', 'ProvidersSection.svelte'],
    ['output', 'OutputSection.svelte'],
    ['people', 'PeopleCard.svelte'],
    ['whats-new', 'WhatsNewSection.svelte'],
    ['instance', 'InstanceSettingsCard.svelte']
  ] as const)('admin opening ?tab=%s activates only %s', (tab, expectedFile) => {
    pageState.url = new URL(`http://localhost/settings?tab=${tab}`);

    // Server rendering runs only when the body is read.
    void render(SettingsV2).body;
    expect(lazyCalls).toHaveLength(1);
    expect(lazyCalls[0]?.active).toBe(true);
    expect(lazyCalls[0]?.loadSource).toContain(expectedFile);
  });
});

describe('Settings per-endpoint failure tracking and retry recovery', () => {
  beforeEach(resetAllMocks);

  it('tracks Spotify credentials and status failures without caching synthetic defaults and recovers on retry', async () => {
    const state = new SettingsState();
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
    const state = new SettingsState();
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
    const state = new SettingsState();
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

  it('tracks passkeys failure, recovers on retry, and preserves cached passkeys on refresh failure', async () => {
    const state = new SettingsState();
    const passkeys: PasskeyView[] = [
      {
        id: 'pk-1',
        displayName: 'MacBook Pro',
        createdAtUtc: '2026-01-10T00:00:00Z',
        lastUsedAtUtc: null
      }
    ];
    apiMocks.listPasskeys
      .mockRejectedValueOnce(new Error('network error'))
      .mockResolvedValueOnce(passkeys)
      .mockRejectedValueOnce(new Error('transient refresh failure'));

    // Initial failure marks passkeysFailed without marking loaded.
    expect(await fetchAndCachePasskeys(state.account, apiMocks.listPasskeys)).toBe(false);
    expect(state.account.passkeys).toEqual([]);
    expect(state.account.passkeysLoaded).toBe(false);
    expect(state.account.passkeysFailed).toBe(true);

    // Retry recovers and populates cached passkeys.
    expect(await fetchAndCachePasskeys(state.account, apiMocks.listPasskeys)).toBe(true);
    expect(state.account.passkeys).toEqual(passkeys);
    expect(state.account.passkeysLoaded).toBe(true);
    expect(state.account.passkeysFailed).toBe(false);

    // A later refresh failure keeps the healthy cached passkeys intact.
    expect(await fetchAndCachePasskeys(state.account, apiMocks.listPasskeys)).toBe(false);
    expect(state.account.passkeys).toEqual(passkeys);
    expect(state.account.passkeysLoaded).toBe(true);
    expect(state.account.passkeysFailed).toBe(false);
  });

  it('suppresses cache mutations when isCancelled returns true on resolve or reject', async () => {
    const state = new SettingsState();

    // Cancelled while in-flight before resolving leaves cache untouched.
    let resolveCreds!: (value: { clientId: string; hasClientSecret: boolean }) => void;
    apiMocks.fetchSpotifyCredentials.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveCreds = resolve;
        })
    );
    let cancelled = false;
    const resolvePromise = fetchAndCacheSpotifyCredentials(
      state.sources,
      apiMocks.fetchSpotifyCredentials,
      () => cancelled
    );
    cancelled = true;
    resolveCreds({ clientId: 'cid-stale', hasClientSecret: true });
    expect(await resolvePromise).toBe(false);
    expect(state.sources.savedCredentials).toBeNull();
    expect(state.sources.spotifyCredentialsLoaded).toBe(false);
    expect(state.sources.spotifyCredentialsFailed).toBe(false);

    // Cancelled while in-flight before rejecting does not set failed flag.
    let rejectCreds!: (reason: Error) => void;
    apiMocks.fetchSpotifyCredentials.mockImplementationOnce(
      () =>
        new Promise((_resolve, reject) => {
          rejectCreds = reject;
        })
    );
    cancelled = false;
    const rejectPromise = fetchAndCacheSpotifyCredentials(
      state.sources,
      apiMocks.fetchSpotifyCredentials,
      () => cancelled
    );
    cancelled = true;
    rejectCreds(new Error('aborted'));
    expect(await rejectPromise).toBe(false);
    expect(state.sources.savedCredentials).toBeNull();
    expect(state.sources.spotifyCredentialsLoaded).toBe(false);
    expect(state.sources.spotifyCredentialsFailed).toBe(false);

    // Cancelled passkeys resolve and reject also leave AccountSectionCache untouched.
    const passkeys: PasskeyView[] = [
      {
        id: 'pk-cancelled',
        displayName: 'iPhone',
        createdAtUtc: '2026-02-01T00:00:00Z',
        lastUsedAtUtc: null
      }
    ];
    apiMocks.listPasskeys
      .mockResolvedValueOnce(passkeys)
      .mockRejectedValueOnce(new Error('aborted'));

    expect(await fetchAndCachePasskeys(state.account, apiMocks.listPasskeys, () => true)).toBe(
      false
    );
    expect(state.account.passkeys).toEqual([]);
    expect(state.account.passkeysLoaded).toBe(false);
    expect(state.account.passkeysFailed).toBe(false);

    expect(await fetchAndCachePasskeys(state.account, apiMocks.listPasskeys, () => true)).toBe(
      false
    );
    expect(state.account.passkeys).toEqual([]);
    expect(state.account.passkeysLoaded).toBe(false);
    expect(state.account.passkeysFailed).toBe(false);
  });

  it('renders inline LoadErrorState rows in SourcesSection instead of false defaults', async () => {
    const { default: SourcesSection } = await import('./SourcesSection.svelte');
    const settingsState = new SettingsState();
    settingsState.settings = structuredClone(SAMPLE_SETTINGS);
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

    const { body } = render(SourcesSection, { props: { settingsState } });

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
