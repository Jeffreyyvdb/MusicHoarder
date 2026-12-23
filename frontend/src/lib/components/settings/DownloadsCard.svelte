<script lang="ts">
  import DownloadQualityRows from './DownloadQualityRows.svelte';
  import SwitchRow from './SwitchRow.svelte';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { offlineSync } from '#lib/stores/offline-sync.svelte.ts';
  import { Folder, Heart } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import PlaylistCover from '#lib/components/v2/PlaylistCover.svelte';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import {
    buildDownloadCollectionRows,
    type DownloadCollectionRow
  } from '#lib/components/settings/downloads-list.ts';
  import { recoverDownloadAuth } from '#lib/download-auth-recovery.ts';
  import { dominantLibraryFailure, formatSongCount } from '#lib/download-status.ts';
  import { formatBytesShort } from '#lib/formatters.ts';
  import { formatStreamQuality } from '#lib/playback-quality.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';

  // What is kept on this phone, sorted largest first, with selective and remove-all actions.
  // Only in the iPhone app.
  const library = $derived(downloadsStore.library);
  const songs = $derived([...library.songs.values()]);
  const ready = $derived(songs.filter((song) => song.state === 'ready').length);
  const waiting = $derived(songs.filter((song) => song.state === 'waiting').length);
  const failed = $derived(songs.filter((song) => song.state === 'failed').length);
  const authFailed = $derived(
    songs.filter((song) => song.state === 'failed' && song.failure === 'auth').length
  );
  const nonAuthFailed = $derived(failed - authFailed);
  const dominant = $derived(dominantLibraryFailure(library));

  const summaryLabel = $derived(
    ready > 0 ? `${formatSongCount(ready)} on this iPhone` : formatSongCount(ready)
  );
  const detail = $derived(
    [
      waiting > 0 &&
        `${formatSongCount(waiting)} ${library.waitsForWifi ? 'waiting for Wi-Fi' : 'on the way'}`,
      failed > 0 &&
        (dominant
          ? `${formatSongCount(failed)} could not be downloaded · ${dominant.shortReason}`
          : `${formatSongCount(failed)} could not be downloaded`)
    ]
      .filter(Boolean)
      .join(' · ')
  );
  const summarySublabel = $derived(detail || (ready > 0 ? 'All downloads ready' : undefined));

  const collections = $derived(
    buildDownloadCollectionRows({
      library,
      albums: songsStore.albums,
      playlists: playlistsStore.playlists,
      songsById: songsStore.songsById,
      estimateSongBytes: (song) => downloadsStore.sizeOf([song])
    })
  );

  let qualityOpen = $state(false);
  let removeAllOpen = $state(false);
  let pendingRemove = $state<DownloadCollectionRow | null>(null);
  let removeOneOpen = $state(false);

  function askRemoveCollection(row: DownloadCollectionRow) {
    pendingRemove = row;
    removeOneOpen = true;
  }

  let retrying = $state(false);
  let recoveringAuth = $state(false);

  async function signInAgain() {
    if (recoveringAuth) return;
    recoveringAuth = true;
    try {
      await recoverDownloadAuth();
    } finally {
      recoveringAuth = false;
    }
  }

  async function retryFailed() {
    if (retrying) return;
    retrying = true;
    try {
      await downloadsStore.retryFailed(songsStore.songsById);
      const waitsForWifi = downloadsStore.library.waitsForWifi;
      toast(waitsForWifi ? 'Queued failed downloads' : 'Retrying failed downloads', {
        description: waitsForWifi
          ? 'Waiting for Wi-Fi to download.'
          : 'Downloads run over Wi-Fi only.'
      });
    } catch {
      toast.error('Couldn’t retry your downloads');
    } finally {
      retrying = false;
    }
  }

  async function removeCollection() {
    const target = pendingRemove;
    if (!target) return;
    try {
      await downloadsStore.remove(target.id);
    } catch {
      toast.error('Couldn’t remove this download');
    }
  }

  async function removeAll() {
    try {
      await downloadsStore.removeAll();
    } catch {
      toast.error('Couldn’t remove your downloads');
    }
  }
</script>

{#if downloadsStore.available}
  <GroupedList.Section
    headingLevel={2}
    header="Downloads"
    footer="Music on this iPhone plays without a connection. Removing a download keeps it in your library."
  >
    {#if offlineStore.supported}
      <SwitchRow
        label="Offline mode"
        sublabel={offlineSync.syncError
          ? 'Couldn’t save your library. Check the available space on this iPhone.'
          : 'Browse your saved library and play only downloaded songs.'}
        checked={offlineStore.active}
        busy={offlineSync.switching}
        onCheckedChange={(enabled) => void offlineSync.switchMode(enabled)}
      />
      <SwitchRow
        label="Download lyrics"
        sublabel="Save available lyrics with your music over Wi-Fi."
        checked={offlineStore.preferences.lyrics}
        disabled={offlineStore.active}
        onCheckedChange={(value) => offlineSync.setPreference('lyrics', value)}
      />
      <SwitchRow
        label="Download music videos"
        sublabel="Save available videos over Wi-Fi. Videos can use a lot of space."
        checked={offlineStore.preferences.videos}
        disabled={offlineStore.active}
        onCheckedChange={(value) => offlineSync.setPreference('videos', value)}
      />
    {/if}
    {#if downloadsStore.picksQuality}
      <GroupedList.Row
        label="Download quality"
        sublabel="For new downloads"
        value={formatStreamQuality(downloadsStore.quality)}
        chevron
        disclosure={{ open: qualityOpen, controls: 'download-quality-options' }}
        onclick={() => (qualityOpen = !qualityOpen)}
      />
      {#if qualityOpen}
        <div id="download-quality-options">
          <DownloadQualityRows
            quality={downloadsStore.quality}
            onPick={(quality) => downloadsStore.setQuality(quality)}
            class="pl-8"
          />
        </div>
      {/if}
    {/if}
    <GroupedList.Row label={summaryLabel} sublabel={summarySublabel}>
      {#snippet trailing()}
        <span class="text-muted-foreground tabular-nums">{formatBytesShort(library.bytes)}</span>
      {/snippet}
    </GroupedList.Row>
    {#if authFailed > 0}
      <GroupedList.Row
        onclick={() => void signInAgain()}
        label="Sign in again"
        busy={recoveringAuth}
      />
    {/if}
    {#if nonAuthFailed > 0 && downloadsStore.canRetryFailed}
      <GroupedList.Row
        onclick={() => void retryFailed()}
        label="Retry failed downloads"
        busy={retrying}
      />
    {/if}

    {#each collections as row (row.id)}
      <div
        data-slot="grouped-list-row"
        data-mh-download-row={row.id}
        class="hover:bg-accent after:bg-separator relative flex min-h-14 items-center justify-between gap-3 px-4 py-2.5 transition-colors duration-100 after:absolute after:right-0 after:bottom-0 after:left-4 after:h-(--hairline) last:after:hidden"
      >
        <a
          href={row.href}
          class="focus-visible:ring-ring flex min-w-0 flex-1 items-center gap-3 rounded-lg focus-visible:ring-2 focus-visible:outline-hidden"
        >
          {#if row.kind === 'songs'}
            <span
              aria-hidden="true"
              class="bg-primary/15 text-primary grid size-11 shrink-0 place-items-center rounded-lg"
            >
              <Folder class="size-5" />
            </span>
          {:else if row.kind === 'favourites'}
            <span
              aria-hidden="true"
              class="grid size-11 shrink-0 place-items-center rounded-lg bg-linear-to-br from-emerald-400 via-[#2fbd55] to-emerald-900 text-white"
            >
              <Heart class="size-5" fill="currentColor" />
            </span>
          {:else if row.kind === 'playlist' && row.playlist}
            <PlaylistCover
              playlist={row.playlist}
              size={44}
              corner={8}
              dprCap={2}
              class="shrink-0"
            />
          {:else}
            <Cover
              artist={row.coverArtist}
              title={row.coverTitle}
              coverUrl={row.coverUrl}
              size={44}
              corner={8}
              dprCap={2}
              class="shrink-0"
            />
          {/if}
          <span class="flex min-w-0 flex-1 flex-col">
            <span class="text-body text-foreground truncate font-medium md:text-sm">
              {row.title}
            </span>
            <span class="text-subheadline text-muted-foreground truncate md:text-xs">
              {row.subtitle}
            </span>
          </span>
        </a>
        <div class="flex shrink-0 items-center gap-2">
          <span class="text-subheadline text-muted-foreground tabular-nums md:text-xs">
            {formatBytesShort(row.bytes)}
          </span>
          <button
            type="button"
            onclick={() => askRemoveCollection(row)}
            aria-label={`Remove ${row.title} from downloads`}
            class="text-destructive-text text-subheadline hover:bg-secondary focus-visible:ring-ring relative rounded-lg px-2 py-1 font-medium transition-colors after:absolute after:-inset-x-1 after:-inset-y-1.5 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97] md:text-xs"
          >
            Remove
          </button>
        </div>
      </div>
    {/each}

    {#if library.songs.size > 0}
      <GroupedList.Row
        onclick={() => (removeAllOpen = true)}
        label="Remove all downloads…"
        destructive
      />
    {/if}
  </GroupedList.Section>

  <AlertDialog.Root bind:open={removeOneOpen}>
    <AlertDialog.Content>
      {#if pendingRemove}
        <AlertDialog.Header>
          <AlertDialog.Title>Remove “{pendingRemove.title}”?</AlertDialog.Title>
          <AlertDialog.Description>
            {formatSongCount(pendingRemove.songCount)} ({formatBytesShort(pendingRemove.bytes)})
            will need a connection to play unless kept in another download. Your library keeps them.
          </AlertDialog.Description>
        </AlertDialog.Header>
        <AlertDialog.Footer>
          <AlertDialog.Cancel>Keep</AlertDialog.Cancel>
          <AlertDialog.Action variant="destructive" onclick={() => void removeCollection()}>
            Remove
          </AlertDialog.Action>
        </AlertDialog.Footer>
      {/if}
    </AlertDialog.Content>
  </AlertDialog.Root>

  <AlertDialog.Root bind:open={removeAllOpen}>
    <AlertDialog.Content>
      <AlertDialog.Header>
        <AlertDialog.Title>Remove all downloads?</AlertDialog.Title>
        <AlertDialog.Description>
          {formatSongCount(library.songs.size)} will need a connection to play. Your library keeps them.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
        <AlertDialog.Action variant="destructive" onclick={() => void removeAll()}>
          Remove all
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>
{/if}
