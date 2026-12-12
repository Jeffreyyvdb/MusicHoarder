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
    ['sources', 'SourcesSection.svelte', false],
    ['providers', 'ProvidersSection.svelte', true],
    ['output', 'OutputSection.svelte', false],
    ['people', 'PeopleCard.svelte', false],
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
    expect(account).toContain('pushState');
    expect(account).not.toContain('fetchSpotifyCredentials');
    expect(account).not.toContain('fetchPurgeStatus');
    expect(account).not.toContain('fetchProviderModules');
    expect(account).not.toContain('soulseek.getStatus');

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
  });
});
