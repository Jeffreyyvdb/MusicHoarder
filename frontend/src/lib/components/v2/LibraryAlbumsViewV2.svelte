<script lang="ts">
  import { untrack } from 'svelte';
  import { page } from '$app/state';
  import { ArrowUpDown, Disc3, Search } from '@lucide/svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { createAsyncResource } from '#lib/async-resource.svelte.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import LibraryAlbumsGridV2 from '#lib/components/v2/LibraryAlbumsGridV2.svelte';
  import YourLibraryV2 from '#lib/components/v2/YourLibraryV2.svelte';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import {
    ALBUM_SORT_OPTIONS,
    buildArtistGroups,
    fetchAlbumCanonicalStatuses,
    fetchAlbums,
    hydrateAlbums,
    isAlbumSortKey,
    sortAlbums,
    type AlbumSortKey,
    type AlbumStatusInfo,
    type AlbumSummary
  } from '#lib/api-client.ts';
  import { parseBrowseFilter, browseFilterLabel } from '#lib/browse-filter.ts';
  import { formatCount } from '#lib/formatters.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import {
    albumHref,
    createEmptyLibraryController,
    createUnreleasedFilter,
    formatSharedBySuffix,
    sessionGet,
    sessionSet,
    useGridScrollRestoration,
    useSongDeepLink,
    useSongsStoreLifecycle
  } from '#lib/library/library-route.svelte.ts';
  import { filterBySearch, indexForSearch, searchTerms } from '#lib/search/match.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  useSongsStoreLifecycle();
  useSongDeepLink({ preserveAlbumContext: () => true });

  const songCount = $derived(songsStore.songs.length);
  const isLoading = $derived(songsStore.isLoading);
  const loadError = $derived(songsStore.error);
  const libraryPending = $derived(!songsStore.loaded && !loadError);
  const isFriend = $derived(!isAdmin(page.data.user));
  const emptyController = createEmptyLibraryController('albums');
  const albumsEmptyCopy = $derived(emptyController.copy);

  // ── URL state ───────────────────────────────────────────────────────────────
  const albumKey = $derived(page.url.searchParams.get('album'));
  const browse = $derived(parseBrowseFilter(page.url.searchParams));
  const artistName = $derived(browse?.artist ? browseFilterLabel(browse) : null);
  const isArtistView = $derived(artistName !== null && !albumKey);
  const isUnifiedLibraryRoot = $derived(
    !albumKey && !isArtistView && !browse && page.url.searchParams.get('view') !== 'source'
  );
  const desktopBack = $derived(
    compact ? undefined : tabMemory.backTarget(page.url, page.data.user)
  );

  function clearBrowseFilter() {
    const url = new URL(page.url.href);
    url.searchParams.delete('year');
    url.searchParams.delete('artist');
    void replaceUrl(url.pathname + url.search);
  }

  let query = $state(untrack(() => sessionGet('mh-lib-search:albums')) ?? '');
  $effect(() => {
    sessionSet('mh-lib-search:albums', query);
  });

  let gridViewport = $state<HTMLElement | null>(null);
  useGridScrollRestoration(() => gridViewport);

  // ── derivations ─────────────────────────────────────────────────────────────
  const builtSongs = $derived(songsStore.builtSongs);
  const unreleased = createUnreleasedFilter();

  // Grouping is the server's, so a card can span two destination folders that disagree about the
  // year or the artist spelling. `allAlbums` stays unscoped: it is the drilldown/deep-link resolver,
  // so an ?album= link must still resolve while a filter is on.
  const allAlbums = $derived(songsStore.albums);

  /**
   * The grid's cards, narrowed by the "Organize by" filter and the unreleased toggle.
   *
   * Narrowing has to happen before grouping, not after: filtering the finished cards would leave a
   * compilation showing its full track count under `?artist=`, where today it shows only that
   * artist's tracks. So a filter means asking the server again — which is a navigation, not a
   * keystroke. With no filter on this is the cached list and costs nothing.
   */
  const albumFilter = $derived({
    artist: browse?.artist ?? null,
    year: browse?.yearUnknown ? 'unknown' : browse?.year != null ? String(browse.year) : null,
    unreleased: unreleased.active
  });
  const isAlbumFilterActive = $derived(
    albumFilter.artist !== null || albumFilter.year !== null || albumFilter.unreleased
  );
  const albumFilterResource = createAsyncResource(
    async (
      key: string,
      requested: { artist: string | null; year: string | null; unreleased: boolean }
    ) => ({
      key,
      dtos: await fetchAlbums(requested)
    }),
    { fallbackError: 'Could not load albums.' }
  );
  const albumFilterKey = $derived(
    isAlbumFilterActive
      ? [albumFilter.artist ?? '', albumFilter.year ?? '', albumFilter.unreleased].join('\u0000')
      : ''
  );
  $effect(() => {
    const key = albumFilterKey;
    if (key === '') {
      albumFilterResource.reset();
      return;
    }
    const requested = untrack(() => ({ ...albumFilter }));
    void albumFilterResource.load(key, requested);
    return () => {
      albumFilterResource.cancel();
    };
  });
  const albumFilterError = $derived(
    albumFilterKey !== '' && (albumFilterResource.isError || albumFilterResource.isRetrying)
  );
  const albumFilterLoading = $derived(
    albumFilterKey !== '' &&
      !albumFilterError &&
      (!albumFilterResource.isReady || albumFilterResource.data?.key !== albumFilterKey)
  );
  const scopedAlbums = $derived(
    !isAlbumFilterActive
      ? allAlbums
      : !albumFilterResource.isReady || albumFilterResource.data?.key !== albumFilterKey
        ? []
        : hydrateAlbums(albumFilterResource.data.dtos, songsStore.songsById)
  );

  // Provider-link status per album (linked / localOnly / pending) for the grid corner badges.
  let albumStatuses = $state<Map<string, AlbumStatusInfo>>(new Map());
  const statusAlbums = $derived(albumKey ? [] : isAlbumFilterActive ? scopedAlbums : allAlbums);
  const albumIdentityKey = $derived(
    statusAlbums.map((a) => `${a.artist}\u0000${a.title}`).join('\u0001')
  );
  $effect(() => {
    if (albumIdentityKey === '' || isFriend) {
      albumStatuses = new Map();
      return;
    }
    const pairs = untrack(() => statusAlbums.map((a) => ({ artist: a.artist, album: a.title })));
    let cancelled = false;
    void fetchAlbumCanonicalStatuses(pairs)
      .then((map) => {
        if (!cancelled) albumStatuses = map;
      })
      .catch(() => {
        // Badges are best-effort; leave them off on error.
      });
    return () => {
      cancelled = true;
    };
  });

  // Grid order. Defaults to recently-added.
  let albumSort = $state<AlbumSortKey>(
    untrack(() => {
      const stored = sessionGet('mh-lib-album-sort');
      return isAlbumSortKey(stored) ? stored : 'recent';
    })
  );
  $effect(() => {
    sessionSet('mh-lib-album-sort', albumSort);
  });

  const albumSearchIndex = $derived(indexForSearch(scopedAlbums, (a) => [a.title, a.artist]));
  const filteredAlbums = $derived.by(() =>
    sortAlbums(filterBySearch(albumSearchIndex, searchTerms(query)), albumSort)
  );

  const openAlbum = $derived.by(() => {
    if (!albumKey) return null;
    const byFolder = (list: AlbumSummary[]) =>
      list.find((a) => a.folderKeys.includes(albumKey)) ?? null;
    const byName = (list: AlbumSummary[]) =>
      list
        .filter((a) => `${a.artist.toLowerCase()}::${a.title.toLowerCase()}` === albumKey)
        .sort((a, b) => b.trackCount - a.trackCount)[0] ?? null;
    return (
      byFolder(filteredAlbums) ??
      byFolder(allAlbums) ??
      byName(filteredAlbums) ??
      byName(allAlbums) ??
      null
    );
  });

  const totalTracks = $derived(unreleased.releaseScoped.length);
  const artistCount = $derived(
    !unreleased.active
      ? songsStore.leadArtistGroups.length
      : buildArtistGroups(unreleased.releaseScoped, { primaryOnly: true }).length
  );
  const enrichedPct = $derived.by(() => {
    if (builtSongs.length === 0) return null;
    return (builtSongs.length / Math.max(1, songCount)) * 100;
  });
  const sharedBySuffix = $derived(formatSharedBySuffix(songsStore.grantors));

  const toolbarMeta = $derived.by(() => {
    if (libraryPending) return null;
    if (compact) {
      const year = browse && !browse.artist ? `${browseFilterLabel(browse)} · ` : '';
      return `${year}${formatCount(filteredAlbums.length, 'album')}${sharedBySuffix}`;
    }
    const enriched =
      !isFriend && enrichedPct != null ? ` · ${enrichedPct.toFixed(1)}% enriched` : '';
    return `${formatCount(totalTracks, 'track')} · ${formatCount(artistCount, 'artist')}${enriched}${sharedBySuffix}`;
  });

  const gridMatches = $derived.by(() => {
    const year = compact && browse && !browse.artist ? ` · ${browseFilterLabel(browse)}` : '';
    const detail = `${year}${sharedBySuffix}`.replace(/^ · /, '');
    return { shown: filteredAlbums.length, total: scopedAlbums.length, detail };
  });
</script>

{#snippet searchField()}
  <SearchField bind:value={query} label="Search albums" />
{/snippet}

{#snippet albumsMenu()}
  <DropdownMenu.Root>
    <DropdownMenu.Trigger>
      {#snippet child({ props })}
        <Button
          {...props}
          variant="ghost"
          size="icon"
          aria-label="Sort and filter"
          title="Sort and filter"
        >
          <ArrowUpDown />
        </Button>
      {/snippet}
    </DropdownMenu.Trigger>
    <DropdownMenu.Content align="end" class="w-64 pointer-coarse:w-72">
      <DropdownMenu.RadioGroup
        value={albumSort}
        onValueChange={(v) => {
          if (isAlbumSortKey(v)) albumSort = v;
        }}
      >
        <DropdownMenu.GroupHeading class="text-muted-foreground px-2 py-1 text-xs font-medium">
          Sort by
        </DropdownMenu.GroupHeading>
        {#each ALBUM_SORT_OPTIONS as option (option.key)}
          <DropdownMenu.RadioItem value={option.key}>{option.label}</DropdownMenu.RadioItem>
        {/each}
      </DropdownMenu.RadioGroup>
      {#if unreleased.canFilter}
        <DropdownMenu.Separator />
        <DropdownMenu.CheckboxItem
          checked={unreleased.only}
          onCheckedChange={(v) => (unreleased.only = v)}
          closeOnSelect={false}
        >
          <span class="flex min-w-0 flex-1 flex-col">
            <span>Unreleased only</span>
            <span class="text-muted-foreground pointer-coarse:text-footnote text-xs"
              >{unreleased.detail}</span
            >
          </span>
          <span class="text-muted-foreground tabular-nums">{unreleased.count.toLocaleString()}</span
          >
        </DropdownMenu.CheckboxItem>
      {/if}
    </DropdownMenu.Content>
  </DropdownMenu.Root>
{/snippet}

{#snippet albumsEmpty()}
  {#if albumFilterError}
    <LoadErrorState
      variant="empty"
      title="Couldn't load albums"
      detail="MusicHoarder couldn't load this view. Try again in a moment."
      retrying={albumFilterResource.isRetrying}
      onRetry={() => void albumFilterResource.retry()}
    />
  {:else if query.trim()}
    <EmptyState
      icon={Search}
      title={`No results for “${query.trim()}”`}
      hint={unreleased.active
        ? 'Nothing matches both the search and the filters.'
        : 'Check the spelling or try another search.'}
      action={unreleased.active
        ? { label: 'Clear filters', onclick: () => (unreleased.only = false) }
        : { label: 'Clear search', onclick: () => (query = '') }}
    />
  {:else if unreleased.active}
    <EmptyState
      icon={Disc3}
      title="No unreleased albums"
      action={{ label: 'Show all albums', onclick: () => (unreleased.only = false) }}
    />
  {:else if browse && allAlbums.length > 0}
    <EmptyState
      icon={Disc3}
      title={browse.yearUnknown
        ? 'No albums without a year'
        : `No albums from ${browseFilterLabel(browse)}`}
      hint="No albums in your library match this year filter."
      action={{ label: 'Clear year filter', onclick: clearBrowseFilter }}
    />
  {:else}
    <EmptyState
      icon={Disc3}
      title={albumsEmptyCopy.title}
      hint={albumsEmptyCopy.hint}
      action={albumsEmptyCopy.action}
      secondaryActions={albumsEmptyCopy.secondaryActions}
    />
  {/if}
{/snippet}

{#if isUnifiedLibraryRoot}
  <YourLibraryV2 />
{:else if loadError && songCount === 0}
  <!-- Nothing loaded at all: the error and Retry, whatever the URL asked for (an album link must
       not read "Album not found" when the library simply failed to load). -->
  <ScrollArea class="min-h-0 flex-1">
    <PageToolbarV2
      title={albumKey ? 'Album' : (artistName ?? 'Albums')}
      back={albumKey || isArtistView ? desktopBack : undefined}
    />
    <LoadErrorState
      variant="empty"
      title="Couldn't load your library"
      detail="MusicHoarder couldn't reach the server. Your library is safe. Try again in a moment."
      retrying={isLoading}
      onRetry={() => void songsStore.loadSongs()}
    />
  </ScrollArea>
{:else if albumKey}
  <!-- Album drilldown: lazily loaded on demand while showing the exact AlbumPage loading state. -->
  <LazyOverlay
    active={Boolean(albumKey)}
    keepMounted={false}
    load={() => import('#lib/components/file-browser/AlbumPage.svelte')}
  >
    {#snippet children(AlbumPageView)}
      <AlbumPageView album={openAlbum} isLoading={isLoading || songCount === 0} />
    {/snippet}
    {#snippet fallback()}
      <ScrollArea class="min-h-0 flex-1">
        <PageToolbarV2 title="Album" largeTitle={false} back={desktopBack} />
        <div
          class="text-muted-foreground text-subheadline flex items-center justify-center p-8 md:text-sm"
        >
          Loading album…
        </div>
      </ScrollArea>
    {/snippet}
    {#snippet error(retry)}
      <ScrollArea class="min-h-0 flex-1">
        <PageToolbarV2 title="Album" largeTitle={false} back={desktopBack} />
        <LoadErrorState
          variant="empty"
          title="Couldn't load album"
          detail="Check your connection and try again."
          onRetry={retry}
        />
      </ScrollArea>
    {/snippet}
  </LazyOverlay>
{:else if isArtistView && artistName}
  <!-- Artist drilldown: lazily loaded on demand while album filter fetches in parallel. -->
  <LazyOverlay
    active={isArtistView && Boolean(artistName)}
    keepMounted={false}
    load={() => import('#lib/components/v2/LibraryArtistDetailV2.svelte')}
  >
    {#snippet children(ArtistDetailView)}
      <ArtistDetailView
        {artistName}
        {scopedAlbums}
        {albumStatuses}
        {albumFilterLoading}
        {albumFilterError}
        albumFilterRetrying={albumFilterResource.isRetrying}
        onRetryAlbumFilter={() => void albumFilterResource.retry()}
        {albumSort}
        onAlbumSortChange={(v) => (albumSort = v)}
        unreleasedOnly={unreleased.only}
        onUnreleasedOnlyChange={(v) => (unreleased.only = v)}
        unreleasedActive={unreleased.active}
        canFilterUnreleased={unreleased.canFilter}
        unreleasedDetail={unreleased.detail}
        unreleasedCount={unreleased.count}
        {isLoading}
        {libraryPending}
      />
    {/snippet}
    {#snippet fallback()}
      <ScrollArea class="min-h-0 flex-1">
        <PageToolbarV2 title={artistName} largeTitle={false} back={desktopBack} />
        <div
          class="text-muted-foreground text-subheadline flex items-center justify-center p-8 md:text-sm"
        >
          Loading artist…
        </div>
      </ScrollArea>
    {/snippet}
    {#snippet error(retry)}
      <ScrollArea class="min-h-0 flex-1">
        <PageToolbarV2 title={artistName} largeTitle={false} back={desktopBack} />
        <LoadErrorState
          variant="empty"
          title="Couldn't load artist"
          detail="Check your connection and try again."
          onRetry={retry}
        />
      </ScrollArea>
    {/snippet}
  </LazyOverlay>
{:else}
  <!-- Albums grid (e.g. ?year= or ?view=source): statically imported for zero chunk hop. -->
  <ScrollArea bind:viewportRef={gridViewport} class="min-h-0 flex-1">
    <PageToolbarV2
      title="Albums"
      meta={toolbarMeta}
      metaFrom="lg"
      search={searchField}
      matches={gridMatches}
    >
      {#snippet actions()}
        {@render albumsMenu()}
      {/snippet}
    </PageToolbarV2>

    <!-- px-3 / md:px-6: each tile carries a 4px focus-ring inset, so the art lands on the same
         16 / 28px margin as the title and search field. -->
    <div class="flex flex-col gap-4 px-3 pt-2 pb-4 md:px-6 md:py-5">
      <LibraryAlbumsGridV2
        albums={filteredAlbums}
        hrefFor={albumHref}
        isLoading={isLoading || albumFilterLoading}
        statuses={albumStatuses}
        menu
        empty={albumsEmpty}
      />
      {#if filteredAlbums.length > 0}
        <div class="text-muted-foreground text-footnote text-center tabular-nums md:text-[11px]">
          {filteredAlbums.length.toLocaleString()} album{filteredAlbums.length === 1 ? '' : 's'}
        </div>
      {/if}
    </div>
  </ScrollArea>
{/if}
