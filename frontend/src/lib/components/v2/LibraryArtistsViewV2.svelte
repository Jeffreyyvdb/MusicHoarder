<script lang="ts">
  import { untrack } from 'svelte';
  import { page } from '$app/state';
  import { ListFilter, Users } from '@lucide/svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import { SkeletonRegion } from '#lib/components/ui/skeleton/index.ts';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import LibraryArtistsGridV2 from '#lib/components/v2/LibraryArtistsGridV2.svelte';
  import LibraryArtistsSkeletonV2 from '#lib/components/v2/LibraryArtistsSkeletonV2.svelte';
  import LibraryLoadErrorV2 from '#lib/components/v2/LibraryLoadErrorV2.svelte';
  import LibrarySearchEmptyStateV2 from '#lib/components/v2/LibrarySearchEmptyStateV2.svelte';
  import ArtistShelvesV2 from '#lib/components/v2/ArtistShelvesV2.svelte';
  import UnreleasedFilterMenuItem from '#lib/components/v2/UnreleasedFilterMenuItem.svelte';
  import { artistShelves } from '#lib/stores/artist-shelves.svelte.ts';
  import { buildArtistGroups, type GroupSummary } from '#lib/api-client.ts';
  import { useArtistPortraits } from '#lib/library/artist-portraits.svelte.ts';
  import { formatCount } from '#lib/formatters.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { useSearchStatusAnnouncer } from '#lib/hooks/search-status-announcer.svelte.ts';
  import { canRequestMusic, isAdmin } from '#lib/auth/capabilities.ts';
  import {
    artistHref,
    createEmptyLibraryController,
    createLibrarySearchQuery,
    createUnreleasedFilter,
    formatLibraryDesktopMeta,
    formatSharedBySuffix,
    sessionGet,
    sessionSet,
    useGridScrollRestoration,
    useSongDeepLink,
    useSongsStoreLifecycle
  } from '#lib/library/library-route.svelte.ts';
  import { filterRowsBySearch, type SearchEntry } from '#lib/search/match.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  useSongsStoreLifecycle();
  useSongDeepLink();

  const songCount = $derived(songsStore.songs.length);
  const isLoading = $derived(songsStore.isLoading);
  const loadError = $derived(songsStore.error);
  const libraryPending = $derived(!songsStore.loaded && !loadError);
  const isFriend = $derived(!isAdmin(page.data.user));
  const emptyController = createEmptyLibraryController('artists');
  const artistsEmptyCopy = $derived(emptyController.copy);

  const search = createLibrarySearchQuery('artists');

  let gridViewport = $state<HTMLElement | null>(null);
  useGridScrollRestoration(() => gridViewport);

  const unreleased = createUnreleasedFilter();

  // Artists view: default to lead/album artists only (the discrete multi-artist tagging would
  // otherwise flood the list with featured/guest performers). "Show featured artists" in the
  // view options menu switches to every credited artist.
  let artistMode = $state<'primary' | 'all'>(
    untrack(() => sessionGet('mh-lib-artist-mode')) === 'all' ? 'all' : 'primary'
  );
  $effect(() => {
    sessionSet('mh-lib-artist-mode', artistMode);
  });

  // The default (every built song, by lead artist) is the store's shared copy.
  const artistGroups = $derived(
    !unreleased.active && artistMode === 'primary'
      ? songsStore.leadArtistGroups
      : buildArtistGroups(unreleased.releaseScoped, { primaryOnly: artistMode === 'primary' })
  );
  const artistSearchCache = new WeakMap<GroupSummary, SearchEntry<GroupSummary>>();
  // Following and suggestions sit above the grid for whoever may request music, and step
  // aside while a search is typed: then the grid is the answer.
  const showArtistShelves = $derived(canRequestMusic(page.data.user) && search.value.trim() === '');
  let artistShelvesInView = $state(false);
  // The grid (even its skeleton) waits until the shelves above it have answered, so they never
  // land on top of a grid already on screen and push it down.
  const shelvesPending = $derived(showArtistShelves && !artistShelves.settled);
  const filteredArtists = $derived(
    filterRowsBySearch(artistGroups, search.value, (g) => [g.label], artistSearchCache)
  );

  // Artist portraits: one bulk request per label set (cached rows come back at once and point
  // straight at the CDN — no per-tile redirect through the proxy). Refetched when the group set
  // changes; the ETag makes a repeat visit a 304 per chunk.
  const artistPortraits = useArtistPortraits(() => artistGroups.map((g) => g.label));

  const totalTracks = $derived(unreleased.releaseScoped.length);
  const artistCount = $derived(artistGroups.length);
  const sharedBySuffix = $derived(formatSharedBySuffix(songsStore.grantors));

  const toolbarMeta = $derived.by(() => {
    if (libraryPending) return null;
    if (compact) {
      return `${formatCount(filteredArtists.length, 'artist')}${sharedBySuffix}`;
    }
    return formatLibraryDesktopMeta({
      trackCount: totalTracks,
      artistCount,
      builtSongCount: songsStore.builtSongs.length,
      songCount,
      isFriend,
      sharedBySuffix
    });
  });

  const gridMatches = $derived.by(() => {
    const detail = sharedBySuffix.replace(/^ · /, '');
    return { shown: filteredArtists.length, total: artistGroups.length, detail };
  });

  useSearchStatusAnnouncer({
    channel: 'library-artists-search',
    query: () => search.value,
    shown: () => filteredArtists.length,
    total: () => artistGroups.length,
    singular: 'artist',
    plural: 'artists',
    loading: () => libraryPending,
    error: () => Boolean(loadError && songCount === 0)
  });
</script>

{#snippet searchField()}
  <SearchField bind:value={search.value} label="Search artists" />
{/snippet}

<!-- Artists: which artists are listed. There is no artist sort, so the glyph is a filter. -->
{#snippet artistsMenu()}
  <LazyDropdownMenu>
    {#snippet trigger({ props })}
      <Button {...props} variant="ghost" size="icon" aria-label="View options" title="View options">
        <ListFilter />
      </Button>
    {/snippet}
    {#snippet content(DropdownMenu)}
      <DropdownMenu.Content align="end" class="w-64 pointer-coarse:w-72">
        <DropdownMenu.CheckboxItem
          checked={artistMode === 'all'}
          onCheckedChange={(v) => (artistMode = v ? 'all' : 'primary')}
          closeOnSelect={false}
        >
          <span class="flex min-w-0 flex-1 flex-col">
            <span>Show featured artists</span>
            <span class="text-muted-foreground pointer-coarse:text-footnote text-xs">
              Everyone credited on a track, not only lead artists
            </span>
          </span>
        </DropdownMenu.CheckboxItem>
        <UnreleasedFilterMenuItem
          {DropdownMenu}
          canFilter={unreleased.canFilter}
          checked={unreleased.only}
          detail={unreleased.detail}
          count={unreleased.count}
          onCheckedChange={(v) => (unreleased.only = v)}
        />
      </DropdownMenu.Content>
    {/snippet}
  </LazyDropdownMenu>
{/snippet}

{#snippet artistsEmpty()}
  {#if search.value.trim()}
    <LibrarySearchEmptyStateV2
      query={search.value}
      filtersActive={unreleased.active}
      onClearFilters={() => (unreleased.only = false)}
      onClearSearch={() => search.clear()}
      showSecondaryClearSearch
    />
  {:else if unreleased.active}
    <EmptyState
      icon={Users}
      title="No unreleased artists"
      hint="Unreleased only is active. Show all artists to see your full library."
      action={{ label: 'Show all artists', onclick: () => (unreleased.only = false) }}
    />
  {:else}
    <EmptyState
      icon={Users}
      title={artistsEmptyCopy.title}
      hint={artistsEmptyCopy.hint}
      action={artistsEmptyCopy.action}
      secondaryActions={artistsEmptyCopy.secondaryActions}
    />
  {/if}
{/snippet}

{#if loadError && songCount === 0}
  <LibraryLoadErrorV2
    title="Artists"
    retrying={isLoading}
    onRetry={() => void songsStore.loadSongs()}
  />
{:else}
  <ScrollArea
    bind:viewportRef={gridViewport}
    class="min-h-0 flex-1 max-md:[--mh-subheader-h:calc(8px_+_1.25rem_*_var(--mh-dt,1))]"
  >
    <PageToolbarV2
      title="Artists"
      meta={toolbarMeta}
      metaFrom="lg"
      search={searchField}
      matches={gridMatches}
    >
      {#snippet actions()}
        {@render artistsMenu()}
      {/snippet}
    </PageToolbarV2>

    {#if showArtistShelves}
      <ArtistShelvesV2 bind:inView={artistShelvesInView} />
    {/if}
    {#if !shelvesPending}
      <div class="pb-4 md:px-7 md:py-5">
        <LibraryArtistsGridV2
          groups={filteredArtists}
          hrefFor={artistHref}
          {isLoading}
          portraits={artistPortraits.portraits}
          indexSuppressed={showArtistShelves && artistShelvesInView}
          empty={artistsEmpty}
        />
      </div>
    {:else}
      <div class="pb-4 md:px-7 md:py-5">
        <SkeletonRegion label="Loading artists…" announceChannel="library-artists-loading">
          <LibraryArtistsSkeletonV2 {compact} />
        </SkeletonRegion>
      </div>
    {/if}
  </ScrollArea>
{/if}
