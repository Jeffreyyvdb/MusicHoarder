<script lang="ts">
  import { page } from '$app/state';
  import type { SpotifyApiPlaylist, SpotifyApiTrack, WishlistSource } from '#lib/api-client.ts';
  import { fetchSpotifyPlaylistTracks } from '#lib/api-client.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { Clock, ListMusic, Loader2, Plus } from '@lucide/svelte';
  import { albumTint } from '#lib/album-tint.ts';
  import { computeInitials, formatTotalDuration } from '#lib/formatters.ts';
  import SpotifyTrackRow from './SpotifyTrackRow.svelte';
  import PaginationControls from './PaginationControls.svelte';
  import TrackListSkeleton from './TrackListSkeleton.svelte';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { useSearchStatusAnnouncer } from '#lib/hooks/search-status-announcer.svelte.ts';
  import { heroTitle } from '#lib/components/discover/hero-title.ts';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';
  import { filterRowsBySearch, type SearchEntry } from '#lib/search/match.ts';

  // A Spotify playlist, as a page pushed from the Playlists grid (/spotify?tab=playlists&
  // playlist=<id>): its own nav bar with Back to the grid, the cover centred on a phone.
  type Props = {
    playlist: SpotifyApiPlaylist;
    backHref: string;
    wishlistSource?: WishlistSource | null;
    isAdding?: boolean;
    onAddToWishlist?: () => void | Promise<void>;
    onToggleAutoSync?: (autoSync: boolean) => Promise<void>;
    onRemoveFromWishlist?: () => Promise<void>;
  };
  const {
    playlist,
    backHref,
    wishlistSource = null,
    isAdding = false,
    onAddToWishlist,
    onToggleAutoSync,
    onRemoveFromWishlist
  }: Props = $props();

  const limit = 50;

  // The playlist names its page (Back labels, the browser-tab title), as Discover's does.
  // titleOf is read first so the effect runs again once the navigation is recorded.
  $effect(() => {
    const title = playlist.name;
    if (title && tabMemory.titleOf(page.url) !== title) tabMemory.setTitle(page.url, title);
  });

  // The filter sits in the desktop bar; on a phone it goes under the hero, over the list it
  // filters, rather than above the cover.
  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);
  // On a phone the bar's inline title waits until the hero's title has scrolled under it (see
  // heroTitle); md+ keeps the desktop toolbar's title.
  let heroVisible = $state(true);

  let tracks = $state<SpotifyApiTrack[]>([]);
  let total = $state(0);
  let offset = $state(0);
  let isLoading = $state(true);
  let error = $state<string | null>(null);
  let searchQuery = $state('');
  let expandedMatchIds = $state(new Set<string>());
  let confirmRemove = $state(false);
  let autoSyncPending = $state<boolean | null>(null);
  let isUpdatingAutoSync = $state(false);
  let isRemoving = $state(false);
  const isWishlistBusy = $derived(isAdding || isUpdatingAutoSync || isRemoving);

  async function handleToggleAutoSync(on: boolean) {
    if (!onToggleAutoSync || isWishlistBusy) return;
    autoSyncPending = on;
    isUpdatingAutoSync = true;
    try {
      await onToggleAutoSync(on);
    } finally {
      autoSyncPending = null;
      isUpdatingAutoSync = false;
    }
  }

  async function handleRemoveFromWishlist() {
    if (!onRemoveFromWishlist || isWishlistBusy) return;
    isRemoving = true;
    try {
      await onRemoveFromWishlist();
    } finally {
      isRemoving = false;
    }
  }

  let requestedOffset = 0;

  async function loadTracks(newOffset: number) {
    requestedOffset = newOffset;
    isLoading = true;
    error = null;
    try {
      const result = await fetchSpotifyPlaylistTracks(playlist.spotifyId, newOffset, limit);
      tracks = result.items;
      total = result.total;
      offset = result.offset;
    } catch (err) {
      error = err instanceof Error ? err.message : 'Failed to load tracks';
    } finally {
      isLoading = false;
    }
  }

  $effect(() => {
    void loadTracks(0);
  });

  const trackSearchCache = new WeakMap<SpotifyApiTrack, SearchEntry<SpotifyApiTrack>>();
  const filteredTracks = $derived(
    filterRowsBySearch(tracks, searchQuery, (t) => [t.title, t.artist, t.album], trackSearchCache)
  );

  useSearchStatusAnnouncer({
    channel: 'spotify-playlist-tracks-search',
    query: () => searchQuery,
    shown: () => filteredTracks.length,
    total: () => tracks.length,
    singular: 'track',
    plural: 'tracks',
    loading: () => isLoading,
    error: () => Boolean(error)
  });

  function toggleExpand(id: string) {
    const next = new Set(expandedMatchIds);
    if (next.has(id)) next.delete(id);
    else next.add(id);
    expandedMatchIds = next;
  }

  const tint = $derived(albumTint(playlist.ownerName ?? 'Spotify', playlist.name));
  const initials = $derived(computeInitials(playlist.name));

  // Total duration is summed from the *loaded page* — Spotify's playlist endpoint
  // doesn't return a total in the list response, so the figure reflects what's
  // visible and grows as the user paginates.
  const visibleDurationSeconds = $derived(
    Math.floor(tracks.reduce((acc, t) => acc + (t.durationMs ?? 0), 0) / 1000)
  );

  const meta = $derived(
    [
      playlist.ownerName,
      `${playlist.trackCount} song${playlist.trackCount === 1 ? '' : 's'}`,
      visibleDurationSeconds > 0
        ? `${formatTotalDuration(visibleDurationSeconds)}${tracks.length < playlist.trackCount ? '+' : ''}`
        : null
    ]
      .filter(Boolean)
      .join(' · ')
  );
</script>

{#snippet filterField()}
  <SearchField bind:value={searchQuery} label="Filter this page" />
{/snippet}

<div
  class="hero-scroller flex min-h-0 flex-1 flex-col"
  data-hero-visible={compact && heroVisible ? '' : undefined}
>
  <ScrollArea class="min-h-0 flex-1" viewportClass="overscroll-contain">
    <PageToolbarV2
      title={playlist.name}
      largeTitle={false}
      back={{ label: 'Spotify', href: backHref }}
      search={compact ? undefined : filterField}
      matches={{
        shown: filteredTracks.length,
        total: tracks.length,
        detail: tracks.length < total ? 'on this page' : undefined
      }}
    />

    <!-- Hero: the cover centred on a phone, beside the title on desktop. -->
    <div
      class="flex flex-col items-center px-4 pt-3 pb-5 text-center md:flex-row md:items-end md:gap-7 md:px-7 md:pt-7 md:text-left"
    >
      <div
        class="relative grid size-44 shrink-0 place-items-center overflow-hidden rounded-md shadow-[0_12px_32px_rgb(0_0_0/0.22)] md:size-40"
        style="background: linear-gradient(135deg, {tint.from} 0%, {tint.to} 100%);"
      >
        {#if playlist.imageUrl}
          <img
            src={playlist.imageUrl}
            alt=""
            crossorigin="anonymous"
            draggable="false"
            class="absolute inset-0 size-full object-cover"
          />
        {:else}
          <div class="text-4xl font-bold tracking-[-0.04em] text-white">{initials}</div>
          <div
            class="text-nav-xs absolute right-[8%] bottom-[7%] left-[8%] truncate text-center font-medium text-white"
          >
            {playlist.ownerName ?? 'Spotify'}
          </div>
        {/if}
      </div>
      <div class="mt-4 min-w-0 md:mt-0 md:pb-1">
        <h2
          use:heroTitle={(v) => (heroVisible = v)}
          class="text-title-2 text-balance break-words md:text-[1.625rem] md:leading-8"
        >
          {playlist.name}
        </h2>
        <p class="text-subheadline text-muted-foreground mt-1 md:text-sm">{meta}</p>
        {#if playlist.description}
          <p
            class="text-footnote text-muted-foreground md:text-nav mx-auto mt-2 max-w-md text-pretty md:mx-0 md:max-w-2xl"
          >
            {playlist.description}
          </p>
        {/if}
        {#if !wishlistSource && onAddToWishlist}
          <!-- The page's one prominent action when this playlist isn't tracked yet. -->
          <Button
            size="pill"
            class="mt-5 min-w-44 md:h-9 md:min-w-0 md:px-4 md:text-sm"
            busy={isAdding}
            onclick={() => void onAddToWishlist()}
          >
            {#if isAdding}<Loader2 class="animate-spin" />{:else}<Plus />{/if}
            Add to wishlist
          </Button>
        {/if}
      </div>
    </div>

    {#if wishlistSource}
      <div class="pb-6 md:max-w-xl md:px-7">
        <GroupedList.Section
          header="Wishlist"
          contentClass="bg-muted"
          footer="New tracks added to this playlist are added to your wishlist."
        >
          <GroupedList.Row label="Auto-sync new tracks">
            {#snippet trailing()}
              <Switch
                bind:checked={
                  () => autoSyncPending ?? wishlistSource.autoSync,
                  (on) => void handleToggleAutoSync(on)
                }
                disabled={isWishlistBusy || !onToggleAutoSync}
                aria-label="Auto-sync new tracks"
              />
            {/snippet}
          </GroupedList.Row>
          <GroupedList.Row
            label="Remove from wishlist"
            destructive
            busy={isWishlistBusy}
            disabled={!onRemoveFromWishlist}
            onclick={() => (confirmRemove = true)}
          />
        </GroupedList.Section>
      </div>
    {/if}

    {#if compact}
      <div class="px-4 pb-2">{@render filterField()}</div>
    {/if}

    {#if error}
      <LoadErrorState
        variant="empty"
        title="Couldn't load playlist tracks"
        detail={error}
        retrying={isLoading}
        announceChannel="spotify-playlist-tracks-error"
        onRetry={() => loadTracks(requestedOffset)}
      />
    {:else if isLoading}
      <TrackListSkeleton />
    {:else}
      <div
        class="text-muted-foreground border-separator hidden items-center gap-3 border-b px-6 py-2 text-xs md:mx-4 md:flex md:px-3"
      >
        <span class="w-8 text-right">#</span>
        <span class="size-10"></span>
        <span class="flex-1">
          Title · {searchQuery
            ? `${filteredTracks.length} of ${tracks.length}${tracks.length < total ? ' on this page' : ''}`
            : total}
        </span>
        <span class="hidden max-w-[200px] md:block">Album</span>
        <span class="w-12 text-right">
          <Clock class="inline size-3.5" aria-hidden="true" /><span class="sr-only">Duration</span>
        </span>
        <span class="w-[120px] shrink-0 text-right">Library</span>
      </div>
      <div class="py-1 md:px-4 md:py-2">
        {#each filteredTracks as track, i (`${track.spotifyId}-${i}`)}
          <SpotifyTrackRow
            {track}
            index={offset + i}
            showDateAdded={false}
            expanded={expandedMatchIds.has(track.spotifyId)}
            onToggleExpand={() => toggleExpand(track.spotifyId)}
          />
        {/each}
      </div>
      {#if filteredTracks.length === 0}
        {#if searchQuery}
          <EmptyState
            role={null}
            icon={ListMusic}
            title={tracks.length < total ? 'No matches on this page' : 'No matching tracks'}
            hint={tracks.length < total
              ? `The search covers this page only — try another page for “${searchQuery}”.`
              : `Nothing matches “${searchQuery}”.`}
            action={{ label: 'Clear search', onclick: () => (searchQuery = '') }}
          />
        {:else}
          <EmptyState
            icon={ListMusic}
            title="No tracks in this playlist"
            hint="Tracks added to this playlist on Spotify show up here."
          />
        {/if}
      {/if}
      <PaginationControls {offset} {limit} {total} onPageChange={loadTracks} {isLoading} />
    {/if}
  </ScrollArea>
</div>

<AlertDialog.Root bind:open={confirmRemove}>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>Remove “{playlist.name}” from your wishlist?</AlertDialog.Title>
      <AlertDialog.Description>
        New tracks stop syncing into your wishlist and its sync history is dropped — adding it again
        starts over. Tracks it already added stay on the wishlist and in your library.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action
        variant="destructive"
        onclick={() => {
          confirmRemove = false;
          void handleRemoveFromWishlist();
        }}
      >
        Remove
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

<style>
  /* The bar's inline title fades in once the hero title has gone under it (Apple Music). */
  .hero-scroller :global([data-mh-navbar] h1) {
    transition: opacity 150ms cubic-bezier(0.23, 1, 0.32, 1);
  }
  .hero-scroller[data-hero-visible] :global([data-mh-navbar] h1) {
    opacity: 0;
  }
</style>
