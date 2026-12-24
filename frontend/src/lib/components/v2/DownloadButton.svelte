<script lang="ts">
  import {
    ArrowDownToLine,
    CircleAlert,
    RotateCw,
    TriangleAlert,
    Wifi,
    WifiOff
  } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { LinearProgress } from '#lib/components/ui/progress/index.ts';
  import type { ApiSong } from '#lib/api-client.ts';
  import { recoverDownloadAuth } from '#lib/download-auth-recovery.ts';
  import {
    DOWNLOAD_RING_CIRCUMFERENCE,
    DOWNLOAD_RING_RADIUS,
    downloadRingMetrics,
    formatSongCount,
    needsSizeCheck,
    planDownload,
    readyBytesOf,
    type DownloadPlan,
    summarizeCollectionFailures
  } from '#lib/download-status.ts';
  import { formatBytesShort } from '#lib/formatters.ts';
  import type { DownloadCollection } from '#lib/native/downloads.ts';
  import {
    clearUnavailableSongs,
    collectionRemovalCopy,
    filterRetryableSongs,
    formatClearUnavailableLabel,
    shouldConfirmCollectionRemoval
  } from './download-recovery.ts';
  import DownloadMark from './DownloadMark.svelte';
  import DownloadSizeSheet from './DownloadSizeSheet.svelte';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';

  // Keeps an album, a playlist or the favourites on the phone. One button for the whole life of a
  // download: ask, watch, inspect status/failures, retry or bring up to date, remove. Draws
  // nothing where there is no device to keep music on (a browser, Android).
  type Props = { collection: DownloadCollection; songs: readonly ApiSong[] };
  const { collection, songs }: Props = $props();

  const status = $derived(downloadsStore.statusOf(collection.id, songs));
  const waitsForWifi = $derived(status.kind === 'working' && downloadsStore.library.waitsForWifi);
  const failureSummary = $derived(
    status.kind === 'partial'
      ? summarizeCollectionFailures(collection.id, songs, downloadsStore.library)
      : null
  );
  const hasFailures = $derived((failureSummary?.failedCount ?? 0) > 0);
  const topSeverity = $derived(failureSummary?.groups[0]?.severity ?? 'error');
  const ring = $derived(
    status.kind === 'working' || status.kind === 'partial'
      ? downloadRingMetrics(status.ready, status.total)
      : null
  );
  const readyCount = $derived(
    status.kind === 'ready'
      ? songs.length
      : status.kind === 'working' || status.kind === 'partial'
        ? status.ready
        : 0
  );
  const readyBytes = $derived(readyBytesOf(songs, downloadsStore.library));
  const removalCopy = $derived(
    collectionRemovalCopy({
      title: collection.title,
      statusKind: status.kind,
      readyCount,
      readyBytes
    })
  );

  const downloadState = $derived.by(() => {
    if (status.kind === 'ready') return 'ready';
    if (status.kind === 'working') return waitsForWifi ? 'waiting-wifi' : 'downloading';
    if (status.kind === 'partial') return hasFailures ? 'partial-error' : 'partial-update';
    return 'none';
  });

  const label = $derived.by(() => {
    switch (status.kind) {
      case 'none':
        return `Download ${collection.title}`;
      case 'working':
        return `${waitsForWifi ? 'Waiting for Wi-Fi' : 'Downloading'}, ${status.ready} of ${status.total} songs`;
      case 'partial': {
        if (hasFailures) {
          const reason = failureSummary?.groups[0]?.title ?? 'Download issue';
          return `${reason}, ${status.ready} of ${status.total} songs downloaded`;
        }
        const missing = status.total - status.ready;
        return missing === 1
          ? 'Download the missing song'
          : `Download the missing ${missing} songs`;
      }
      case 'ready':
        return `${collection.title} is downloaded`;
    }
  });

  const sheetDescription = $derived.by(() => {
    if (status.kind !== 'working' && status.kind !== 'partial') return undefined;
    const progressText = `${status.ready} of ${formatSongCount(status.total)} downloaded`;
    return readyBytes > 0 ? `${progressText} · ${formatBytesShort(readyBytes)}` : progressText;
  });

  let statusOpen = $state(false);
  let removeOpen = $state(false);
  let keeping = $state(false);
  let recoveringAuth = $state(false);

  $effect(() => {
    if (statusOpen && (status.kind === 'none' || status.kind === 'ready')) {
      statusOpen = false;
    }
    if (removeOpen && status.kind === 'none') {
      removeOpen = false;
    }
  });

  async function run(action: Promise<void>) {
    try {
      await action;
    } catch {
      toast.error('Couldn’t change your downloads');
    }
  }

  /** The list as it was when the user asked for it: what the sheet shows is what is downloaded. */
  type Asked = {
    collection: DownloadCollection;
    songs: readonly ApiSong[];
    retrying: boolean;
    goneSongIds: readonly number[];
  };
  let sizeCheck = $state.raw<{ asked: Asked; plan: DownloadPlan; freeBytes: number | null }>();
  let sizeOpen = $state(false);
  let checkingSize = false;

  /** Downloads what is missing, after showing its size when that is a lot. */
  async function startDownload(
    retrying: boolean,
    options?: {
      songs?: readonly ApiSong[];
      goneSongIds?: readonly number[];
      forceSizeCheck?: boolean;
    }
  ) {
    if (checkingSize) return;
    checkingSize = true;
    const asked: Asked = {
      collection,
      songs: [...(options?.songs ?? songs)],
      retrying,
      goneSongIds: options?.goneSongIds ?? []
    };
    // First: right after launch this is also what makes the picked quality count.
    const freeBytes = await downloadsStore.freeBytes().finally(() => (checkingSize = false));
    const plan = planDownload(asked.songs, downloadsStore.library, downloadsStore.sizeOf);
    if (options?.forceSizeCheck || needsSizeCheck(plan.bytes, freeBytes)) {
      sizeCheck = { asked, plan, freeBytes };
      sizeOpen = true;
      return;
    }
    await keepCollection(asked, plan.bytes);
  }

  async function keepCollection(
    { collection, songs, retrying, goneSongIds }: Asked,
    bytes: number
  ) {
    if (keeping) return;
    keeping = true;
    try {
      await clearUnavailableSongs(goneSongIds, downloadsStore.removeSong);
      await downloadsStore.keep(collection, songs);
      const waitingForWifi = downloadsStore.library.waitsForWifi;
      if (retrying) {
        toast(waitingForWifi ? `Queued ${collection.title}` : `Retrying ${collection.title}`, {
          description: waitingForWifi
            ? 'Waiting for Wi-Fi to download.'
            : 'Downloads run over Wi-Fi only.'
        });
      } else {
        toast(waitingForWifi ? `Queued ${collection.title}` : `Downloading ${collection.title}`, {
          description: waitingForWifi
            ? 'Waiting for Wi-Fi to download.'
            : `${formatBytesShort(bytes)}, over Wi-Fi only.`
        });
      }
    } catch {
      toast.error('Couldn’t change your downloads');
    } finally {
      keeping = false;
    }
  }

  function press() {
    if (status.kind === 'ready') {
      removeOpen = true;
      return;
    }
    if (status.kind === 'working' || status.kind === 'partial') {
      statusOpen = true;
      return;
    }
    void startDownload(false);
  }

  function retryCollection() {
    const retrying = (failureSummary?.retryableCount ?? 0) > 0;
    const goneSongIds = [...(failureSummary?.goneSongIds ?? [])];
    const retrySongs = filterRetryableSongs(songs, goneSongIds);
    const forceSizeCheck = retrying && (failureSummary?.hasSpaceFailure ?? false);
    statusOpen = false;
    void startDownload(retrying, { songs: retrySongs, goneSongIds, forceSizeCheck });
  }

  function clearUnavailable() {
    const goneSongIds = [...(failureSummary?.goneSongIds ?? [])];
    statusOpen = false;
    if (goneSongIds.length === 0) return;
    void run(clearUnavailableSongs(goneSongIds, downloadsStore.removeSong));
  }

  function removeCollection() {
    statusOpen = false;
    if (shouldConfirmCollectionRemoval(status)) {
      removeOpen = true;
      return;
    }
    void run(downloadsStore.remove(collection.id));
  }

  async function signInAgain() {
    if (recoveringAuth) return;
    recoveringAuth = true;
    statusOpen = false;
    try {
      await recoverDownloadAuth();
    } finally {
      recoveringAuth = false;
    }
  }
</script>

{#if downloadsStore.available && !offlineStore.active && songs.length > 0}
  <Button
    variant="gray"
    size="icon-lg"
    class="relative size-11 shrink-0 rounded-full"
    data-download-state={downloadState}
    aria-label={label}
    title={label}
    onclick={press}
  >
    {#if status.kind === 'ready'}
      <DownloadMark state="ready" class="size-6" />
    {:else if status.kind === 'working' && waitsForWifi}
      <WifiOff class="text-muted-foreground size-5" />
    {:else if ring && (status.kind === 'working' || hasFailures)}
      <svg class="size-11 -rotate-90" viewBox="0 0 44 44" aria-hidden="true">
        <circle
          class="text-separator"
          cx="22"
          cy="22"
          r={DOWNLOAD_RING_RADIUS}
          fill="none"
          stroke="currentColor"
          stroke-width="2.5"
        />
        <circle
          class="text-primary transition-[stroke-dashoffset] duration-300"
          cx="22"
          cy="22"
          r={DOWNLOAD_RING_RADIUS}
          fill="none"
          stroke="currentColor"
          stroke-width="2.5"
          stroke-linecap="round"
          stroke-dasharray={DOWNLOAD_RING_CIRCUMFERENCE}
          stroke-dashoffset={ring.dashOffset}
        />
      </svg>
      <ArrowDownToLine class="absolute size-[18px]" />
      {#if hasFailures}
        <span
          aria-hidden="true"
          class={topSeverity === 'warning'
            ? 'bg-warning absolute -top-0.5 -right-0.5 flex size-4 items-center justify-center rounded-full text-black shadow-xs'
            : 'bg-destructive text-destructive-foreground absolute -top-0.5 -right-0.5 flex size-4 items-center justify-center rounded-full shadow-xs'}
        >
          <TriangleAlert class="size-2.5" />
        </span>
      {/if}
    {:else if status.kind === 'partial'}
      <RotateCw class="size-5" />
    {:else}
      <ArrowDownToLine class="size-5" />
    {/if}
  </Button>

  <BottomSheet.Root
    bind:open={statusOpen}
    title={collection.title}
    description={sheetDescription}
    showClose={false}
  >
    <div class="flex flex-col gap-4 px-4 pt-1 pb-2">
      <div class="bg-card rounded-xl p-4">
        {#if status.kind === 'working' && waitsForWifi}
          <div class="flex items-start gap-3">
            <div
              class="bg-warning/15 text-warning-text mt-0.5 flex size-8 shrink-0 items-center justify-center rounded-full"
            >
              <WifiOff class="size-[18px]" />
            </div>
            <div class="min-w-0">
              <h3 class="text-headline text-foreground">Waiting for Wi-Fi</h3>
              <p class="text-footnote text-muted-foreground mt-1 leading-relaxed">
                Your iPhone is on cellular data. This download will start automatically as soon as
                Wi-Fi is available.
              </p>
            </div>
          </div>
        {:else if status.kind === 'working' && ring}
          <div class="flex items-start gap-3">
            <div
              class="bg-primary/12 text-primary mt-0.5 flex size-8 shrink-0 items-center justify-center rounded-full"
            >
              <ArrowDownToLine class="size-[18px]" />
            </div>
            <div class="min-w-0 flex-1">
              <h3 class="text-headline text-foreground">Downloading</h3>
              <p class="text-footnote text-muted-foreground mt-1 leading-relaxed tabular-nums">
                {status.ready} of {formatSongCount(status.total)} downloaded. Downloads continue in the
                background.
              </p>
              <LinearProgress
                value={status.ready}
                max={status.total}
                label={`Download progress for ${collection.title}`}
                class="mt-3"
              />
            </div>
          </div>
        {:else if status.kind === 'partial' && failureSummary}
          <div class="flex flex-col gap-3">
            {#each failureSummary.groups as group (group.reason)}
              <div class="flex items-start gap-3">
                <div
                  class={group.severity === 'warning'
                    ? 'bg-warning/15 text-warning-text mt-0.5 flex size-8 shrink-0 items-center justify-center rounded-full'
                    : 'bg-destructive/12 text-destructive-text mt-0.5 flex size-8 shrink-0 items-center justify-center rounded-full'}
                >
                  {#if group.severity === 'warning'}
                    <TriangleAlert class="size-[18px]" />
                  {:else}
                    <CircleAlert class="size-[18px]" />
                  {/if}
                </div>
                <div class="min-w-0">
                  <h3 class="text-headline text-foreground">{group.title}</h3>
                  <p class="text-footnote text-muted-foreground mt-1 leading-relaxed">
                    {group.detail}
                  </p>
                </div>
              </div>
            {/each}

            {#if failureSummary.unfetchedCount > 0}
              <div class="flex items-start gap-3">
                <div
                  class="bg-primary/12 text-primary mt-0.5 flex size-8 shrink-0 items-center justify-center rounded-full"
                >
                  <RotateCw class="size-[18px]" />
                </div>
                <div class="min-w-0">
                  <h3 class="text-headline text-foreground">New songs available</h3>
                  <p class="text-footnote text-muted-foreground mt-1 leading-relaxed">
                    {formatSongCount(failureSummary.unfetchedCount)} added since you downloaded this.
                  </p>
                </div>
              </div>
            {/if}
          </div>
        {/if}

        <div
          class="border-separator text-footnote text-muted-foreground mt-3.5 flex items-center gap-2 border-t pt-3"
        >
          <Wifi class="size-4 shrink-0" />
          <span>Downloads run over Wi-Fi only</span>
        </div>
      </div>

      <div class="flex flex-col gap-2">
        {#if status.kind === 'working'}
          <Button
            variant="gray"
            size="pill"
            class="text-primary w-full"
            onclick={() => (statusOpen = false)}
          >
            {waitsForWifi ? 'Keep waiting' : 'Keep downloading'}
          </Button>
          <Button variant="destructive" size="pill" class="w-full" onclick={removeCollection}>
            Stop download
          </Button>
        {:else if status.kind === 'partial' && failureSummary}
          {#if failureSummary.hasAuthFailure}
            <Button
              variant="default"
              size="pill"
              class="w-full"
              disabled={recoveringAuth}
              onclick={() => void signInAgain()}
            >
              Sign in again
            </Button>
          {:else if failureSummary.retryableCount > 0}
            <Button variant="default" size="pill" class="w-full" onclick={retryCollection}>
              Retry {failureSummary.retryableCount} failed {failureSummary.retryableCount === 1
                ? 'song'
                : 'songs'}
            </Button>
          {:else if failureSummary.unfetchedCount > 0}
            <Button variant="default" size="pill" class="w-full" onclick={retryCollection}>
              Download {failureSummary.unfetchedCount} missing {failureSummary.unfetchedCount === 1
                ? 'song'
                : 'songs'}
            </Button>
          {:else if failureSummary.goneCount > 0}
            <Button variant="default" size="pill" class="w-full" onclick={clearUnavailable}>
              Clear unavailable songs
            </Button>
          {/if}
          {#if failureSummary.goneCount > 0 && (failureSummary.hasAuthFailure || failureSummary.retryableCount > 0 || failureSummary.unfetchedCount > 0)}
            <Button variant="gray" size="pill" class="w-full" onclick={clearUnavailable}>
              {formatClearUnavailableLabel(failureSummary.goneCount)}
            </Button>
          {/if}
          <Button variant="destructive" size="pill" class="w-full" onclick={removeCollection}>
            Remove download
          </Button>
          <Button
            variant="ghost"
            size="pill"
            class="text-muted-foreground w-full font-medium"
            onclick={() => (statusOpen = false)}
          >
            Done
          </Button>
        {/if}
      </div>
    </div>
  </BottomSheet.Root>

  {#if sizeCheck}
    {@const { asked, plan, freeBytes } = sizeCheck}
    <DownloadSizeSheet
      bind:open={sizeOpen}
      title={asked.collection.title}
      {plan}
      {freeBytes}
      onDownload={(bytes) => void keepCollection(asked, bytes)}
    />
  {/if}

  <AlertDialog.Root bind:open={removeOpen}>
    <AlertDialog.Content>
      <AlertDialog.Header>
        <AlertDialog.Title>{removalCopy.title}</AlertDialog.Title>
        <AlertDialog.Description>{removalCopy.description}</AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Keep</AlertDialog.Cancel>
        <AlertDialog.Action
          variant="destructive"
          onclick={() => void run(downloadsStore.remove(collection.id))}
        >
          {removalCopy.confirmLabel}
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>
{/if}
