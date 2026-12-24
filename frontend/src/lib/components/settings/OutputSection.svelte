<script lang="ts">
  import { untrack } from 'svelte';
  import { poll } from '#lib/poll.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Label } from '#lib/components/ui/label/index.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import PurgeStatusBanner, {
    purgeAnnouncement
  } from '#lib/components/settings/PurgeStatusBanner.svelte';
  import MusicVideoAuditCard from '#lib/components/settings/MusicVideoAuditCard.svelte';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import SettingsFailedBanner from '#lib/components/settings/SettingsFailedBanner.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import type { SettingsState } from '#lib/components/settings/settings-state.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import {
    fetchPurgeStatus,
    purgeAll,
    purgePostFingerprint,
    updateSettings,
    type PurgeMode,
    type PurgeSnapshot
  } from '#lib/api-client.ts';
  import { Loader2 } from '@lucide/svelte';
  import { offersMusicSources } from '#lib/native/ios-limits.ts';

  type Props = {
    admin: boolean;
    demo: boolean;
    settingsState: SettingsState;
  };

  const { admin, demo, settingsState }: Props = $props();

  let isLoading = $state(untrack(() => admin && !settingsState.output.loaded));

  // Purge state
  let purgeSnapshot = $state<PurgeSnapshot | null>(
    untrack(() => settingsState.output.purgeSnapshot)
  );
  let purgeStartError = $state<string | null>(null);
  // The start request is out: both rows stay unavailable until it answers, so a second tap
  // cannot send a second purge.
  let purgeStarting = $state(false);
  const purgeRunning = $derived(purgeSnapshot?.status === 'running');
  let resetDialogOpen = $state(false);

  // "Purge all data" is the most destructive action in the app — it requires an explicit typed
  // acknowledgment (not just a click-through Cancel/Confirm) before the dialog's action enables.
  let purgeAllDialogOpen = $state(false);
  let purgeAllConfirmText = $state('');
  const PURGE_ALL_CONFIRM_WORD = 'DELETE';
  const purgeAllConfirmed = $derived(
    purgeAllConfirmText.trim().toUpperCase() === PURGE_ALL_CONFIRM_WORD
  );
  function onPurgeAllDialogOpenChange(open: boolean) {
    purgeAllDialogOpen = open;
    if (!open) purgeAllConfirmText = '';
  }

  $effect(() => {
    if (!admin) {
      isLoading = false;
      return;
    }
    if (settingsState.output.loaded) {
      isLoading = false;
      return;
    }
    let cancelled = false;
    void (async () => {
      isLoading = true;
      try {
        const [, purge] = await Promise.all([
          untrack(() => settingsState.ensureSettings(admin)),
          fetchPurgeStatus().catch(() => null)
        ]);
        if (cancelled) return;
        if (purge) {
          purgeSnapshot = purge;
          settingsState.output.purgeSnapshot = purge;
        }
        settingsState.output.loaded = true;
      } finally {
        if (!cancelled) isLoading = false;
      }
    })();
    return () => {
      cancelled = true;
    };
  });

  // Poll purge status while running
  $effect(() => {
    if (purgeSnapshot?.status !== 'running') return;
    let cancelled = false;
    const tick = async () => {
      try {
        const snap = await fetchPurgeStatus();
        if (!cancelled) {
          purgeSnapshot = snap;
          settingsState.output.purgeSnapshot = snap;
        }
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

  // Only changes seen on this visit are spoken — a purge that finished last week, loaded with the
  // page, is not news. Routed through the root LiveAnnouncer so section switches never recreate it.
  $effect(() => {
    const snapshot = purgeSnapshot;
    if (isLoading) return;
    const status = snapshot?.status ?? 'idle';
    if (
      settingsState.output.purgeSeen !== null &&
      status !== settingsState.output.purgeSeen &&
      snapshot
    ) {
      const msg = purgeAnnouncement(snapshot);
      if (msg) {
        liveAnnouncer.announce(msg, { politeness: 'polite', channel: 'settings-status' });
      }
    }
    settingsState.output.purgeSeen = status;
  });

  async function handlePurge(mode: PurgeMode) {
    if (purgeStarting) return;
    purgeStartError = null;
    purgeStarting = true;
    const response = await (mode === 'post-fingerprint' ? purgePostFingerprint() : purgeAll())
      .catch(() => ({ ok: false as const, message: 'Couldn’t reach the server. Try again.' }))
      .finally(() => (purgeStarting = false));
    if (!response.ok) {
      purgeStartError = response.message;
      return;
    }
    const runningSnapshot: PurgeSnapshot = {
      status: 'running',
      mode,
      jobId: response.jobId,
      startedAt: new Date().toISOString(),
      completedAt: null,
      songsTotal: 0,
      songsProcessed: 0,
      filesTotal: 0,
      filesDeleted: 0,
      filesFailed: 0,
      spotifyMatchesCleared: 0,
      error: null
    };
    purgeSnapshot = runningSnapshot;
    settingsState.output.purgeSnapshot = runningSnapshot;
  }

  let videoAutoSaving = $state(0);
  let videoAutoError = $state<string | null>(null);

  async function toggleAutoDownloadVideos(value: boolean) {
    if (!settingsState.settings) return;
    videoAutoError = null;
    videoAutoSaving += 1;
    const err = await settingsState.commitSetting('autoDownloadMusicVideos', {
      read: () => settingsState.settings?.downloads.autoDownloadMusicVideos ?? false,
      write: (v) => {
        if (settingsState.settings) {
          settingsState.settings = {
            ...settingsState.settings,
            downloads: { ...settingsState.settings.downloads, autoDownloadMusicVideos: v }
          };
        }
      },
      next: value,
      save: async () => {
        await settingsState.inOrder(() =>
          updateSettings({ downloads: { autoDownloadMusicVideos: value } })
        );
      }
    });
    if (err) {
      videoAutoError =
        err instanceof Error ? err.message : 'Failed to save the music video setting.';
    }
    videoAutoSaving -= 1;
  }

  function pathText(value: string | null | undefined): string {
    if (value) return value;
    if (demo) return 'Hidden in the demo';
    if (settingsState.settingsFailed) return 'Unavailable';
    return settingsState.settingsLoading || isLoading ? 'Loading…' : 'Not set';
  }
</script>

{#if isLoading}
  <div class="flex items-center justify-center py-16" role="status" aria-label="Loading">
    <Loader2 class="text-muted-foreground size-6 animate-spin" aria-hidden="true" />
  </div>
{:else}
  <SettingsFailedBanner
    failed={settingsState.settingsFailed}
    retrying={settingsState.settingsLoading}
    onRetry={() => void settingsState.retrySettings(admin)}
  />

  {#snippet outputFooter()}
    <p>
      Where your organized music library is saved after tracks are matched and tagged, arranged by
      artist, album, and track number.
    </p>
    <p class="mt-1">
      This folder is managed by the server administrator and requires a server restart to change.
      Custom folder and filename layouts are coming.
    </p>
  {/snippet}

  <GroupedList.Section footer={outputFooter}>
    <GroupedList.Row label="Destination">
      <span
        class="text-subheadline text-muted-foreground font-mono break-all select-text md:text-xs"
      >
        {pathText(settingsState.settings?.paths.destinationDirectory)}
      </span>
    </GroupedList.Row>
  </GroupedList.Section>

  <!-- An API too old to report the setting would ignore the switch, so it is not offered there. -->
  {#if admin && offersMusicSources() && settingsState.settings?.downloads.autoDownloadMusicVideos !== undefined}
    {#snippet musicVideosFooter()}
      <div class="flex flex-col gap-2">
        {#if videoAutoError}
          <StatusLine tone="error">{videoAutoError}</StatusLine>
        {/if}
        <p>
          A song's music video plays behind Now Playing. MusicHoarder looks for one for every song;
          with this on, it also downloads it, but only when it is confident: the picture really
          moves (no album cover, lyric card, slideshow or visualizer), the upload names the song's
          own artist and title, and it is about as long as the song. A clip is around 60 MB.
          Anything less certain waits for you under Choose video, and Manage → History says which
          videos were picked automatically.
        </p>
      </div>
    {/snippet}

    <GroupedList.Section header="Music videos" footer={musicVideosFooter}>
      <SwitchRow
        label="Download music videos automatically"
        sublabel="Real moving videos by the song's own artist, about 60 MB each. Off by default."
        checked={settingsState.settings.downloads.autoDownloadMusicVideos ?? false}
        busy={videoAutoSaving > 0}
        onCheckedChange={(v) => void toggleAutoDownloadVideos(v)}
      />
    </GroupedList.Section>
  {/if}

  {#if offersMusicSources()}
    <MusicVideoAuditCard {admin} />
  {/if}

  <!-- Danger zone (real purge actions). Here rather than under Account: both delete what the
       pipeline built — enrichment state and the destination copies — not anything personal. -->
  {#if admin}
    {#snippet dangerFooter()}
      <div class="flex flex-col gap-2">
        {#if purgeStartError}
          <StatusLine tone="error">{purgeStartError}</StatusLine>
        {/if}
        <p>
          <span class="text-foreground">Reset enrichment data</span> keeps your scanned files and
          fingerprints, and clears enrichment results, provider attempts, lyrics, duplicate
          detection and library-build status for every song.
          <span class="text-foreground">Purge all data</span> removes every song, provider attempt and
          cached Spotify match, so the next run re-scans and re-fingerprints from source. Both delete
          the files copied to the destination folder; source files are never touched — but a download
          whose staged copy was released has no other copy. Make sure no job is running.
        </p>
      </div>
    {/snippet}

    <GroupedList.Section headingLevel={2} header="Danger zone" footer={dangerFooter}>
      <ActionRow
        label="Reset enrichment data…"
        onclick={() => (resetDialogOpen = true)}
        destructive
        disabled={purgeRunning || purgeStarting}
        busy={purgeRunning && purgeSnapshot?.mode === 'post-fingerprint'}
      />
      <ActionRow
        label="Purge all data…"
        onclick={() => (purgeAllDialogOpen = true)}
        destructive
        disabled={purgeRunning || purgeStarting}
        busy={purgeRunning && purgeSnapshot?.mode === 'all'}
      />
      {#if purgeSnapshot && purgeSnapshot.status !== 'idle'}
        <PurgeStatusBanner snapshot={purgeSnapshot} />
      {/if}
    </GroupedList.Section>

    <!-- Alert bodies stay one or two sentences (the full consequences are in the footer above),
         so they never scroll at larger text sizes. -->
    <AlertDialog.Root bind:open={resetDialogOpen}>
      <AlertDialog.Content>
        <AlertDialog.Header>
          <AlertDialog.Title>Reset enrichment data?</AlertDialog.Title>
          <AlertDialog.Description>
            Every song is re-enriched from its fingerprint, and the destination copies are deleted.
            This cannot be undone.
          </AlertDialog.Description>
        </AlertDialog.Header>
        <AlertDialog.Footer>
          <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
          <AlertDialog.Action
            variant="destructive"
            onclick={() => {
              resetDialogOpen = false;
              void handlePurge('post-fingerprint');
            }}
          >
            Reset
          </AlertDialog.Action>
        </AlertDialog.Footer>
      </AlertDialog.Content>
    </AlertDialog.Root>

    <AlertDialog.Root bind:open={purgeAllDialogOpen} onOpenChange={onPurgeAllDialogOpenChange}>
      <AlertDialog.Content>
        <AlertDialog.Header>
          <AlertDialog.Title>Purge all data?</AlertDialog.Title>
          <AlertDialog.Description>
            Every song record and the destination copies are deleted, and any grading history with
            them. This cannot be undone.
          </AlertDialog.Description>
        </AlertDialog.Header>
        <div class="flex flex-col gap-1.5">
          <!-- One span: Label is a flex box, and loose words around a <b> become flex items with the
               gap on both sides ("Type  DELETE  to confirm"). -->
          <Label
            for="purge-all-confirm"
            class="text-footnote text-muted-foreground font-normal md:text-xs"
          >
            <span>
              Type <b class="text-foreground font-semibold">{PURGE_ALL_CONFIRM_WORD}</b> to confirm
            </span>
          </Label>
          <Input
            id="purge-all-confirm"
            autocomplete="off"
            autocapitalize="characters"
            autocorrect="off"
            spellcheck={false}
            bind:value={purgeAllConfirmText}
            placeholder={PURGE_ALL_CONFIRM_WORD}
          />
        </div>
        <AlertDialog.Footer>
          <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
          <!-- Closing also clears the typed word, so the next purge asks for it again. -->
          <AlertDialog.Action
            variant="destructive"
            disabled={!purgeAllConfirmed}
            onclick={() => {
              onPurgeAllDialogOpenChange(false);
              void handlePurge('all');
            }}
          >
            Purge all data
          </AlertDialog.Action>
        </AlertDialog.Footer>
      </AlertDialog.Content>
    </AlertDialog.Root>
  {/if}
{/if}
