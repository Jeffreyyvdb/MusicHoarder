<script lang="ts">
  import { untrack } from 'svelte';
  import { poll } from '#lib/poll.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Badge } from '#lib/components/ui/badge/index.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import StagedSourceReleaseBanner, {
    releaseAnnouncement
  } from '#lib/components/settings/StagedSourceReleaseBanner.svelte';
  import YouTubeCookiesCard from '#lib/components/settings/YouTubeCookiesCard.svelte';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import SettingsFailedBanner from '#lib/components/settings/SettingsFailedBanner.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import FieldRow from '#lib/components/settings/FieldRow.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import { joinDescribedBy } from '#lib/components/settings/field-wiring.ts';
  import { COPY_FAILED_MESSAGE, copyText } from '#lib/components/settings/copy-text.ts';
  import {
    fetchAndCacheSoulseekStatus,
    fetchAndCacheSpotifyCredentials,
    fetchAndCacheSpotifyStatus,
    fetchAndCacheStagedPreview,
    fetchAndCacheStagedStatus,
    fetchAndCacheSyncStatus,
    hasUnsettledSourcesEndpoints,
    syncSourcesLoadedFlag
  } from '#lib/components/settings/section-cache-loaders.ts';
  import type { SettingsState } from '#lib/components/settings/settings-state.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import {
    disconnectSpotify,
    fetchSpotifyConnectUrl,
    fetchSpotifyCredentials,
    fetchSpotifyStatus,
    fetchStagedSourcePreview,
    fetchStagedSourceStatus,
    saveSpotifyCredentials,
    soulseek,
    startStagedSourceRelease,
    sync,
    updateSettings,
    type SoulseekStatus,
    type SpotifyCredentialsResponse,
    type SpotifyStatusResponse,
    type StagedSourceReleasePreview,
    type StagedSourceReleaseSnapshot,
    type SyncStatus
  } from '#lib/api-client.ts';
  import { formatDate, formatFileSize } from '#lib/formatters.ts';
  import { spotifyLoginNotice } from '#lib/spotify-login.ts';
  import { toast } from 'svelte-sonner';
  import { Check, CircleCheck, Copy, Loader2 } from '@lucide/svelte';

  type Props = {
    admin: boolean;
    demo: boolean;
    settingsState: SettingsState;
  };

  const { admin, demo, settingsState }: Props = $props();

  const formatBytes = (bytes: number) => (bytes > 0 ? formatFileSize(bytes) : '0 B');

  // A disclosure's summary line in a section footer: the 18px footnote line plus py-2 is 34px,
  // so a pseudo-element grows the hit area to 44pt without spacing the footer out.
  const SUMMARY =
    'text-primary relative w-fit cursor-pointer py-2 select-none after:absolute after:inset-x-0 after:-inset-y-[5px]';

  // ── section loading state ──────────────────────────────────────────────────────
  let isLoading = $state(
    untrack(() => admin && hasUnsettledSourcesEndpoints(settingsState.sources))
  );

  // ── soulseek & sync status (admin-only, read-only) ────────────────────────────
  let soulseekStatus = $state<SoulseekStatus | null>(
    untrack(() => settingsState.sources.soulseekStatus)
  );
  let soulseekLoaded = $state(
    untrack(() => settingsState.sources.loaded || settingsState.sources.soulseekLoaded)
  );
  let soulseekFailed = $state(untrack(() => settingsState.sources.soulseekFailed));
  let soulseekRetrying = $state(false);

  let syncStatus = $state<SyncStatus | null>(untrack(() => settingsState.sources.syncStatus));
  let syncLoaded = $state(
    untrack(() => settingsState.sources.loaded || settingsState.sources.syncLoaded)
  );
  let syncFailed = $state(untrack(() => settingsState.sources.syncFailed));
  let syncRetrying = $state(false);

  const soulseekValue = $derived.by(() => {
    if (!soulseekLoaded) return 'Loading…';
    if (!soulseekStatus) return 'Unavailable';
    if (!soulseekStatus.configured) return 'Not configured';
    return soulseekStatus.connected ? 'Connected' : 'Disconnected';
  });
  const syncValue = $derived.by(() => {
    if (!syncLoaded) return 'Loading…';
    return syncStatus ? syncStatus.mode : 'Unavailable';
  });

  // ── spotify credential form state ─────────────────────────────────────────────
  const drafts = untrack(() => settingsState.drafts);
  let isSaving = $state(false);
  let showSecret = $state(false);
  let savedCredentials = $state<SpotifyCredentialsResponse | null>(
    untrack(() => settingsState.sources.savedCredentials)
  );
  let spotifyCredentialsLoaded = $state(
    untrack(() => settingsState.sources.loaded || settingsState.sources.spotifyCredentialsLoaded)
  );
  let spotifyCredentialsFailed = $state(
    untrack(() => settingsState.sources.spotifyCredentialsFailed)
  );
  let spotifyStatus = $state<SpotifyStatusResponse | null>(
    untrack(() => settingsState.sources.spotifyStatus)
  );
  let spotifyStatusLoaded = $state(
    untrack(() => settingsState.sources.loaded || settingsState.sources.spotifyStatusLoaded)
  );
  let spotifyStatusFailed = $state(untrack(() => settingsState.sources.spotifyStatusFailed));
  let spotifyRetrying = $state(false);
  const spotifyFailed = $derived(spotifyCredentialsFailed || spotifyStatusFailed);
  const spotifyLoaded = $derived(spotifyCredentialsLoaded && spotifyStatusLoaded);
  let saveResult = $state<{ success: boolean; message: string } | null>(null);
  let isConnecting = $state(false);
  let spotifyError = $state<string | null>(null);
  let disconnectOpen = $state(false);
  let redirectCopied = $state(false);

  // ── staged-source release ─────────────────────────────────────────────────────
  // Downloads are copied into the library; once verified, the staged copy is dead weight.
  // Toggle = hourly sweep; "Release now" = one immediate run with progress.
  let stagedPreview = $state<StagedSourceReleasePreview | null>(
    untrack(() => settingsState.sources.stagedPreview)
  );
  let stagedPreviewLoaded = $state(untrack(() => settingsState.sources.stagedPreviewLoaded));
  let stagedPreviewFailed = $state(untrack(() => settingsState.sources.stagedPreviewFailed));
  let stagedPreviewLoading = $state(false);
  let stagedSnapshot = $state<StagedSourceReleaseSnapshot | null>(
    untrack(() => settingsState.sources.stagedSnapshot)
  );
  let stagedStatusFailed = $state(untrack(() => settingsState.sources.stagedStatusFailed));
  let stagedStatusRetrying = $state(false);
  let stagedToggleBusy = $state(false);
  let stagedToggleError = $state<string | null>(null);
  let stagedStartError = $state<string | null>(null);
  let releaseDialogOpen = $state(false);
  let releaseStarting = $state(false);
  const stagedRunning = $derived(stagedSnapshot?.status === 'running');
  // A purge in progress blocks a release too; the server refuses with a message saying so.
  const releaseDisabled = $derived(
    stagedRunning ||
      releaseStarting ||
      !stagedPreview ||
      !!stagedPreview.unavailableReason ||
      stagedPreview.eligible === 0
  );

  async function loadSpotifyCredentials(isCancelled?: () => boolean): Promise<void> {
    const ok = await fetchAndCacheSpotifyCredentials(
      settingsState.sources,
      fetchSpotifyCredentials,
      isCancelled
    );
    if (isCancelled?.()) return;
    if (ok) {
      savedCredentials = settingsState.sources.savedCredentials;
      spotifyCredentialsLoaded = true;
      spotifyCredentialsFailed = false;
      if (savedCredentials?.clientId && !drafts.clientId) {
        drafts.clientId = savedCredentials.clientId;
      }
    } else {
      spotifyCredentialsFailed = settingsState.sources.spotifyCredentialsFailed;
    }
  }

  async function loadSpotifyStatus(isCancelled?: () => boolean): Promise<void> {
    const ok = await fetchAndCacheSpotifyStatus(
      settingsState.sources,
      fetchSpotifyStatus,
      isCancelled
    );
    if (isCancelled?.()) return;
    if (ok) {
      spotifyStatus = settingsState.sources.spotifyStatus;
      spotifyStatusLoaded = true;
      spotifyStatusFailed = false;
    } else {
      spotifyStatusFailed = settingsState.sources.spotifyStatusFailed;
    }
  }

  async function retrySpotify() {
    if (spotifyRetrying) return;
    spotifyRetrying = true;
    try {
      const tasks: Promise<void>[] = [];
      if (!spotifyCredentialsLoaded || spotifyCredentialsFailed) {
        tasks.push(loadSpotifyCredentials());
      }
      if (!spotifyStatusLoaded || spotifyStatusFailed) {
        tasks.push(loadSpotifyStatus());
      }
      await Promise.all(tasks);
      syncSourcesLoadedFlag(settingsState.sources);
    } finally {
      spotifyRetrying = false;
    }
  }

  async function loadStagedStatus(isCancelled?: () => boolean): Promise<void> {
    const ok = await fetchAndCacheStagedStatus(
      settingsState.sources,
      fetchStagedSourceStatus,
      isCancelled
    );
    if (isCancelled?.()) return;
    if (ok) {
      stagedSnapshot = settingsState.sources.stagedSnapshot;
      stagedStatusFailed = false;
    } else {
      stagedStatusFailed = settingsState.sources.stagedStatusFailed;
    }
  }

  async function retryStagedStatus() {
    if (stagedStatusRetrying) return;
    stagedStatusRetrying = true;
    try {
      await loadStagedStatus();
      syncSourcesLoadedFlag(settingsState.sources);
    } finally {
      stagedStatusRetrying = false;
    }
  }

  async function loadSoulseekStatus(isCancelled?: () => boolean): Promise<void> {
    const ok = await fetchAndCacheSoulseekStatus(
      settingsState.sources,
      () => soulseek.getStatus(),
      isCancelled
    );
    if (isCancelled?.()) return;
    if (ok) {
      soulseekStatus = settingsState.sources.soulseekStatus;
      soulseekLoaded = true;
      soulseekFailed = false;
    } else {
      soulseekFailed = settingsState.sources.soulseekFailed;
    }
  }

  async function retrySoulseek() {
    if (soulseekRetrying) return;
    soulseekRetrying = true;
    try {
      await loadSoulseekStatus();
      syncSourcesLoadedFlag(settingsState.sources);
    } finally {
      soulseekRetrying = false;
    }
  }

  async function loadSyncStatus(isCancelled?: () => boolean): Promise<void> {
    const ok = await fetchAndCacheSyncStatus(
      settingsState.sources,
      () => sync.getStatus(),
      isCancelled
    );
    if (isCancelled?.()) return;
    if (ok) {
      syncStatus = settingsState.sources.syncStatus;
      syncLoaded = true;
      syncFailed = false;
    } else {
      syncFailed = settingsState.sources.syncFailed;
    }
  }

  async function retrySync() {
    if (syncRetrying) return;
    syncRetrying = true;
    try {
      await loadSyncStatus();
      syncSourcesLoadedFlag(settingsState.sources);
    } finally {
      syncRetrying = false;
    }
  }

  async function refreshStagedPreview() {
    if (stagedPreviewLoading) return;
    stagedPreviewLoading = true;
    try {
      const ok = await fetchAndCacheStagedPreview(settingsState.sources, fetchStagedSourcePreview);
      if (ok) {
        stagedPreview = settingsState.sources.stagedPreview;
        stagedPreviewLoaded = true;
        stagedPreviewFailed = false;
      } else {
        stagedPreviewFailed = settingsState.sources.stagedPreviewFailed;
      }
    } finally {
      stagedPreviewLoading = false;
    }
  }

  $effect(() => {
    if (!admin) {
      isLoading = false;
      return;
    }
    if (!hasUnsettledSourcesEndpoints(settingsState.sources)) {
      isLoading = false;
      return;
    }
    let cancelled = false;
    const isCancelled = () => cancelled;
    void (async () => {
      isLoading = true;
      try {
        const s = settingsState.sources;
        const tasks: Promise<unknown>[] = [untrack(() => settingsState.ensureSettings(admin))];
        if (!s.spotifyCredentialsLoaded && !s.spotifyCredentialsFailed) {
          tasks.push(loadSpotifyCredentials(isCancelled));
        }
        if (!s.spotifyStatusLoaded && !s.spotifyStatusFailed) {
          tasks.push(loadSpotifyStatus(isCancelled));
        }
        if (!s.stagedStatusLoaded && !s.stagedStatusFailed) {
          tasks.push(loadStagedStatus(isCancelled));
        }
        if (!s.soulseekLoaded && !s.soulseekFailed) {
          tasks.push(loadSoulseekStatus(isCancelled));
        }
        if (!s.syncLoaded && !s.syncFailed) {
          tasks.push(loadSyncStatus(isCancelled));
        }
        await Promise.all(tasks);
        if (!cancelled) syncSourcesLoadedFlag(settingsState.sources);
      } finally {
        if (!cancelled) isLoading = false;
      }
    })();
    return () => {
      cancelled = true;
    };
  });

  // Its own effect, not part of the load above: the settings document can arrive later, from the
  // failed-load banner's "Try again".
  const downloadsEnabled = $derived(admin && (settingsState.settings?.downloads.enabled ?? false));
  $effect(() => {
    if (
      downloadsEnabled &&
      !untrack(() => stagedPreviewLoaded || stagedPreviewFailed || stagedPreviewLoading)
    ) {
      void refreshStagedPreview();
    }
  });

  // Poll the staged-source release while running; refresh the preview once it settles.
  $effect(() => {
    if (stagedSnapshot?.status !== 'running') return;
    let cancelled = false;
    const tick = async () => {
      try {
        const snap = await fetchStagedSourceStatus();
        if (cancelled) return;
        stagedSnapshot = snap;
        settingsState.sources.stagedSnapshot = snap;
        if (snap.status !== 'running') void refreshStagedPreview();
      } catch {
        // keep polling on transient errors
      }
    };
    const stop = poll(tick, 1500);
    return () => {
      cancelled = true;
      stop();
    };
  });

  // Only changes seen on this visit are spoken — a release that finished earlier is not news.
  $effect(() => {
    const snapshot = stagedSnapshot;
    if (isLoading) return;
    const status = snapshot?.status ?? 'idle';
    if (
      settingsState.sources.stagedSeen !== null &&
      status !== settingsState.sources.stagedSeen &&
      snapshot
    ) {
      const msg = releaseAnnouncement(snapshot);
      if (msg) {
        liveAnnouncer.announce(msg, { politeness: 'polite', channel: 'settings-status' });
      }
    }
    settingsState.sources.stagedSeen = status;
  });

  async function onToggleReleaseStagedSources(next: boolean) {
    if (!settingsState.settings) return;
    stagedToggleBusy = true;
    stagedToggleError = null;
    const setReleaseStaged = (value: boolean) => {
      if (settingsState.settings) {
        settingsState.settings = {
          ...settingsState.settings,
          downloads: { ...settingsState.settings.downloads, releaseStagedSources: value }
        };
      }
    };
    const err = await settingsState.commitSetting('releaseStagedSources', {
      read: () => settingsState.settings?.downloads.releaseStagedSources ?? false,
      write: setReleaseStaged,
      next,
      save: async () => {
        await settingsState.inOrder(() =>
          updateSettings({ downloads: { releaseStagedSources: next } })
        );
      }
    });
    if (err) {
      stagedToggleError = err instanceof Error ? err.message : 'Could not change that setting.';
    }
    stagedToggleBusy = false;
  }

  async function handleReleaseStagedSources() {
    if (releaseStarting) return;
    stagedStartError = null;
    releaseStarting = true;
    const response = await startStagedSourceRelease()
      .catch(() => ({ ok: false as const, message: 'Couldn’t reach the server. Try again.' }))
      .finally(() => (releaseStarting = false));
    if (!response.ok) {
      stagedStartError = response.message;
      return;
    }
    const runningSnapshot: StagedSourceReleaseSnapshot = {
      status: 'running',
      mode: 'manual',
      jobId: response.jobId,
      startedAt: new Date().toISOString(),
      completedAt: null,
      candidates: 0,
      released: 0,
      alreadyMissing: 0,
      skippedVerification: 0,
      raced: 0,
      failed: 0,
      bytesReclaimed: 0,
      error: null
    };
    stagedSnapshot = runningSnapshot;
    stagedStatusFailed = false;
    settingsState.sources.stagedSnapshot = runningSnapshot;
    settingsState.sources.stagedStatusLoaded = true;
    settingsState.sources.stagedStatusFailed = false;
    syncSourcesLoadedFlag(settingsState.sources);
  }

  async function handleSaveCredentials() {
    if (!drafts.clientId.trim() || !drafts.clientSecret.trim()) {
      saveResult = { success: false, message: 'Both Client ID and Client Secret are required.' };
      return;
    }
    isSaving = true;
    saveResult = null;
    try {
      await saveSpotifyCredentials(drafts.clientId.trim(), drafts.clientSecret.trim());
      saveResult = { success: true, message: 'Spotify credentials saved.' };
      savedCredentials = { clientId: drafts.clientId.trim(), hasClientSecret: true };
      spotifyCredentialsLoaded = true;
      spotifyCredentialsFailed = false;
      settingsState.sources.savedCredentials = savedCredentials;
      settingsState.sources.spotifyCredentialsLoaded = true;
      settingsState.sources.spotifyCredentialsFailed = false;
      syncSourcesLoadedFlag(settingsState.sources);
      drafts.clientSecret = '';
      void settingsState.refreshProviderModules();
    } catch (err) {
      saveResult = {
        success: false,
        message: err instanceof Error ? err.message : 'Failed to save credentials.'
      };
    } finally {
      isSaving = false;
    }
  }

  async function handleConnectSpotify() {
    isConnecting = true;
    spotifyError = null;
    try {
      const { authorizationUrl } = await fetchSpotifyConnectUrl();
      window.location.href = authorizationUrl;
    } catch (err) {
      spotifyError = err instanceof Error ? err.message : 'Could not start the Spotify connection.';
      isConnecting = false;
    }
  }

  async function handleDisconnectSpotify() {
    spotifyError = null;
    try {
      await disconnectSpotify();
      spotifyStatus = spotifyStatus
        ? {
            ...spotifyStatus,
            connected: false,
            connectedAt: null,
            reconnectNeeded: false,
            loginExpiresAt: null,
            loginExpiresSoon: false
          }
        : spotifyStatus;
      settingsState.sources.spotifyStatus = spotifyStatus;
    } catch (err) {
      spotifyError = err instanceof Error ? err.message : 'Could not disconnect Spotify.';
    }
  }

  const redirectUri = $derived(
    settingsState.settings?.spotify.oAuthRedirectBaseUrl
      ? `${settingsState.settings.spotify.oAuthRedirectBaseUrl.replace(/\/$/, '')}/api/spotify/callback`
      : 'http://127.0.0.1:5142/api/spotify/callback'
  );

  const spotifyNotice = $derived(spotifyLoginNotice(spotifyStatus));
  // A login to renew, rather than a first connection to make.
  const spotifyReconnect = $derived(
    spotifyStatus?.reconnectNeeded ||
      (spotifyStatus?.connected && (spotifyNotice !== null || !spotifyStatus.canSaveLikes))
  );

  const spotifyValue = $derived(
    spotifyStatus?.connected
      ? 'Connected'
      : spotifyStatus?.reconnectNeeded
        ? 'Reconnect needed'
        : savedCredentials?.hasClientSecret
          ? 'Credentials set'
          : demo
            ? 'Hidden in the demo'
            : admin && !spotifyLoaded
              ? 'Loading…'
              : 'Not configured'
  );

  // A failed copy says so (plain-http LAN hosts have no async clipboard); the text is selectable.
  async function copyRedirectUri() {
    if (!(await copyText(redirectUri))) {
      toast.error(COPY_FAILED_MESSAGE);
      liveAnnouncer.announce(COPY_FAILED_MESSAGE, {
        politeness: 'assertive',
        channel: 'settings-copy'
      });
      return;
    }
    redirectCopied = true;
    liveAnnouncer.announce('Redirect URI copied.', {
      politeness: 'polite',
      channel: 'settings-copy'
    });
    setTimeout(() => (redirectCopied = false), 2000);
  }

  // A read-only server path, or why there is none to show. The demo cannot read the settings
  // document (it is admin-only), so it says so instead of rendering an empty field.
  function pathText(value: string | null | undefined): string {
    if (value) return value;
    if (demo) return 'Hidden in the demo';
    if (settingsState.settingsFailed) return 'Unavailable';
    return settingsState.settingsLoading || isLoading ? 'Loading…' : 'Not set';
  }

  async function handleRetrySettings() {
    if (settingsState.settingsLoading) return;
    const settingsTask = settingsState.retrySettings(admin);
    const endpointTasks: Promise<unknown>[] = [];
    if (spotifyCredentialsFailed || spotifyStatusFailed) endpointTasks.push(retrySpotify());
    if (soulseekFailed) endpointTasks.push(retrySoulseek());
    if (syncFailed) endpointTasks.push(retrySync());
    if (stagedStatusFailed) endpointTasks.push(retryStagedStatus());
    const [resp] = await Promise.all([settingsTask, ...endpointTasks]);
    if (resp?.downloads.enabled && (!stagedPreviewLoaded || stagedPreviewFailed)) {
      void refreshStagedPreview();
    }
  }
</script>

{#snippet pathRow(label: string, value: string | null | undefined)}
  <GroupedList.Row {label}>
    <span class="text-subheadline text-muted-foreground font-mono break-all select-text md:text-xs">
      {pathText(value)}
    </span>
  </GroupedList.Row>
{/snippet}

{#if isLoading}
  <div class="flex items-center justify-center py-16" role="status" aria-label="Loading">
    <Loader2 class="text-muted-foreground size-6 animate-spin" aria-hidden="true" />
  </div>
{:else}
  <SettingsFailedBanner
    failed={settingsState.settingsFailed}
    retrying={settingsState.settingsLoading}
    onRetry={() => void handleRetrySettings()}
  />

  {#snippet sourcesFooter()}
    <p>
      MusicHoarder reads your original audio files from this folder without modifying them, then
      copies organized tracks into your library. Audio fingerprinting is configured on the server.
    </p>
    <p class="mt-1">
      These locations are managed by the server administrator and require a server restart to
      change.
    </p>
  {/snippet}

  <GroupedList.Section headingLevel={2} header="Source directories" footer={sourcesFooter}>
    {@render pathRow('Primary source', settingsState.settings?.paths.sourceDirectory)}
    {@render pathRow('Audio fingerprinting tool', settingsState.settings?.paths.fpcalcPath)}
  </GroupedList.Section>

  <!-- Spotify (sync source) -->
  {@const spotifySaveErrorId = saveResult && !saveResult.success ? 'spotify-save-error' : undefined}
  {@const spotifyErrorId = spotifyError ? 'spotify-error' : undefined}
  {@const spotifyInvalid = spotifySaveErrorId || spotifyErrorId ? true : undefined}
  {#snippet spotifyFooter()}
    <div class="flex flex-col gap-2">
      {#if saveResult}
        <StatusLine id={spotifySaveErrorId} tone={saveResult.success ? 'success' : 'error'}>
          {saveResult.message}
        </StatusLine>
      {/if}
      {#if spotifyError}
        <StatusLine id={spotifyErrorId} tone="error">{spotifyError}</StatusLine>
      {/if}
      {#if spotifyStatus?.reconnectNeeded}
        <StatusLine tone="error">{spotifyNotice}</StatusLine>
      {:else if spotifyNotice}
        <p>{spotifyNotice}</p>
      {/if}
      <p>Pulls liked songs, playlists and release metadata. Audio is never streamed.</p>
      {#if spotifyStatus?.connected && !spotifyStatus.canSaveLikes}
        <p>Reconnect Spotify so songs you like here can be saved to your Spotify Liked Songs.</p>
      {/if}
      <!-- Open until Spotify is connected: the steps are what someone setting it up needs. -->
      <details open={!spotifyStatus?.connected && !spotifyStatus?.reconnectNeeded}>
        <summary class={SUMMARY}>How to get Spotify API credentials</summary>
        <ol class="list-inside list-decimal space-y-1">
          <li>
            Open the
            <a
              href="https://developer.spotify.com/dashboard"
              target="_blank"
              rel="noopener noreferrer"
              class="mh-inline-link mh-inline-link-touch"
            >
              Spotify Developer Dashboard
            </a>.
          </li>
          <li>Create a new app (or use an existing one).</li>
          <li>
            Add the redirect URI above under <em>Settings → Redirect URIs</em>. Spotify does not
            allow <code class="bg-muted rounded px-1">localhost</code> — use a loopback IP like
            <code class="bg-muted rounded px-1">127.0.0.1</code>.
          </li>
          <li>Copy the Client ID and Client Secret here.</li>
        </ol>
      </details>
    </div>
  {/snippet}

  <GroupedList.Section headingLevel={2} header="Spotify sync source" footer={spotifyFooter}>
    <!-- When the connection was made is said here, not in the Spotify page's header. -->
    {#if spotifyFailed}
      <LoadErrorState
        variant="row"
        grouped={false}
        title="Couldn’t load Spotify status"
        retryLabel="Try again"
        retrying={spotifyRetrying}
        onRetry={retrySpotify}
      />
    {:else}
      <GroupedList.Row
        label="Status"
        value={spotifyValue}
        sublabel={spotifyStatus?.connected && spotifyStatus.connectedAt
          ? `Since ${formatDate(spotifyStatus.connectedAt)}`
          : undefined}
      >
        {#snippet trailing()}
          {#if spotifyStatus?.connected}
            <CircleCheck class="text-primary size-5" aria-hidden="true" />
          {/if}
        {/snippet}
      </GroupedList.Row>
    {/if}
    <FieldRow label="Client ID" for="client-id">
      {#snippet control({ describedBy })}
        <Input
          id="client-id"
          type="text"
          autocapitalize="off"
          autocorrect="off"
          spellcheck={false}
          enterkeyhint="next"
          placeholder="Your Spotify Client ID"
          bind:value={drafts.clientId}
          oninput={() => {
            saveResult = null;
            spotifyError = null;
          }}
          aria-invalid={spotifyInvalid}
          aria-describedby={joinDescribedBy(spotifySaveErrorId, spotifyErrorId, describedBy)}
          disabled={!admin}
          class="font-mono"
        />
      {/snippet}
    </FieldRow>
    <FieldRow
      label="Client secret"
      for="client-secret"
      hint={savedCredentials?.hasClientSecret && !drafts.clientSecret
        ? 'Already saved — enter a new value to replace it.'
        : undefined}
    >
      {#snippet control({ describedBy })}
        <div class="flex items-center gap-2">
          <Input
            id="client-secret"
            type={showSecret ? 'text' : 'password'}
            autocapitalize="off"
            autocorrect="off"
            spellcheck={false}
            autocomplete="off"
            placeholder={savedCredentials?.hasClientSecret
              ? '••••••••••••••••'
              : 'Your Spotify Client Secret'}
            bind:value={drafts.clientSecret}
            oninput={() => {
              saveResult = null;
              spotifyError = null;
            }}
            aria-invalid={spotifyInvalid}
            aria-describedby={joinDescribedBy(spotifySaveErrorId, spotifyErrorId, describedBy)}
            disabled={!admin}
            class="min-w-0 flex-1 font-mono"
          />
          <Button
            type="button"
            variant="gray"
            class="h-11 shrink-0 rounded-full px-4 md:h-8 md:px-3"
            aria-label={showSecret ? 'Hide Spotify Client Secret' : 'Show Spotify Client Secret'}
            onclick={() => (showSecret = !showSecret)}
          >
            {showSecret ? 'Hide' : 'Show'}
          </Button>
        </div>
      {/snippet}
    </FieldRow>
    <!-- Only from the settings document: before it loads (and for the demo, which cannot read
         it) the fallback would be a made-up loopback address, not this server's. -->
    {#if settingsState.settings}
      <!-- Shown whole (wrapping, select-all) rather than in a read-only field that cut it off at
           a phone's or a tablet pane's width: it has to be typed or pasted exactly. -->
      <FieldRow label="Redirect URI" hint="Add this exact URI to your Spotify app’s redirect URIs.">
        <div class="flex items-center gap-1">
          <p class="text-body min-w-0 flex-1 font-mono break-all select-all md:text-xs">
            {redirectUri}
          </p>
          <!-- 44pt on touch, 32px with a mouse. -->
          <Button
            variant="ghost"
            size="icon"
            class="shrink-0 pointer-coarse:size-11"
            onclick={copyRedirectUri}
            aria-label={redirectCopied ? 'Copied' : 'Copy redirect URI'}
            title="Copy redirect URI"
          >
            {#if redirectCopied}
              <Check class="text-primary size-4" aria-hidden="true" />
            {:else}
              <Copy class="size-4" aria-hidden="true" />
            {/if}
          </Button>
        </div>
      </FieldRow>
    {/if}
    {#if (settingsState.settings?.spotify.scopes ?? []).length > 0}
      <FieldRow label="Scopes requested">
        <div class="flex flex-wrap gap-1.5">
          {#each settingsState.settings?.spotify.scopes ?? [] as scope (scope)}
            <Badge variant="secondary" class="font-mono">{scope}</Badge>
          {/each}
        </div>
      </FieldRow>
    {/if}
    <ActionRow
      label="Save credentials"
      onclick={handleSaveCredentials}
      disabled={!admin || !drafts.clientId.trim() || !drafts.clientSecret.trim()}
      busy={isSaving}
    />
    {#if spotifyReconnect}
      <ActionRow
        label="Reconnect Spotify"
        onclick={handleConnectSpotify}
        disabled={!savedCredentials?.hasClientSecret || spotifyFailed}
        busy={isConnecting}
      />
    {/if}
    {#if spotifyStatus?.connected || spotifyStatus?.reconnectNeeded}
      <ActionRow label="Disconnect Spotify…" onclick={() => (disconnectOpen = true)} destructive />
    {:else}
      <ActionRow
        label="Connect Spotify"
        onclick={handleConnectSpotify}
        disabled={!savedCredentials?.hasClientSecret || spotifyFailed}
        busy={isConnecting}
      />
    {/if}
  </GroupedList.Section>

  <AlertDialog.Root bind:open={disconnectOpen}>
    <AlertDialog.Content>
      <AlertDialog.Header>
        <AlertDialog.Title>Disconnect Spotify?</AlertDialog.Title>
        <AlertDialog.Description>
          Liked songs and playlists stop syncing until you connect again.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
        <!-- Every Action here closes its dialog before starting its work (the Action would close
             it after the handler anyway), so a failure's toast never lands under a stale confirm
             or leaves a purge armed for a second one. -->
        <AlertDialog.Action
          variant="destructive"
          onclick={() => {
            disconnectOpen = false;
            void handleDisconnectSpotify();
          }}
        >
          Disconnect
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>

  <!-- Soulseek & sync (read-only status) -->
  {#if admin}
    <GroupedList.Section
      headingLevel={2}
      header="Soulseek and sync"
      footer="Read-only: both are configured with server environment variables."
    >
      {#if soulseekFailed}
        <LoadErrorState
          variant="row"
          grouped={false}
          title="Couldn’t load Soulseek status"
          retryLabel="Try again"
          retrying={soulseekRetrying}
          onRetry={retrySoulseek}
        />
      {:else}
        <GroupedList.Row
          label="Soulseek"
          sublabel={soulseekStatus?.configured
            ? soulseekStatus.version
              ? `Version ${soulseekStatus.version}`
              : undefined
            : soulseekLoaded && soulseekStatus
              ? 'Searches the Soulseek network for better-quality copies of your tracks.'
              : undefined}
          value={soulseekValue}
        >
          {#snippet trailing()}
            {#if soulseekStatus?.configured && soulseekStatus.connected}
              <CircleCheck class="text-primary size-5" aria-hidden="true" />
            {/if}
          {/snippet}
        </GroupedList.Row>
      {/if}
      {#if syncFailed}
        <LoadErrorState
          variant="row"
          grouped={false}
          title="Couldn’t load library sync status"
          retryLabel="Try again"
          retrying={syncRetrying}
          onRetry={retrySync}
        />
      {:else}
        <GroupedList.Row
          label="Library sync"
          sublabel={!syncLoaded || !syncStatus
            ? undefined
            : syncStatus.mode === 'Push'
              ? 'Pushing built tracks to the receiving deployment.'
              : syncStatus.mode === 'Receive'
                ? 'Receiving tracks pushed from another deployment.'
                : 'This deployment neither pushes nor receives.'}
          value={syncValue}
        />
        {#if syncLoaded && syncStatus?.mode === 'Push'}
          <GroupedList.Row label="Synced" value={syncStatus.outbox.synced.toLocaleString()} />
          <GroupedList.Row
            label="Pending"
            value={(syncStatus.outbox.pending + syncStatus.outbox.uploading).toLocaleString()}
          />
          <GroupedList.Row label="Failed" value={syncStatus.outbox.failed.toLocaleString()} />
          <GroupedList.Row
            label="Remote better"
            value={syncStatus.outbox.skippedRemoteBetter.toLocaleString()}
          />
        {/if}
      {/if}
    </GroupedList.Section>
  {/if}

  <!-- YouTube cookies for yt-dlp: an instance-wide credential, so admin-only (not even read by the demo). -->
  {#if admin}
    <YouTubeCookiesCard />
  {/if}

  <!-- Download staging (admin-only housekeeping) -->
  {#if admin && settingsState.settings?.downloads.enabled}
    {#snippet stagingFooter()}
      <div class="flex flex-col gap-2">
        {#if stagedToggleError}
          <StatusLine tone="error">{stagedToggleError}</StatusLine>
        {/if}
        {#if stagedStartError}
          <StatusLine tone="error">{stagedStartError}</StatusLine>
        {/if}
        <p>
          Every download is indexed from the staging folder and copied into your library, so it is
          stored twice. Releasing deletes the staged copy once the library copy has been verified
          (present, readable, matching duration and size) — the library copy is then the only one. A
          release runs in the background; its progress is here when you come back.
        </p>
      </div>
    {/snippet}

    <GroupedList.Section headingLevel={2} header="Download staging" footer={stagingFooter}>
      <SwitchRow
        label="Release staged copies automatically"
        sublabel="An hourly sweep releases downloads built more than {stagedPreview?.graceMinutes ??
          15} minutes ago. Off by default."
        checked={settingsState.settings.downloads.releaseStagedSources}
        disabled={stagedToggleBusy}
        busy={stagedToggleBusy}
        onCheckedChange={(v) => void onToggleReleaseStagedSources(v)}
      />
      {#if stagedPreviewFailed}
        <LoadErrorState
          variant="row"
          grouped={false}
          title="Couldn’t load staged copies waiting"
          retryLabel="Try again"
          retrying={stagedPreviewLoading}
          onRetry={refreshStagedPreview}
        />
      {:else}
        <GroupedList.Row label="Staged copies waiting">
          <span class="text-subheadline text-muted-foreground md:text-xs">
            {#if !stagedPreview}
              Loading…
            {:else if stagedPreview.unavailableReason}
              Not available on this deployment ({stagedPreview.unavailableReason}).
            {:else}
              <span class="tabular-nums">{stagedPreview.eligible.toLocaleString()}</span> files ·
              {formatBytes(stagedPreview.eligibleBytes)} reclaimable ·
              <span class="tabular-nums">{stagedPreview.released.toLocaleString()}</span> already
              released ({formatBytes(stagedPreview.releasedBytes)})
            {/if}
          </span>
        </GroupedList.Row>
      {/if}
      <!-- Red: it deletes the staged copies for good, leaving the library copy the only one. -->
      <ActionRow
        label="Release now…"
        onclick={() => (releaseDialogOpen = true)}
        destructive
        disabled={releaseDisabled}
        busy={stagedRunning}
      />
      {#if stagedStatusFailed}
        <LoadErrorState
          variant="row"
          grouped={false}
          title="Couldn’t load release status"
          retryLabel="Try again"
          retrying={stagedStatusRetrying}
          onRetry={retryStagedStatus}
        />
      {:else if stagedSnapshot && stagedSnapshot.status !== 'idle'}
        <StagedSourceReleaseBanner snapshot={stagedSnapshot} />
      {/if}
    </GroupedList.Section>

    <AlertDialog.Root bind:open={releaseDialogOpen}>
      <AlertDialog.Content>
        <AlertDialog.Header>
          <AlertDialog.Title>Release staged copies now?</AlertDialog.Title>
          <AlertDialog.Description>
            {stagedPreview?.eligible.toLocaleString() ?? 0} staged files are deleted once each library
            copy checks out. This cannot be undone.
          </AlertDialog.Description>
        </AlertDialog.Header>
        <AlertDialog.Footer>
          <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
          <AlertDialog.Action
            variant="destructive"
            onclick={() => {
              releaseDialogOpen = false;
              void handleReleaseStagedSources();
            }}
          >
            Release
          </AlertDialog.Action>
        </AlertDialog.Footer>
      </AlertDialog.Content>
    </AlertDialog.Root>
  {/if}
{/if}
