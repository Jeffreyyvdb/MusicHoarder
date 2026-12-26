<script lang="ts">
  import { Check, Loader2, Music, Search } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import TrackRowText from '#lib/components/v2/TrackRowText.svelte';
  import type { LibraryPlaylist } from '#lib/api/playlists.ts';
  import { rowCoverFallbackForSong, rowCoverUrlForSong, type ApiSong } from '#lib/api/songs.ts';
  import { formatDuration } from '#lib/formatters.ts';
  import { captureBannerDismissHandoff } from '#lib/focus-handoff.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { useSearchStatusAnnouncer } from '#lib/hooks/search-status-announcer.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { artistOf, titleOf } from '#lib/track-list-view.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import {
    ADD_TRACKS_PAGE_SIZE,
    MAX_PLAYLIST_ADD_SONGS,
    formatAddTracksToast,
    matchLibrarySongs,
    toggleTrackSelection
  } from './add-tracks-picker.ts';

  type Props = {
    open?: boolean;
    playlist: LibraryPlaylist;
  };

  let { open = $bindable(false), playlist }: Props = $props();

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  const STICKY_HEADER_FOCUS_BUFFER = 8;
  const DEFAULT_STICKY_HEADER_PAD = 72;

  let query = $state('');
  let selectedIds = $state(new Set<number>());
  let submitting = $state(false);
  let searchInput = $state<HTMLInputElement | null>(null);
  let stickyHeaderEl = $state<HTMLDivElement | null>(null);
  let stickyHeaderPad = $state(DEFAULT_STICKY_HEADER_PAD);
  let selectionBarEl = $state<HTMLDivElement | null>(null);
  let emptySearchEl = $state<HTMLDivElement | null>(null);
  let pageState = $state({ query: '', shown: ADD_TRACKS_PAGE_SIZE });
  const shownCount = $derived(pageState.query === query ? pageState.shown : ADD_TRACKS_PAGE_SIZE);

  $effect(() => {
    const el = open ? stickyHeaderEl : null;
    if (!el || typeof ResizeObserver === 'undefined') {
      stickyHeaderPad = DEFAULT_STICKY_HEADER_PAD;
      return;
    }
    const ro = new ResizeObserver(([entry]) => {
      const height = Math.ceil(entry.borderBoxSize[0]?.blockSize ?? entry.contentRect.height);
      const next = height > 0 ? height + STICKY_HEADER_FOCUS_BUFFER : DEFAULT_STICKY_HEADER_PAD;
      if (stickyHeaderPad !== next) stickyHeaderPad = next;
    });
    ro.observe(el);
    return () => {
      ro.disconnect();
    };
  });

  let wasOpen = false;
  $effect(() => {
    if (open && !wasOpen) {
      query = '';
      selectedIds = new Set();
      submitting = false;
      pageState = { query: '', shown: ADD_TRACKS_PAGE_SIZE };
      songsStore.revalidate();
    }
    wasOpen = open;
  });

  const builtSongs = $derived(open ? (songsStore.builtSongs ?? []) : []);
  const matchedSongs = $derived(matchLibrarySongs(builtSongs, query, shownCount));
  const searchResult = $derived({
    visible: matchedSongs.hasQuery
      ? matchedSongs.matches
      : matchedSongs.matches.slice(0, shownCount),
    totalMatches: matchedSongs.totalMatches,
    hasQuery: matchedSongs.hasQuery
  });

  const existingSongIds = $derived(new Set(playlist.songIds));
  const selectedCount = $derived(selectedIds.size);
  const atLimit = $derived(selectedCount >= MAX_PLAYLIST_ADD_SONGS);
  const remainingCount = $derived(
    Math.max(0, searchResult.totalMatches - searchResult.visible.length)
  );
  const hasLoadError = $derived(Boolean(songsStore.error) && songsStore.songs.length === 0);
  const isInitialLoading = $derived(songsStore.isLoading && songsStore.songs.length === 0);

  useSearchStatusAnnouncer({
    channel: 'add-tracks-sheet-search',
    query: () => query,
    shown: () => searchResult.totalMatches,
    total: () => builtSongs.length,
    singular: 'track',
    plural: 'tracks',
    loading: () => isInitialLoading,
    error: () => hasLoadError,
    enabled: () => open
  });

  function fallbackArtist(song: ApiSong): string {
    return (song.albumArtist ?? song.artist ?? '').trim() || 'Unknown Artist';
  }

  function toggleSong(songId: number): void {
    if (submitting) return;
    selectedIds = toggleTrackSelection(
      selectedIds,
      songId,
      existingSongIds,
      MAX_PLAYLIST_ADD_SONGS
    );
  }

  function clearSelection(): void {
    if (submitting) return;
    const handoff = captureBannerDismissHandoff({
      containers: selectionBarEl,
      fallbacks: [() => searchInput],
      fallbackToMain: false
    });
    selectedIds = new Set();
    void handoff.complete();
  }

  function clearSearch(): void {
    const handoff = captureBannerDismissHandoff({
      containers: emptySearchEl,
      fallbacks: [() => searchInput],
      fallbackToMain: false
    });
    query = '';
    void handoff.complete();
  }

  function showMore(): void {
    pageState = { query, shown: shownCount + ADD_TRACKS_PAGE_SIZE };
  }

  async function submit(): Promise<void> {
    if (submitting || selectedIds.size === 0) return;
    submitting = true;
    try {
      const result = await playlistsStore.addSongs(playlist.id, [...selectedIds]);
      const feedback = formatAddTracksToast(result);
      if (feedback.kind === 'info') {
        toast.info(feedback.title);
      } else {
        toast.success(feedback.title, {
          description: feedback.description
        });
      }
      open = false;
    } catch (err) {
      toast.error('Could not add to the playlist', {
        description: err instanceof Error ? err.message : undefined
      });
    } finally {
      submitting = false;
    }
  }
</script>

<BottomSheet.Root
  bind:open
  title="Add Tracks"
  description={playlist.name}
  class="md:max-w-xl"
  style="--mh-subheader-h: {stickyHeaderPad}px"
  onOpenAutoFocus={(e) => {
    if (!compact && searchInput) {
      e.preventDefault();
      searchInput.focus();
    }
  }}
>
  {#snippet leading()}
    <BottomSheet.Action onclick={() => (open = false)} disabled={submitting}>
      Cancel
    </BottomSheet.Action>
  {/snippet}

  {#snippet trailing()}
    <BottomSheet.Action
      prominent
      onclick={() => void submit()}
      disabled={selectedCount === 0 || submitting}
      aria-label={selectedCount > 0 ? `Add ${selectedCount} selected tracks` : 'Add tracks'}
    >
      {#if submitting}
        <Loader2 class="size-4 animate-spin" aria-hidden="true" />
      {/if}
      {selectedCount > 0 ? `Add (${selectedCount.toLocaleString()})` : 'Add'}
    </BottomSheet.Action>
  {/snippet}

  <div class="flex flex-col">
    <div
      bind:this={stickyHeaderEl}
      class="bg-sheet sticky top-0 z-10 flex flex-col gap-2 px-4 pt-1 pb-3"
    >
      <SearchField
        bind:ref={searchInput}
        bind:value={query}
        label="Search tracks"
        placeholder="Search by title, artist, or album"
      />
      {#if selectedCount > 0}
        <div bind:this={selectionBarEl} class="flex items-center justify-between gap-2 px-1">
          <p class="text-footnote text-muted-foreground tabular-nums">
            {selectedCount.toLocaleString()} selected
          </p>
          <button
            type="button"
            onclick={clearSelection}
            disabled={submitting}
            class="text-footnote text-primary focus-visible:ring-ring min-h-6 rounded px-1.5 font-medium hover:underline focus-visible:ring-2 focus-visible:outline-hidden disabled:opacity-50"
          >
            Clear
          </button>
        </div>
      {/if}
      {#if atLimit}
        <p role="status" class="text-footnote text-muted-foreground px-1">
          Maximum of {MAX_PLAYLIST_ADD_SONGS.toLocaleString()} tracks per addition reached. Add these
          first to pick more.
        </p>
      {/if}
    </div>

    {#if hasLoadError}
      <LoadErrorState
        variant="empty"
        title="Couldn't load tracks"
        detail={songsStore.error}
        retrying={songsStore.isLoading}
        announceChannel="add-tracks-sheet-error"
        onRetry={() => void songsStore.loadSongs()}
      />
    {:else if isInitialLoading}
      <p
        role="status"
        class="text-subheadline text-muted-foreground flex items-center justify-center gap-2 py-12"
      >
        <Loader2 class="size-4 animate-spin" aria-hidden="true" /> Loading tracks…
      </p>
    {:else if builtSongs.length === 0}
      <EmptyState
        icon={Music}
        title="No tracks in your library"
        hint="Tracks built into your library will appear here so you can add them to playlists."
        class="py-12"
      />
    {:else if searchResult.totalMatches === 0}
      <div bind:this={emptySearchEl}>
        <EmptyState
          role={null}
          icon={Search}
          title={`No results for “${query.trim()}”`}
          action={{ label: 'Clear search', onclick: clearSearch }}
          class="py-12"
        />
      </div>
    {:else}
      <ul aria-label="Library tracks" class="bg-card mx-4 overflow-hidden rounded-xl">
        {#each searchResult.visible as song, index (song.id)}
          {@const isExisting = existingSongIds.has(song.id)}
          {@const isSelected = !isExisting && selectedIds.has(song.id)}
          {@const isDisabled = isExisting || submitting || (atLimit && !isSelected)}
          {@const rowLabel = `${titleOf(song)}, ${artistOf(song)}${song.album ? `, ${song.album}` : ''}${isExisting ? ', already in playlist' : ''}`}
          <li
            class={cn(
              'relative',
              index < searchResult.visible.length - 1 &&
                "after:bg-separator after:absolute after:right-0 after:bottom-0 after:left-[72px] after:h-(--hairline) after:content-['']"
            )}
          >
            <button
              type="button"
              role="checkbox"
              aria-checked={isExisting || isSelected}
              aria-label={rowLabel}
              disabled={isDisabled}
              onclick={() => toggleSong(song.id)}
              class={cn(
                'focus-visible:ring-ring flex min-h-14 w-full items-center gap-3 px-3 py-2 text-left transition-colors duration-100 focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset',
                !isDisabled && 'hover:bg-accent active:bg-accent cursor-pointer',
                isExisting && 'opacity-65',
                !isExisting && isDisabled && 'cursor-not-allowed opacity-50'
              )}
            >
              <Cover
                artist={fallbackArtist(song)}
                title={song.album ?? titleOf(song)}
                coverUrl={rowCoverUrlForSong(song)}
                fallbackUrl={rowCoverFallbackForSong(song)}
                size={44}
                corner={6}
                dprCap={3}
                class="shrink-0"
              />
              <TrackRowText
                {song}
                heart={false}
                secondary={`${artistOf(song)}${song.album ? ` · ${song.album}` : ''}`}
              />
              <span class="text-muted-foreground hidden shrink-0 text-xs tabular-nums sm:inline">
                {formatDuration(song.durationSeconds)}
              </span>
              {#if isExisting}
                <span class="text-footnote text-muted-foreground flex shrink-0 items-center gap-1">
                  <Check class="size-3.5" aria-hidden="true" />
                  <span>In playlist</span>
                </span>
              {:else}
                <span
                  aria-hidden="true"
                  class={cn(
                    'grid size-5 shrink-0 place-items-center rounded-full border transition-colors',
                    isSelected
                      ? 'border-primary bg-primary text-primary-foreground'
                      : 'border-muted-foreground-dim bg-transparent'
                  )}
                >
                  {#if isSelected}
                    <Check class="size-3.5" strokeWidth={3} />
                  {/if}
                </span>
              {/if}
            </button>
          </li>
        {/each}
      </ul>

      {#if remainingCount > 0}
        <div class="flex justify-center px-4 pt-3 pb-1">
          <Button
            variant="gray"
            class="text-primary h-10 rounded-full px-5 md:h-8"
            onclick={showMore}
          >
            Show more ({remainingCount.toLocaleString()} remaining)
          </Button>
        </div>
      {/if}
    {/if}
  </div>
</BottomSheet.Root>
