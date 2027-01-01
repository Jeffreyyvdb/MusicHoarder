<script lang="ts">
  import { onMount } from 'svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Label } from '#lib/components/ui/label/index.ts';
  import { Badge } from '#lib/components/ui/badge/index.ts';
  import ServerFolderBrowser from '#lib/components/settings/ServerFolderBrowser.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import {
    fetchInstanceSettings,
    fetchSettings,
    fetchSpotifyCredentials,
    preflightLibraryPaths,
    saveInstanceSettings,
    saveSpotifyCredentials,
    updateSettings,
    type InstanceSettingView,
    type LibraryPathsPreflightResponse,
    type PathPreflightView,
    type SettingsResponse,
    type SpotifyCredentialsResponse
  } from '#lib/api-client.ts';
  import { triggerEnrichmentScan } from '#lib/api/enrichment.ts';
  import { formatFileSize } from '#lib/formatters.ts';
  import {
    AlertTriangle,
    ArrowLeft,
    ArrowRight,
    Check,
    CheckCircle2,
    Disc3,
    ExternalLink,
    FolderOpen,
    KeyRound,
    Loader2,
    Lock,
    Play,
    Sparkles,
    XCircle
  } from '@lucide/svelte';

  type WizardStep = 1 | 2 | 3;
  type PathField = 'source' | 'destination' | 'download';

  const STEP_LABELS: readonly { id: WizardStep; title: string }[] = [
    { id: 1, title: 'Library folders' },
    { id: 2, title: 'Metadata providers' },
    { id: 3, title: 'Review and scan' }
  ];

  let step = $state<WizardStep>(1);
  let loading = $state(true);
  let loadError = $state<string | null>(null);

  // Server state
  let instanceSettings = $state<InstanceSettingView[]>([]);
  let appSettings = $state<SettingsResponse | null>(null);
  let spotifySaved = $state<SpotifyCredentialsResponse | null>(null);

  // Step 1: Library paths
  let sourcePath = $state('/music/source');
  let destinationPath = $state('/music/destination');
  let downloadPath = $state('/data/downloads');
  let activeField = $state<PathField>('source');
  let preflight = $state<LibraryPathsPreflightResponse | null>(null);
  let preflightLoading = $state(false);
  let step1Saving = $state(false);
  let step1Error = $state<string | null>(null);
  let preflightTimer: ReturnType<typeof setTimeout> | undefined;

  // Step 2: Optional metadata providers
  let acoustIdKey = $state('');
  let lastFmKey = $state('');
  let lastFmSecret = $state('');
  let gradingKey = $state('');
  let gradingBaseUrl = $state('');
  let gradingModel = $state('');
  let spotifyClientId = $state('');
  let spotifyClientSecret = $state('');
  let step2Saving = $state(false);
  let step2Error = $state<string | null>(null);
  let step2SavedNotice = $state<string | null>(null);

  // Step 3 / Skip
  let finishing = $state(false);
  let skipping = $state(false);
  let finishError = $state<string | null>(null);

  const settingByKey = $derived(
    new Map<string, InstanceSettingView>(instanceSettings.map((s) => [s.key, s]))
  );

  const sourceSetting = $derived(settingByKey.get('MusicEnricher:SourceDirectory') ?? null);
  const destinationSetting = $derived(
    settingByKey.get('MusicEnricher:DestinationDirectory') ?? null
  );
  const downloadSetting = $derived(settingByKey.get('MusicEnricher:DownloadDirectory') ?? null);
  const acoustIdSetting = $derived(settingByKey.get('MusicEnricher:AcoustIdApiKey') ?? null);
  const lastFmKeySetting = $derived(settingByKey.get('LastFm:ApiKey') ?? null);
  const lastFmSecretSetting = $derived(settingByKey.get('LastFm:ApiSecret') ?? null);
  const gradingKeySetting = $derived(settingByKey.get('QualityGrading:ApiKey') ?? null);
  const gradingUrlSetting = $derived(settingByKey.get('QualityGrading:BaseUrl') ?? null);
  const gradingModelSetting = $derived(settingByKey.get('QualityGrading:Model') ?? null);

  const sourcePinned = $derived(sourceSetting?.source === 'environment');
  const destinationPinned = $derived(destinationSetting?.source === 'environment');
  const downloadPinned = $derived(downloadSetting?.source === 'environment');

  const activeFieldLabel = $derived(
    activeField === 'source'
      ? 'Source music folder'
      : activeField === 'destination'
        ? 'Organized library folder'
        : 'Download staging folder'
  );

  const activeFieldPath = $derived(
    activeField === 'source'
      ? sourcePath
      : activeField === 'destination'
        ? destinationPath
        : downloadPath
  );

  const canContinueStep1 = $derived(
    !preflight?.overlapError &&
      !preflight?.activeJobs.anyBlocking &&
      sourcePath.trim().length > 0 &&
      destinationPath.trim().length > 0
  );

  const configuredProviderSummary = $derived.by(() => {
    const items: { name: string; configured: boolean; detail: string }[] = [
      {
        name: 'AcoustID',
        configured: !!(acoustIdSetting?.hasValue || acoustIdKey.trim()),
        detail: acoustIdSetting?.hasValue || acoustIdKey.trim() ? 'API key configured' : 'Not set'
      },
      {
        name: 'Spotify',
        configured: !!(
          spotifySaved?.hasClientSecret ||
          (spotifyClientId.trim() && spotifyClientSecret.trim())
        ),
        detail:
          spotifySaved?.hasClientSecret || (spotifyClientId.trim() && spotifyClientSecret.trim())
            ? 'App credentials saved'
            : 'Not set'
      },
      {
        name: 'Last.fm',
        configured: !!(
          (lastFmKeySetting?.hasValue && lastFmSecretSetting?.hasValue) ||
          (lastFmKey.trim() && lastFmSecret.trim())
        ),
        detail:
          (lastFmKeySetting?.hasValue && lastFmSecretSetting?.hasValue) ||
          (lastFmKey.trim() && lastFmSecret.trim())
            ? 'API credentials configured'
            : 'Not set'
      },
      {
        name: 'AI quality grading',
        configured: !!(gradingKeySetting?.hasValue || gradingKey.trim()),
        detail: gradingKeySetting?.hasValue || gradingKey.trim() ? 'API key configured' : 'Not set'
      }
    ];
    return items;
  });

  async function runPreflight() {
    preflightLoading = true;
    try {
      preflight = await preflightLibraryPaths({
        sourceDirectory: sourcePath.trim(),
        destinationDirectory: destinationPath.trim(),
        downloadDirectory: downloadPath.trim()
      });
    } catch {
      // Non-fatal: keep last known preflight or allow manual retry
    } finally {
      preflightLoading = false;
    }
  }

  function schedulePreflight() {
    clearTimeout(preflightTimer);
    preflightTimer = setTimeout(() => {
      void runPreflight();
    }, 350);
  }

  async function loadInitialState() {
    loading = true;
    loadError = null;
    try {
      const [inst, settings, spotify] = await Promise.all([
        fetchInstanceSettings(),
        fetchSettings().catch(() => null),
        fetchSpotifyCredentials().catch(() => null)
      ]);
      instanceSettings = inst.settings;
      appSettings = settings;
      spotifySaved = spotify;

      const byKey = new Map(inst.settings.map((s) => [s.key, s]));
      sourcePath =
        byKey.get('MusicEnricher:SourceDirectory')?.value ??
        settings?.paths.sourceDirectory ??
        '/music/source';
      destinationPath =
        byKey.get('MusicEnricher:DestinationDirectory')?.value ??
        settings?.paths.destinationDirectory ??
        '/music/destination';
      downloadPath =
        byKey.get('MusicEnricher:DownloadDirectory')?.value ??
        settings?.paths.downloadDirectory ??
        '/data/downloads';

      const urlSetting = byKey.get('QualityGrading:BaseUrl');
      gradingBaseUrl = urlSetting?.source === 'saved' ? (urlSetting.value ?? '') : '';
      const modelSetting = byKey.get('QualityGrading:Model');
      gradingModel = modelSetting?.source === 'saved' ? (modelSetting.value ?? '') : '';

      if (spotify?.clientId) {
        spotifyClientId = spotify.clientId;
      }

      if (sourcePinned && !destinationPinned) {
        activeField = 'destination';
      } else if (sourcePinned && destinationPinned && !downloadPinned) {
        activeField = 'download';
      }

      await runPreflight();
    } catch (err) {
      loadError = err instanceof Error ? err.message : 'Failed to load setup configuration.';
    } finally {
      loading = false;
    }
  }

  onMount(() => {
    void loadInitialState();
    return () => clearTimeout(preflightTimer);
  });

  function handleFolderSelected(selectedPath: string) {
    step1Error = null;
    if (activeField === 'source' && !sourcePinned) {
      sourcePath = selectedPath;
    } else if (activeField === 'destination' && !destinationPinned) {
      destinationPath = selectedPath;
    } else if (activeField === 'download' && !downloadPinned) {
      downloadPath = selectedPath;
    }
    void runPreflight();
  }

  async function handleStep1Continue() {
    if (!canContinueStep1) return;
    step1Saving = true;
    step1Error = null;
    try {
      const values: Record<string, string | null> = {};
      if (!sourcePinned && sourcePath.trim() !== (sourceSetting?.value ?? '').trim()) {
        values['MusicEnricher:SourceDirectory'] = sourcePath.trim();
      }
      if (
        !destinationPinned &&
        destinationPath.trim() !== (destinationSetting?.value ?? '').trim()
      ) {
        values['MusicEnricher:DestinationDirectory'] = destinationPath.trim();
      }
      if (
        !downloadPinned &&
        downloadPath.trim() &&
        downloadPath.trim() !== (downloadSetting?.value ?? '').trim()
      ) {
        values['MusicEnricher:DownloadDirectory'] = downloadPath.trim();
      }

      if (Object.keys(values).length > 0) {
        const res = await saveInstanceSettings(values);
        if (!res.ok) {
          step1Error = res.errors[0]?.message ?? res.message;
          return;
        }
        instanceSettings = res.settings.settings;
      }

      step = 2;
    } catch (err) {
      step1Error = err instanceof Error ? err.message : 'Failed to save library folders.';
    } finally {
      step1Saving = false;
    }
  }

  async function handleStep2Continue() {
    if (step2Saving) return;
    step2Saving = true;
    step2Error = null;
    step2SavedNotice = null;
    try {
      const values: Record<string, string | null> = {};
      if (acoustIdKey.trim() && acoustIdSetting?.source !== 'environment') {
        values['MusicEnricher:AcoustIdApiKey'] = acoustIdKey.trim();
      }
      if (lastFmKey.trim() && lastFmKeySetting?.source !== 'environment') {
        values['LastFm:ApiKey'] = lastFmKey.trim();
      }
      if (lastFmSecret.trim() && lastFmSecretSetting?.source !== 'environment') {
        values['LastFm:ApiSecret'] = lastFmSecret.trim();
      }
      if (gradingKey.trim() && gradingKeySetting?.source !== 'environment') {
        values['QualityGrading:ApiKey'] = gradingKey.trim();
      }
      if (gradingBaseUrl.trim() && gradingUrlSetting?.source !== 'environment') {
        values['QualityGrading:BaseUrl'] = gradingBaseUrl.trim();
      }
      if (gradingModel.trim() && gradingModelSetting?.source !== 'environment') {
        values['QualityGrading:Model'] = gradingModel.trim();
      }

      if (Object.keys(values).length > 0) {
        const res = await saveInstanceSettings(values);
        if (!res.ok) {
          step2Error = res.errors[0]?.message ?? res.message;
          return;
        }
        instanceSettings = res.settings.settings;
      }

      if (spotifyClientId.trim() && spotifyClientSecret.trim()) {
        await saveSpotifyCredentials(spotifyClientId.trim(), spotifyClientSecret.trim());
        spotifySaved = { clientId: spotifyClientId.trim(), hasClientSecret: true };
        spotifyClientSecret = '';
      }

      await runPreflight();
      step = 3;
    } catch (err) {
      step2Error = err instanceof Error ? err.message : 'Failed to save provider credentials.';
    } finally {
      step2Saving = false;
    }
  }

  async function finishWizard(startScan: boolean) {
    if (finishing || skipping) return;
    finishing = true;
    finishError = null;
    try {
      await updateSettings({ setupWizardCompleted: true });
      if (startScan) {
        await triggerEnrichmentScan().catch(() => null);
      }
      location.assign('/overview');
    } catch (err) {
      finishError = err instanceof Error ? err.message : 'Failed to complete setup.';
      finishing = false;
    }
  }

  async function handleSkip() {
    if (skipping || finishing) return;
    skipping = true;
    finishError = null;
    try {
      await updateSettings({ setupWizardCompleted: true });
      location.assign('/overview');
    } catch {
      location.assign('/overview');
    }
  }

  function formatHealthPills(
    health: PathPreflightView | null | undefined,
    requireWrite: boolean
  ): { ok: boolean; label: string }[] {
    if (!health) return [];
    if (health.error) return [{ ok: false, label: health.error }];
    const pills: { ok: boolean; label: string }[] = [
      { ok: health.exists, label: health.exists ? 'Exists' : 'Missing' }
    ];
    if (requireWrite) {
      pills.push({ ok: health.writable, label: health.writable ? 'Writable' : 'Read-only' });
    } else {
      pills.push({ ok: health.readable, label: health.readable ? 'Readable' : 'Unreadable' });
    }
    return pills;
  }
</script>

<svelte:head>
  <title>Initial Setup · MusicHoarder</title>
</svelte:head>

<div class="bg-background text-foreground flex min-h-screen flex-col">
  <!-- Top header with brand + 3-step indicator -->
  <header class="border-border bg-card/40 sticky top-0 z-20 border-b backdrop-blur-md">
    <div
      class="mx-auto flex w-full max-w-6xl flex-col gap-3 px-4 py-4 sm:flex-row sm:items-center sm:justify-between sm:px-6"
    >
      <div class="flex items-center gap-2.5">
        <div
          class="bg-primary/15 text-primary flex size-9 items-center justify-center rounded-xl border border-white/10"
        >
          <Disc3 class="size-5" aria-hidden="true" />
        </div>
        <div>
          <div class="flex items-center gap-2">
            <span class="text-base font-semibold tracking-tight">MusicHoarder</span>
            <Badge variant="secondary" class="text-xs font-medium">Initial Setup</Badge>
          </div>
          <p class="text-muted-foreground text-xs">
            Configure your library folders and optional integrations
          </p>
        </div>
      </div>

      <nav aria-label="Setup steps" class="flex items-center gap-2">
        {#each STEP_LABELS as item, index (item.id)}
          {@const completed = step > item.id}
          {@const current = step === item.id}
          {#if index > 0}
            <div class="bg-border hidden h-px w-5 sm:block" aria-hidden="true"></div>
          {/if}
          <button
            type="button"
            class={
              current
                ? 'bg-primary/15 text-primary border-primary/40 flex cursor-pointer items-center gap-2 rounded-full border px-3 py-1.5 text-xs font-medium transition-colors'
                : completed
                  ? 'flex cursor-pointer items-center gap-2 rounded-full border border-emerald-500/30 bg-emerald-500/10 px-3 py-1.5 text-xs font-medium text-emerald-400 transition-colors'
                  : 'text-muted-foreground border-border/70 flex cursor-pointer items-center gap-2 rounded-full border px-3 py-1.5 text-xs font-medium transition-colors'
            }
            onclick={() => {
              if (item.id < step) step = item.id;
            }}
            aria-current={current ? 'step' : undefined}
          >
            <span
              class={
                current
                  ? 'bg-primary text-primary-foreground flex size-4 items-center justify-center rounded-full text-xs font-semibold'
                  : completed
                    ? 'text-background flex size-4 items-center justify-center rounded-full bg-emerald-500 text-xs font-semibold'
                    : 'bg-muted text-muted-foreground flex size-4 items-center justify-center rounded-full text-xs font-semibold'
              }
            >
              {#if completed}
                <Check class="size-2.5" aria-hidden="true" />
              {:else}
                {item.id}
              {/if}
            </span>
            <span class="hidden sm:inline">{item.title}</span>
          </button>
        {/each}
      </nav>
    </div>
  </header>

  <!-- Main content -->
  <main class="mx-auto flex w-full max-w-6xl flex-1 flex-col px-4 py-8 sm:px-6">
    {#if loading}
      <div class="flex flex-1 flex-col items-center justify-center gap-3 py-24" role="status">
        <Loader2 class="text-primary size-7 animate-spin" aria-hidden="true" />
        <p class="text-muted-foreground text-sm">Loading server configuration…</p>
      </div>
    {:else if loadError}
      <div
        class="border-destructive/40 bg-destructive/10 mx-auto max-w-lg rounded-2xl border p-6 text-center"
        role="alert"
      >
        <XCircle class="text-destructive-text mx-auto mb-3 size-8" aria-hidden="true" />
        <h1 class="text-lg font-semibold">Unable to load setup wizard</h1>
        <p class="text-muted-foreground mt-1 text-sm">{loadError}</p>
        <div class="mt-4 flex justify-center gap-2">
          <Button type="button" variant="outline" onclick={() => void loadInitialState()}>
            Try again
          </Button>
          <Button type="button" onclick={() => void handleSkip()}>Go to Overview</Button>
        </div>
      </div>
    {:else if step === 1}
      <!-- STEP 1: LIBRARY FOLDERS -->
      <div class="mb-6">
        <h1 class="text-2xl font-semibold tracking-tight">Choose your library folders</h1>
        <p class="text-muted-foreground mt-1 text-sm">
          Point MusicHoarder at your incoming music, organized destination library, and download
          staging directory. Changes apply immediately without restarting the server.
        </p>
      </div>

      {#if preflight?.activeJobs.anyBlocking}
        <div
          class="mb-5 flex items-start gap-3 rounded-xl border border-amber-500/40 bg-amber-500/10 px-4 py-3 text-sm text-amber-300"
          role="alert"
        >
          <AlertTriangle class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
          <span>
            A {preflight.activeJobs.scanRunning ? 'library scan' : 'library build'} is currently
            running. Folder paths cannot be modified until that job finishes.
          </span>
        </div>
      {/if}

      {#if preflight?.overlapError}
        <div
          class="border-destructive/40 bg-destructive/10 text-destructive-text mb-5 flex items-start gap-3 rounded-xl border px-4 py-3 text-sm"
          role="alert"
        >
          <XCircle class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
          <span>{preflight.overlapError}</span>
        </div>
      {/if}

      {#if step1Error}
        <div class="mb-5">
          <StatusLine tone="error">{step1Error}</StatusLine>
        </div>
      {/if}

      <div class="grid flex-1 grid-cols-1 gap-6 lg:grid-cols-12">
        <!-- Left column: Grouped folder rows -->
        <div class="flex flex-col gap-4 lg:col-span-7">
          <!-- Source Directory Card -->
          <section
            class={
              activeField === 'source'
                ? 'bg-card border-primary/50 rounded-2xl border p-5 shadow-sm transition-colors'
                : 'bg-card border-border rounded-2xl border p-5 transition-colors'
            }
          >
            <div class="mb-3 flex items-start justify-between gap-3">
              <div>
                <Label for="setup-source-path" class="text-sm font-semibold">
                  Source music folder
                </Label>
                <p class="text-muted-foreground mt-0.5 text-xs">
                  Read-only incoming audio folder. MusicHoarder scans tracks here without modifying
                  originals.
                </p>
              </div>
              {#if sourcePinned}
                <Badge variant="secondary" class="shrink-0 gap-1 font-mono text-xs">
                  <Lock class="size-3" aria-hidden="true" />
                  {sourceSetting?.pinnedBy?.variable ?? 'SOURCE_DIRECTORY'}
                </Badge>
              {/if}
            </div>

            <div class="flex items-center gap-2">
              <Input
                id="setup-source-path"
                type="text"
                bind:value={sourcePath}
                disabled={sourcePinned}
                class="font-mono text-xs"
                placeholder="/music/source"
                onfocus={() => {
                  if (!sourcePinned) activeField = 'source';
                }}
                oninput={schedulePreflight}
              />
              <Button
                type="button"
                variant={activeField === 'source' ? 'default' : 'outline'}
                size="sm"
                disabled={sourcePinned}
                onclick={() => (activeField = 'source')}
              >
                <FolderOpen class="mr-1.5 size-3.5" aria-hidden="true" />
                Browse
              </Button>
            </div>

            <div class="mt-3 flex flex-wrap items-center gap-2 text-xs">
              {#if preflightLoading && !preflight}
                <span class="text-muted-foreground inline-flex items-center gap-1.5">
                  <Loader2 class="size-3 animate-spin" aria-hidden="true" />
                  Checking folder…
                </span>
              {:else}
                {#each formatHealthPills(preflight?.source, false) as pill (pill.label)}
                  <span
                    class={
                      pill.ok
                        ? 'inline-flex items-center gap-1 rounded-full bg-emerald-500/15 px-2.5 py-0.5 font-medium text-emerald-400'
                        : 'bg-destructive/15 text-destructive-text inline-flex items-center gap-1 rounded-full px-2.5 py-0.5 font-medium'
                    }
                  >
                    {#if pill.ok}
                      <CheckCircle2 class="size-3" aria-hidden="true" />
                    {:else}
                      <XCircle class="size-3" aria-hidden="true" />
                    {/if}
                    {pill.label}
                  </span>
                {/each}
                {#if
                  preflight?.source.sampleAudioCount !== null &&
                  preflight?.source.sampleAudioCount !== undefined
                }
                  <span class="text-muted-foreground rounded-full bg-white/5 px-2.5 py-0.5">
                    {preflight.source.sampleAudioCount.toLocaleString()}{preflight.source
                      .sampleAudioCountCapped
                      ? '+'
                      : ''}
                    audio files detected
                  </span>
                {/if}
              {/if}
            </div>
          </section>

          <!-- Destination Directory Card -->
          <section
            class={
              activeField === 'destination'
                ? 'bg-card border-primary/50 rounded-2xl border p-5 shadow-sm transition-colors'
                : 'bg-card border-border rounded-2xl border p-5 transition-colors'
            }
          >
            <div class="mb-3 flex items-start justify-between gap-3">
              <div>
                <Label for="setup-dest-path" class="text-sm font-semibold">
                  Organized library folder
                </Label>
                <p class="text-muted-foreground mt-0.5 text-xs">
                  Writable output folder where tagged, organized music is stored. Must not overlap
                  the source folder.
                </p>
              </div>
              {#if destinationPinned}
                <Badge variant="secondary" class="shrink-0 gap-1 font-mono text-xs">
                  <Lock class="size-3" aria-hidden="true" />
                  {destinationSetting?.pinnedBy?.variable ?? 'DESTINATION_DIRECTORY'}
                </Badge>
              {/if}
            </div>

            <div class="flex items-center gap-2">
              <Input
                id="setup-dest-path"
                type="text"
                bind:value={destinationPath}
                disabled={destinationPinned}
                class="font-mono text-xs"
                placeholder="/music/destination"
                onfocus={() => {
                  if (!destinationPinned) activeField = 'destination';
                }}
                oninput={schedulePreflight}
              />
              <Button
                type="button"
                variant={activeField === 'destination' ? 'default' : 'outline'}
                size="sm"
                disabled={destinationPinned}
                onclick={() => (activeField = 'destination')}
              >
                <FolderOpen class="mr-1.5 size-3.5" aria-hidden="true" />
                Browse
              </Button>
            </div>

            <div class="mt-3 flex flex-wrap items-center gap-2 text-xs">
              {#each formatHealthPills(preflight?.destination, true) as pill (pill.label)}
                <span
                  class={
                    pill.ok
                      ? 'inline-flex items-center gap-1 rounded-full bg-emerald-500/15 px-2.5 py-0.5 font-medium text-emerald-400'
                      : 'bg-destructive/15 text-destructive-text inline-flex items-center gap-1 rounded-full px-2.5 py-0.5 font-medium'
                  }
                >
                  {#if pill.ok}
                    <CheckCircle2 class="size-3" aria-hidden="true" />
                  {:else}
                    <XCircle class="size-3" aria-hidden="true" />
                  {/if}
                  {pill.label}
                </span>
              {/each}
              {#if
                preflight?.destination.freeSpaceBytes !== null &&
                preflight?.destination.freeSpaceBytes !== undefined
              }
                <span class="text-muted-foreground rounded-full bg-white/5 px-2.5 py-0.5">
                  {formatFileSize(preflight.destination.freeSpaceBytes)} free
                </span>
              {/if}
            </div>
          </section>

          <!-- Download Staging Directory Card -->
          <section
            class={
              activeField === 'download'
                ? 'bg-card border-primary/50 rounded-2xl border p-5 shadow-sm transition-colors'
                : 'bg-card border-border rounded-2xl border p-5 transition-colors'
            }
          >
            <div class="mb-3 flex items-start justify-between gap-3">
              <div>
                <div class="flex items-center gap-2">
                  <Label for="setup-download-path" class="text-sm font-semibold">
                    Download staging folder
                  </Label>
                  <Badge variant="outline" class="text-xs">Optional</Badge>
                </div>
                <p class="text-muted-foreground mt-0.5 text-xs">
                  Writable staging directory for wishlist downloads before they are imported.
                </p>
              </div>
              {#if downloadPinned}
                <Badge variant="secondary" class="shrink-0 gap-1 font-mono text-xs">
                  <Lock class="size-3" aria-hidden="true" />
                  {downloadSetting?.pinnedBy?.variable ?? 'DOWNLOAD_DIRECTORY'}
                </Badge>
              {/if}
            </div>

            <div class="flex items-center gap-2">
              <Input
                id="setup-download-path"
                type="text"
                bind:value={downloadPath}
                disabled={downloadPinned}
                class="font-mono text-xs"
                placeholder="/data/downloads"
                onfocus={() => {
                  if (!downloadPinned) activeField = 'download';
                }}
                oninput={schedulePreflight}
              />
              <Button
                type="button"
                variant={activeField === 'download' ? 'default' : 'outline'}
                size="sm"
                disabled={downloadPinned}
                onclick={() => (activeField = 'download')}
              >
                <FolderOpen class="mr-1.5 size-3.5" aria-hidden="true" />
                Browse
              </Button>
            </div>

            <div class="mt-3 flex flex-wrap items-center gap-2 text-xs">
              {#each formatHealthPills(preflight?.download, true) as pill (pill.label)}
                <span
                  class={
                    pill.ok
                      ? 'inline-flex items-center gap-1 rounded-full bg-emerald-500/15 px-2.5 py-0.5 font-medium text-emerald-400'
                      : 'bg-destructive/15 text-destructive-text inline-flex items-center gap-1 rounded-full px-2.5 py-0.5 font-medium'
                  }
                >
                  {#if pill.ok}
                    <CheckCircle2 class="size-3" aria-hidden="true" />
                  {:else}
                    <XCircle class="size-3" aria-hidden="true" />
                  {/if}
                  {pill.label}
                </span>
              {/each}
              {#if
                preflight?.download.freeSpaceBytes !== null &&
                preflight?.download.freeSpaceBytes !== undefined
              }
                <span class="text-muted-foreground rounded-full bg-white/5 px-2.5 py-0.5">
                  {formatFileSize(preflight.download.freeSpaceBytes)} free
                </span>
              {/if}
            </div>
          </section>
        </div>

        <!-- Right column: Elevated Server Directory Picker -->
        <div class="lg:col-span-5">
          <div class="lg:sticky lg:top-24 lg:h-[540px]">
            <ServerFolderBrowser
              targetLabel={activeFieldLabel}
              initialPath={activeFieldPath}
              selectedPath={activeFieldPath}
              onSelect={handleFolderSelected}
            />
          </div>
        </div>
      </div>
    {:else if step === 2}
      <!-- STEP 2: METADATA PROVIDERS -->
      <div class="mb-6">
        <h1 class="text-2xl font-semibold tracking-tight">Connect metadata providers</h1>
        <p class="text-muted-foreground mt-1 text-sm">
          Every integration below is optional. Add the keys you have now or skip ahead and configure
          them anytime in Settings.
        </p>
      </div>

      {#if step2Error}
        <div class="mb-5">
          <StatusLine tone="error">{step2Error}</StatusLine>
        </div>
      {/if}
      {#if step2SavedNotice}
        <div class="mb-5">
          <StatusLine tone="success">{step2SavedNotice}</StatusLine>
        </div>
      {/if}

      <div class="grid grid-cols-1 gap-5 md:grid-cols-2">
        <!-- AcoustID -->
        <section class="bg-card border-border flex flex-col gap-3 rounded-2xl border p-5">
          <div class="flex items-start justify-between gap-2">
            <div>
              <div class="flex items-center gap-2">
                <KeyRound class="text-primary size-4" aria-hidden="true" />
                <h2 class="text-sm font-semibold">AcoustID</h2>
                <Badge variant="secondary" class="text-xs">Recommended</Badge>
              </div>
              <p class="text-muted-foreground mt-1 text-xs">
                Identifies songs by audio fingerprint so tracks match automatically instead of
                waiting for manual review.
              </p>
            </div>
            {#if acoustIdSetting?.hasValue}
              <Badge
                variant="outline"
                class="shrink-0 border-emerald-500/30 bg-emerald-500/10 text-xs text-emerald-400"
              >
                Configured
              </Badge>
            {/if}
          </div>

          <div class="space-y-1.5">
            <Label for="setup-acoustid" class="text-xs">API key</Label>
            <Input
              id="setup-acoustid"
              type="password"
              bind:value={acoustIdKey}
              disabled={acoustIdSetting?.source === 'environment'}
              placeholder={
                acoustIdSetting?.hasValue
                  ? 'Saved — enter a new key to replace'
                  : 'Paste your AcoustID API key'
              }
              class="font-mono text-xs"
            />
          </div>
          <a
            href="https://acoustid.org/new-application"
            target="_blank"
            rel="noopener noreferrer"
            class="mh-inline-link inline-flex w-fit items-center gap-1 text-xs"
          >
            Get a free AcoustID key
            <ExternalLink class="size-3" aria-hidden="true" />
          </a>
        </section>

        <!-- Spotify -->
        <section class="bg-card border-border flex flex-col gap-3 rounded-2xl border p-5">
          <div class="flex items-start justify-between gap-2">
            <div>
              <div class="flex items-center gap-2">
                <Disc3 class="text-primary size-4" aria-hidden="true" />
                <h2 class="text-sm font-semibold">Spotify</h2>
                <Badge variant="outline" class="text-xs">Optional</Badge>
              </div>
              <p class="text-muted-foreground mt-1 text-xs">
                Enriches metadata and syncs liked songs & playlists. You can complete OAuth sign-in
                after setup in Settings → Sources.
              </p>
            </div>
            {#if spotifySaved?.hasClientSecret}
              <Badge
                variant="outline"
                class="shrink-0 border-emerald-500/30 bg-emerald-500/10 text-xs text-emerald-400"
              >
                Configured
              </Badge>
            {/if}
          </div>

          <div class="grid grid-cols-1 gap-2.5 sm:grid-cols-2">
            <div class="space-y-1.5">
              <Label for="setup-spotify-id" class="text-xs">Client ID</Label>
              <Input
                id="setup-spotify-id"
                type="text"
                bind:value={spotifyClientId}
                placeholder="Spotify Client ID"
                class="font-mono text-xs"
              />
            </div>
            <div class="space-y-1.5">
              <Label for="setup-spotify-secret" class="text-xs">Client Secret</Label>
              <Input
                id="setup-spotify-secret"
                type="password"
                bind:value={spotifyClientSecret}
                placeholder={
                  spotifySaved?.hasClientSecret
                    ? 'Saved — enter to replace'
                    : 'Spotify Client Secret'
                }
                class="font-mono text-xs"
              />
            </div>
          </div>

          {#if appSettings?.spotify.redirectUri}
            <p class="text-muted-foreground text-xs">
              Redirect URI:
              <span class="text-foreground font-mono select-all">
                {appSettings.spotify.redirectUri}
              </span>
            </p>
          {/if}
        </section>

        <!-- Last.fm -->
        <section class="bg-card border-border flex flex-col gap-3 rounded-2xl border p-5">
          <div class="flex items-start justify-between gap-2">
            <div>
              <div class="flex items-center gap-2">
                <KeyRound class="text-muted-foreground size-4" aria-hidden="true" />
                <h2 class="text-sm font-semibold">Last.fm</h2>
                <Badge variant="outline" class="text-xs">Optional</Badge>
              </div>
              <p class="text-muted-foreground mt-1 text-xs">
                Enables per-user Last.fm scrobbling in Preferences.
              </p>
            </div>
            {#if lastFmKeySetting?.hasValue && lastFmSecretSetting?.hasValue}
              <Badge
                variant="outline"
                class="shrink-0 border-emerald-500/30 bg-emerald-500/10 text-xs text-emerald-400"
              >
                Configured
              </Badge>
            {/if}
          </div>

          <div class="grid grid-cols-1 gap-2.5 sm:grid-cols-2">
            <div class="space-y-1.5">
              <Label for="setup-lastfm-key" class="text-xs">API key</Label>
              <Input
                id="setup-lastfm-key"
                type="password"
                bind:value={lastFmKey}
                disabled={lastFmKeySetting?.source === 'environment'}
                placeholder={lastFmKeySetting?.hasValue ? 'Saved' : 'Last.fm API key'}
                class="font-mono text-xs"
              />
            </div>
            <div class="space-y-1.5">
              <Label for="setup-lastfm-secret" class="text-xs">Shared secret</Label>
              <Input
                id="setup-lastfm-secret"
                type="password"
                bind:value={lastFmSecret}
                disabled={lastFmSecretSetting?.source === 'environment'}
                placeholder={lastFmSecretSetting?.hasValue ? 'Saved' : 'Last.fm shared secret'}
                class="font-mono text-xs"
              />
            </div>
          </div>
        </section>

        <!-- AI Quality Grading -->
        <section class="bg-card border-border flex flex-col gap-3 rounded-2xl border p-5">
          <div class="flex items-start justify-between gap-2">
            <div>
              <div class="flex items-center gap-2">
                <Sparkles class="text-muted-foreground size-4" aria-hidden="true" />
                <h2 class="text-sm font-semibold">AI quality grading</h2>
                <Badge variant="outline" class="text-xs">Optional</Badge>
              </div>
              <p class="text-muted-foreground mt-1 text-xs">
                Grades tags via an OpenAI-compatible endpoint (OpenRouter by default) and flags
                issues for review.
              </p>
            </div>
            {#if gradingKeySetting?.hasValue}
              <Badge
                variant="outline"
                class="shrink-0 border-emerald-500/30 bg-emerald-500/10 text-xs text-emerald-400"
              >
                Configured
              </Badge>
            {/if}
          </div>

          <div class="space-y-2.5">
            <div class="space-y-1.5">
              <Label for="setup-grading-key" class="text-xs">API key</Label>
              <Input
                id="setup-grading-key"
                type="password"
                bind:value={gradingKey}
                disabled={gradingKeySetting?.source === 'environment'}
                placeholder={
                  gradingKeySetting?.hasValue
                    ? 'Saved — enter to replace'
                    : 'OpenRouter / OpenAI API key'
                }
                class="font-mono text-xs"
              />
            </div>
            <div class="grid grid-cols-1 gap-2.5 sm:grid-cols-2">
              <div class="space-y-1.5">
                <Label for="setup-grading-url" class="text-xs">Endpoint URL</Label>
                <Input
                  id="setup-grading-url"
                  type="url"
                  bind:value={gradingBaseUrl}
                  disabled={gradingUrlSetting?.source === 'environment'}
                  placeholder={gradingUrlSetting?.defaultValue ?? 'https://openrouter.ai/api/v1'}
                  class="font-mono text-xs"
                />
              </div>
              <div class="space-y-1.5">
                <Label for="setup-grading-model" class="text-xs">Model</Label>
                <Input
                  id="setup-grading-model"
                  type="text"
                  bind:value={gradingModel}
                  disabled={gradingModelSetting?.source === 'environment'}
                  placeholder={gradingModelSetting?.defaultValue ?? 'qwen/qwen4-35b-a3b'}
                  class="font-mono text-xs"
                />
              </div>
            </div>
          </div>
        </section>
      </div>
    {:else}
      <!-- STEP 3: REVIEW AND SCAN -->
      <div class="mb-6">
        <h1 class="text-2xl font-semibold tracking-tight">Review and start scanning</h1>
        <p class="text-muted-foreground mt-1 text-sm">
          Everything is saved. Start your first library scan now or head straight to Overview.
        </p>
      </div>

      {#if finishError}
        <div class="mb-5">
          <StatusLine tone="error">{finishError}</StatusLine>
        </div>
      {/if}

      <div class="grid grid-cols-1 gap-6 lg:grid-cols-12">
        <section class="bg-card border-border rounded-2xl border p-5 lg:col-span-7">
          <h2 class="text-sm font-semibold">Library folders</h2>
          <dl class="divide-border mt-3 divide-y text-sm">
            <div class="flex flex-col justify-between gap-1 py-3 sm:flex-row sm:items-center">
              <dt class="text-muted-foreground">Source music folder</dt>
              <dd class="font-mono text-xs">{sourcePath}</dd>
            </div>
            <div class="flex flex-col justify-between gap-1 py-3 sm:flex-row sm:items-center">
              <dt class="text-muted-foreground">Organized library folder</dt>
              <dd class="font-mono text-xs">{destinationPath}</dd>
            </div>
            <div class="flex flex-col justify-between gap-1 py-3 sm:flex-row sm:items-center">
              <dt class="text-muted-foreground">Download staging folder</dt>
              <dd class="font-mono text-xs">{downloadPath}</dd>
            </div>
          </dl>
          {#if
            preflight?.source.sampleAudioCount !== null &&
            preflight?.source.sampleAudioCount !== undefined
          }
            <div
              class="mt-3 flex items-center gap-2 rounded-xl bg-emerald-500/10 px-3.5 py-2.5 text-xs text-emerald-400"
            >
              <CheckCircle2 class="size-4 shrink-0" aria-hidden="true" />
              <span>
                Ready to index {preflight.source.sampleAudioCount.toLocaleString()}{preflight.source
                  .sampleAudioCountCapped
                  ? '+'
                  : ''}
                audio files from <span class="font-mono">{sourcePath}</span>.
              </span>
            </div>
          {/if}
        </section>

        <section class="bg-card border-border rounded-2xl border p-5 lg:col-span-5">
          <h2 class="text-sm font-semibold">Metadata providers</h2>
          <ul class="divide-border mt-3 divide-y text-sm">
            {#each configuredProviderSummary as provider (provider.name)}
              <li class="flex items-center justify-between py-2.5">
                <span class="font-medium">{provider.name}</span>
                <span
                  class={
                    provider.configured
                      ? 'text-xs text-emerald-400'
                      : 'text-muted-foreground text-xs'
                  }
                >
                  {provider.detail}
                </span>
              </li>
            {/each}
          </ul>
          <p class="text-muted-foreground mt-4 text-xs">
            You can relaunch this wizard or edit any folder or API key anytime in
            <a href="/settings" class="mh-inline-link">Settings</a>.
          </p>
        </section>
      </div>
    {/if}
  </main>

  <!-- Sticky bottom action bar -->
  {#if !loading && !loadError}
    <footer class="border-border bg-card/60 sticky bottom-0 z-20 border-t backdrop-blur-md">
      <div
        class="mx-auto flex w-full max-w-6xl flex-wrap items-center justify-between gap-3 px-4 py-4 sm:px-6"
      >
        <div class="flex items-center gap-2">
          <Button
            type="button"
            variant="ghost"
            size="sm"
            busy={skipping || finishing}
            onclick={() => void handleSkip()}
          >
            {#if skipping}
              <Loader2 class="mr-1.5 size-3.5 animate-spin" aria-hidden="true" />
            {/if}
            Skip for now
          </Button>
          {#if step > 1}
            <Button
              type="button"
              variant="outline"
              size="sm"
              busy={step2Saving || finishing}
              onclick={() => (step = step === 3 ? 2 : 1)}
            >
              <ArrowLeft class="mr-1.5 size-3.5" aria-hidden="true" />
              Back
            </Button>
          {/if}
        </div>

        <div class="flex items-center gap-2">
          {#if step === 1}
            <Button
              type="button"
              busy={step1Saving}
              disabled={!canContinueStep1}
              onclick={() => void handleStep1Continue()}
            >
              {#if step1Saving}
                <Loader2 class="mr-1.5 size-4 animate-spin" aria-hidden="true" />
                Saving…
              {:else}
                Continue
                <ArrowRight class="ml-1.5 size-4" aria-hidden="true" />
              {/if}
            </Button>
          {:else if step === 2}
            <Button type="button" busy={step2Saving} onclick={() => void handleStep2Continue()}>
              {#if step2Saving}
                <Loader2 class="mr-1.5 size-4 animate-spin" aria-hidden="true" />
                Saving…
              {:else}
                Continue
                <ArrowRight class="ml-1.5 size-4" aria-hidden="true" />
              {/if}
            </Button>
          {:else}
            <Button
              type="button"
              variant="outline"
              busy={finishing}
              onclick={() => void finishWizard(false)}
            >
              Finish without scanning
            </Button>
            <Button type="button" busy={finishing} onclick={() => void finishWizard(true)}>
              {#if finishing}
                <Loader2 class="mr-1.5 size-4 animate-spin" aria-hidden="true" />
                Starting…
              {:else}
                <Play class="mr-1.5 size-4" aria-hidden="true" />
                Start initial scan
              {/if}
            </Button>
          {/if}
        </div>
      </div>
    </footer>
  {/if}
</div>
