<script lang="ts">
  import {
    ArrowDownToLine,
    CircleAlert,
    Folder,
    Heart,
    Settings,
    Trash2,
    TriangleAlert
  } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import {
    clearUnavailableSongs,
    executeLibraryRetry,
    formatClearUnavailableLabel,
    retryLibraryFailures
  } from './download-recovery.ts';
  import DownloadMark from './DownloadMark.svelte';
  import DownloadSizeSheet from './DownloadSizeSheet.svelte';
  import PageToolbarV2 from './PageToolbarV2.svelte';
  import PlaylistCover from './PlaylistCover.svelte';
  import { buildDownloadCollectionRows, type DownloadCollectionRow } from './downloads-list.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { sectionHref } from '#lib/components/settings/sections.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LinearProgress } from '#lib/components/ui/progress/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { recoverDownloadAuth } from '#lib/download-auth-recovery.ts';
  import {
    COLLECTION_DOWNLOAD_LABELS,
    collectionMarks,
    formatSongCount,
    summarizeDownloads,
    summarizeLibraryFailures,
    type DownloadFailureGroup,
    type DownloadPlan
  } from '#lib/download-status.ts';
  import { formatBytesShort } from '#lib/formatters.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';

  // The music on this phone: what is coming in, what went wrong with the one thing to do about it,
  // and what is here. How music is downloaded is Settings › Downloads.
  $effect(() => {
    songsStore.ensureLoaded();
    playlistsStore.revalidate();
  });

  const library = $derived(downloadsStore.library);
  const summary = $derived(summarizeDownloads(library));
  const failureSummary = $derived(summarizeLibraryFailures(library));
  const failures = $derived(failureSummary.groups);
  const marks = $derived(collectionMarks(library));
  const rows = $derived(
    buildDownloadCollectionRows({
      library,
      albums: songsStore.albums,
      playlists: playlistsStore.playlists,
      songsById: songsStore.songsById,
      estimateSongBytes: (song) => downloadsStore.sizeOf([song])
    })
  );
  const meta = $derived(
    summary.ready > 0
      ? `${formatSongCount(summary.ready)} · ${formatBytesShort(library.bytes)}`
      : undefined
  );

  let working = $state(false);
  async function run(action: () => Promise<unknown>, failed: string) {
    if (working) return;
    working = true;
    try {
      await action();
    } catch {
      toast.error(failed);
    } finally {
      working = false;
    }
  }

  let sizeCheck = $state.raw<{
    plan: DownloadPlan;
    freeBytes: number | null;
    goneSongIds: readonly number[];
  }>();
  let sizeOpen = $state(false);

  // Action priority: sign-in first, then a space-checked retry for retryable songs, or clear
  // unavailable songs when only `gone` failures remain.
  const canRetry = $derived(failureSummary.retryableCount > 0 && downloadsStore.canRetryFailed);
  const recovery = $derived.by(() => {
    if (failureSummary.hasAuthFailure) {
      return {
        label: 'Sign in again',
        error: 'Couldn’t sign in again',
        action: recoverDownloadAuth
      };
    }
    if (canRetry) {
      return {
        label: failureSummary.hasSpaceFailure
          ? `Check space & retry ${formatSongCount(failureSummary.retryableCount)}`
          : 'Try again',
        error: 'Couldn’t retry your downloads',
        action: () =>
          retryLibraryFailures({
            failureSummary,
            library,
            songsById: songsStore.songsById,
            freeBytes: () => downloadsStore.freeBytes(),
            sizeOf: downloadsStore.sizeOf,
            removeSong: downloadsStore.removeSong,
            retryFailed: (known) => downloadsStore.retryFailed(known),
            openSizeSheet: (check) => {
              sizeCheck = check;
              sizeOpen = true;
            }
          })
      };
    }
    if (failureSummary.goneCount > 0) {
      return {
        label: 'Clear unavailable songs',
        error: 'Couldn’t clear unavailable songs',
        action: () => clearUnavailableSongs(failureSummary.goneSongIds, downloadsStore.removeSong)
      };
    }
    return null;
  });
  const showSecondaryClearUnavailable = $derived(
    failureSummary.goneCount > 0 && (failureSummary.hasAuthFailure || canRetry)
  );

  let removing = $state.raw<DownloadCollectionRow | null>(null);
  let removeOneOpen = $state(false);
  let removeAllOpen = $state(false);
  function askRemove(row: DownloadCollectionRow) {
    removing = row;
    removeOneOpen = true;
  }
</script>

{#snippet problem(group: DownloadFailureGroup)}
  <div class="flex items-start gap-3">
    {#if group.severity === 'warning'}
      <TriangleAlert class="text-warning-text mt-0.5 size-5 shrink-0" aria-hidden="true" />
    {:else}
      <CircleAlert class="text-destructive-text mt-0.5 size-5 shrink-0" aria-hidden="true" />
    {/if}
    <div class="min-w-0">
      <h2 class="text-headline">{group.title}</h2>
      <p class="text-footnote text-muted-foreground mt-0.5">{group.detail}</p>
    </div>
  </div>
{/snippet}

{#snippet art(row: DownloadCollectionRow)}
  {#if row.kind === 'songs'}
    <span class="bg-primary/15 text-primary grid size-12 place-items-center rounded-[6px]">
      <Folder class="size-5" aria-hidden="true" />
    </span>
  {:else if row.kind === 'favourites'}
    <span
      class="grid size-12 place-items-center rounded-[6px] bg-linear-to-br from-emerald-400 via-[#2fbd55] to-emerald-900 text-white"
    >
      <Heart class="size-5" fill="currentColor" aria-hidden="true" />
    </span>
  {:else if row.kind === 'playlist' && row.playlist}
    <PlaylistCover playlist={row.playlist} size={48} corner={6} dprCap={3} class="shrink-0" />
  {:else}
    <Cover
      artist={row.coverArtist}
      title={row.coverTitle}
      coverUrl={row.coverUrl}
      size={48}
      corner={6}
      dprCap={3}
      class="shrink-0"
    />
  {/if}
{/snippet}

<ScrollArea class="min-h-0 flex-1">
  <PageToolbarV2 title="Downloads" {meta}>
    {#snippet actions()}
      {#if downloadsStore.available}
        <Button
          variant="ghost"
          size="icon"
          href={sectionHref('downloads')}
          aria-label="Download settings"
          title="Download settings"
        >
          <Settings />
        </Button>
      {/if}
    {/snippet}
  </PageToolbarV2>

  <div class="mx-auto flex w-full max-w-2xl flex-col gap-4 px-4 pt-3 pb-6 md:px-7">
    {#if !downloadsStore.available}
      <EmptyState
        icon={ArrowDownToLine}
        title="Downloads are in the app"
        hint="Open MusicHoarder on your phone to keep music on it."
      />
    {:else if summary.total === 0}
      <EmptyState
        icon={ArrowDownToLine}
        iconClass="text-primary mb-3 size-14"
        title="Nothing downloaded yet"
        hint="Download an album, a playlist or your favourites to listen without a connection."
        action={{ label: 'Go to Your Library', href: '/library', variant: 'default' }}
        class="py-24"
      />
    {:else}
      {#if summary.waiting > 0}
        <section class="bg-muted rounded-xl p-4">
          <h2 class="text-headline">
            {library.waitsForWifi
              ? 'Waiting for Wi-Fi'
              : `Downloading ${formatSongCount(summary.waiting)}`}
          </h2>
          <p class="text-footnote text-muted-foreground mt-0.5 tabular-nums">
            {library.waitsForWifi
              ? `${formatSongCount(summary.waiting)} will download when you are back on Wi-Fi.`
              : `${summary.ready.toLocaleString()} of ${formatSongCount(summary.total)} on this phone`}
          </p>
          <LinearProgress
            value={summary.ready}
            max={summary.total}
            label="Songs downloaded"
            class="mt-3"
          />
        </section>
      {/if}

      {#if failures.length > 0}
        <section class="bg-muted flex flex-col gap-4 rounded-xl p-4">
          {#each failures as group, index (group.reason)}
            {#if index > 0}
              <div class="bg-separator h-px w-full" aria-hidden="true"></div>
            {/if}
            {@render problem(group)}
          {/each}
          {#if recovery || showSecondaryClearUnavailable}
            <div class="flex flex-col gap-2">
              {#if recovery}
                <Button
                  size="pill"
                  class="w-full"
                  disabled={working}
                  onclick={() => void run(recovery.action, recovery.error)}
                >
                  {recovery.label}
                </Button>
              {/if}
              {#if showSecondaryClearUnavailable}
                <Button
                  variant="gray"
                  size="pill"
                  class="w-full"
                  disabled={working}
                  onclick={() =>
                    void run(
                      () =>
                        clearUnavailableSongs(
                          failureSummary.goneSongIds,
                          downloadsStore.removeSong
                        ),
                      'Couldn’t clear unavailable songs'
                    )}
                >
                  {formatClearUnavailableLabel(failureSummary.goneCount)}
                </Button>
              {/if}
            </div>
          {/if}
        </section>
      {/if}

      <ul class="-mx-2 flex flex-col" aria-label="On this phone">
        {#each rows as row (row.id)}
          {@const mark = marks.get(row.id) ?? 'failed'}
          <li
            data-mh-download-row={row.id}
            class="hover:bg-accent flex items-center rounded-xl transition-colors"
          >
            <a
              href={row.href}
              class="focus-visible:ring-ring flex min-w-0 flex-1 items-center gap-3.5 rounded-xl py-2 pl-2 focus-visible:ring-2 focus-visible:outline-hidden"
            >
              {@render art(row)}
              <span class="min-w-0 flex-1">
                <span class="text-body block truncate font-medium md:text-[0.9375rem]">
                  {row.title}
                </span>
                <span
                  class="text-footnote text-muted-foreground md:text-nav mt-0.5 flex items-center gap-1.5 tabular-nums"
                >
                  <DownloadMark state={mark} label={COLLECTION_DOWNLOAD_LABELS[mark]} />
                  <span class="truncate">{row.subtitle} · {formatBytesShort(row.bytes)}</span>
                </span>
              </span>
            </a>
            <Button
              variant="ghost"
              size="icon"
              class="text-muted-foreground size-11 shrink-0 rounded-full"
              aria-label="Remove {row.title} from downloads"
              title="Remove from downloads"
              onclick={() => askRemove(row)}
            >
              <Trash2 class="size-[18px]" />
            </Button>
          </li>
        {/each}
      </ul>

      <Button
        variant="ghost"
        class="text-destructive-text hover:text-destructive-text h-11 self-center rounded-full px-5"
        onclick={() => (removeAllOpen = true)}
      >
        Remove all downloads…
      </Button>
    {/if}
  </div>
</ScrollArea>

{#if sizeCheck}
  {@const { plan, freeBytes, goneSongIds } = sizeCheck}
  <DownloadSizeSheet
    bind:open={sizeOpen}
    title="failed songs"
    {plan}
    {freeBytes}
    onDownload={(_bytes, quality) =>
      void run(
        () =>
          executeLibraryRetry({
            goneSongIds,
            songsById: songsStore.songsById,
            removeSong: downloadsStore.removeSong,
            retryFailed: (known) => downloadsStore.retryFailed(known, quality)
          }),
        'Couldn’t retry your downloads'
      )}
  />
{/if}

<AlertDialog.Root bind:open={removeOneOpen}>
  <AlertDialog.Content>
    {#if removing}
      {@const { id, title, songCount, bytes } = removing}
      <AlertDialog.Header>
        <AlertDialog.Title>Remove “{title}”?</AlertDialog.Title>
        <AlertDialog.Description>
          {formatSongCount(songCount)} ({formatBytesShort(bytes)}) will need a connection to play
          unless kept in another download. Your library keeps them.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Keep</AlertDialog.Cancel>
        <AlertDialog.Action
          variant="destructive"
          onclick={() => void run(() => downloadsStore.remove(id), 'Couldn’t remove this download')}
        >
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
        {formatSongCount(summary.total)} will need a connection to play. Your library keeps them.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action
        variant="destructive"
        onclick={() => void run(() => downloadsStore.removeAll(), 'Couldn’t remove your downloads')}
      >
        Remove all
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>
