<script lang="ts">
  import {
    CheckCheck,
    ListEnd,
    ListMinus,
    ListPlus,
    ListStart,
    TriangleAlert,
    X
  } from '@lucide/svelte';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { selectAllWithFocusHandoff } from '#lib/components/v2/bulk-track-action-bar.ts';
  import {
    activeMenuContainer,
    captureBannerDismissHandoff,
    type FocusTargetCandidate
  } from '#lib/focus-handoff.ts';
  import { queueSongs } from '#lib/queue/queue-actions.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { titleOf } from '#lib/track-list-view.svelte.ts';
  import type { TrackSelection } from '#lib/track-selection.svelte.ts';

  type Props = {
    selection: TrackSelection;
    /** Total tracks available in the current view (for Select all visibility). */
    totalCount: number;
    /** Optional playlist batch removal handler. When provided, renders the Remove button. */
    onRemove?: () => void;
    /** Number of currently selected tracks that are removable (for mixed synced/added playlists). */
    removableCount?: number;
    /** Fallback focus target when the floating bar closes while holding keyboard focus. */
    fallbackFocus?: FocusTargetCandidate;
  };

  const { selection, totalCount, onRemove, removableCount, fallbackFocus }: Props = $props();

  let barEl = $state<HTMLDivElement | null>(null);
  let dismissBtn = $state<HTMLButtonElement | HTMLAnchorElement | null>(null);
  let selectAllBtn = $state<HTMLButtonElement | HTMLAnchorElement | null>(null);
  let clearBtn = $state<HTMLButtonElement | HTMLAnchorElement | null>(null);
  let playlistOpen = $state(false);

  const selectedCount = $derived(selection.count);
  const isCapped = $derived(selection.atLimit && totalCount > selection.maxSelection);
  const playableSongs = $derived(
    selection.selectedSongs.filter((song) => offlineStore.canPlay(song.id))
  );
  const canQueue = $derived(playableSongs.length > 0);
  const online = $derived(offlineStore.canMutate);
  const canAddToPlaylist = $derived(online && selectedCount > 0);
  const effectiveRemovableCount = $derived(removableCount ?? selectedCount);
  const canRemove = $derived(online && selectedCount > 0 && effectiveRemovableCount > 0);
  const hasMixedRemovable = $derived(
    onRemove !== undefined &&
      selectedCount > 0 &&
      effectiveRemovableCount > 0 &&
      effectiveRemovableCount < selectedCount
  );
  const playlistLabel = $derived(
    selectedCount === 1 && selection.selectedSongs[0]
      ? titleOf(selection.selectedSongs[0])
      : `${selectedCount.toLocaleString()} tracks`
  );

  /**
   * Capture focus before the bar and the list's checkboxes unmount (e.g. Escape or Clear) and hand
   * it on: from a row's checkbox to that row, otherwise to the fallbacks.
   */
  export function handoffOnDismiss(): void {
    const checkbox = document.activeElement?.closest('[role="checkbox"]');
    const row = checkbox?.parentElement?.querySelector<HTMLElement>('[data-row-main]');
    const handoff = captureBannerDismissHandoff({
      containers: [barEl, checkbox, activeMenuContainer()],
      fallbacks: [row, fallbackFocus],
      fallbackToMain: true
    });
    void handoff.complete();
  }

  function handleClear(): void {
    handoffOnDismiss();
    selection.clear();
  }

  function handlePlaylistComplete(): void {
    handoffOnDismiss();
    selection.clear({ silent: true });
  }

  function handleSelectAll(): void {
    void selectAllWithFocusHandoff({
      container: selectAllBtn ?? barEl,
      selectAll: () => selection.selectAll(),
      getClearButton: () => clearBtn,
      getSelectAllButton: () => selectAllBtn,
      getDismissButton: () => dismissBtn
    });
  }

  function handleQueue(where: 'next' | 'last'): void {
    if (!canQueue) return;
    queueSongs(playableSongs, where);
    handoffOnDismiss();
    selection.clear({ silent: true });
  }

  function handleRemove(): void {
    if (!onRemove || !canRemove) return;
    handoffOnDismiss();
    onRemove();
  }

  const removeTitle = $derived.by(() => {
    if (!online) return 'Requires connection';
    if (selectedCount === 0) return 'Select tracks to remove';
    if (effectiveRemovableCount === 0) {
      return 'Only synced tracks selected — remove them in their source playlist';
    }
    if (hasMixedRemovable) {
      return `Remove ${effectiveRemovableCount.toLocaleString()} of ${selectedCount.toLocaleString()} selected tracks (synced tracks are kept)`;
    }
    return `Remove ${effectiveRemovableCount.toLocaleString()} ${effectiveRemovableCount === 1 ? 'track' : 'tracks'} from playlist`;
  });

  const queueDisabledTitle = $derived(
    selectedCount === 0
      ? 'Select tracks to queue'
      : !canQueue
        ? 'Selected tracks are not downloaded for offline playback'
        : undefined
  );
</script>

{#if selection.active}
  <div
    bind:this={barEl}
    role="toolbar"
    aria-label="Track selection actions"
    data-mh-bulk-action-bar=""
    class="border-border bg-card mb-(--mh-content-pad) flex w-full shrink-0 flex-wrap items-center justify-between gap-2 border-t px-4 py-2.5 md:px-6"
  >
    <div class="flex min-w-0 flex-wrap items-center gap-x-2.5 gap-y-1">
      <Button
        bind:ref={dismissBtn}
        variant="ghost"
        size="icon-sm"
        onclick={handleClear}
        aria-label="Clear selection"
        title="Clear selection (Esc)"
        class="size-8 shrink-0 rounded-full"
      >
        <X class="size-4" aria-hidden="true" />
      </Button>
      <span class="text-subheadline truncate font-semibold tabular-nums md:text-sm">
        {#if selectedCount === 0}
          Select tracks
        {:else if isCapped}
          {selectedCount.toLocaleString()} of {totalCount.toLocaleString()} selected
        {:else}
          {selectedCount.toLocaleString()} selected
        {/if}
      </span>
      {#if isCapped}
        <span
          data-mh-selection-cap=""
          class="text-warning-text inline-flex shrink-0 items-center gap-1 text-xs font-medium tabular-nums"
        >
          <TriangleAlert class="size-3.5 shrink-0" aria-hidden="true" />
          <span>{selection.maxSelection.toLocaleString()}-track batch limit</span>
        </span>
      {/if}
      {#if totalCount > 0 && !selection.allSelected && !selection.atLimit}
        <Button
          bind:ref={selectAllBtn}
          variant="ghost"
          size="sm"
          onclick={handleSelectAll}
          class="text-primary h-8 shrink-0 px-2 text-xs font-medium"
          title={
            totalCount > selection.maxSelection
              ? `Select first ${selection.maxSelection.toLocaleString()} tracks`
              : 'Select all visible tracks'
          }
        >
          <CheckCheck class="size-3.5" aria-hidden="true" />
          <span>Select all</span>
        </Button>
      {:else if selectedCount > 0}
        <Button
          bind:ref={clearBtn}
          variant="ghost"
          size="sm"
          onclick={handleClear}
          class="text-muted-foreground hover:text-foreground h-8 shrink-0 px-2 text-xs font-medium"
        >
          Clear
        </Button>
      {/if}
    </div>

    <div class="flex flex-wrap items-center gap-1.5">
      <Button
        variant="secondary"
        size="sm"
        disabled={!canQueue}
        title={queueDisabledTitle ?? 'Play selected tracks next'}
        onclick={() => handleQueue('next')}
        class="h-8 gap-1.5 rounded-full px-3 text-xs font-medium"
      >
        <ListStart class="size-3.5 shrink-0" aria-hidden="true" />
        <span>Play next</span>
      </Button>

      <Button
        variant="secondary"
        size="sm"
        disabled={!canQueue}
        title={queueDisabledTitle ?? 'Add selected tracks to queue'}
        onclick={() => handleQueue('last')}
        class="h-8 gap-1.5 rounded-full px-3 text-xs font-medium"
      >
        <ListEnd class="size-3.5 shrink-0" aria-hidden="true" />
        <span>Add to queue</span>
      </Button>

      <Button
        variant="default"
        size="sm"
        disabled={!canAddToPlaylist}
        title={
          !online
            ? 'Requires connection'
            : selectedCount === 0
              ? 'Select tracks to add to a playlist'
              : 'Add selected tracks to a playlist'
        }
        onclick={() => (playlistOpen = true)}
        class="h-8 gap-1.5 rounded-full px-3 text-xs font-medium"
      >
        <ListPlus class="size-3.5 shrink-0" aria-hidden="true" />
        <span>Add to playlist</span>
      </Button>

      {#if onRemove}
        <Button
          variant="destructive"
          size="sm"
          disabled={!canRemove}
          title={removeTitle}
          onclick={handleRemove}
          class="h-8 gap-1.5 rounded-full px-3 text-xs font-medium"
        >
          <ListMinus class="size-3.5 shrink-0" aria-hidden="true" />
          <span>
            {#if hasMixedRemovable}
              Remove ({effectiveRemovableCount.toLocaleString()})
            {:else}
              Remove
            {/if}
          </span>
        </Button>
      {/if}
    </div>
  </div>
{/if}

<LazyOverlay
  active={playlistOpen}
  load={() => import('#lib/components/v2/AddToPlaylistSheet.svelte')}
  onError={() => (playlistOpen = false)}
>
  {#snippet children(AddToPlaylistSheetView)}
    <AddToPlaylistSheetView
      bind:open={playlistOpen}
      songIds={selection.selectedSongIds}
      label={playlistLabel}
      onComplete={handlePlaylistComplete}
    />
  {/snippet}
</LazyOverlay>
