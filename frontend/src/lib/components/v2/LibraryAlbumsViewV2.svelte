<script lang="ts">
  import { untrack } from 'svelte';
  import { page } from '$app/state';
  import { Disc3, ListMusic, X } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { createAsyncResource } from '#lib/async-resource.svelte.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import LibraryAlbumsGridV2 from '#lib/components/v2/LibraryAlbumsGridV2.svelte';
  import LibraryAlbumsMenuV2 from '#lib/components/v2/LibraryAlbumsMenuV2.svelte';
  import LibraryLoadErrorV2 from '#lib/components/v2/LibraryLoadErrorV2.svelte';
  import LibrarySearchEmptyStateV2 from '#lib/components/v2/LibrarySearchEmptyStateV2.svelte';
  import YourLibraryV2 from '#lib/components/v2/YourLibraryV2.svelte';
  import { isAlbumSortKey, sortAlbums, type AlbumSortKey } from '#lib/api/album-order.ts';
  import { fetchAlbumCanonicalStatuses, type AlbumStatusInfo } from '#lib/api/album-status.ts';
  import {
    buildArtistGroups,
    fetchAlbums,
    hydrateAlbums,
    type AlbumSummary,
    type AlbumQuery
  } from '#lib/api/songs.ts';
  import { parseBrowseFilter, browseFilterLabel } from '#lib/browse-filter.ts';
  import { captureFilterRemovalHandoff } from '#lib/focus-handoff.ts';
  import { formatCount } from '#lib/formatters.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { useSearchStatusAnnouncer } from '#lib/hooks/search-status-announcer.svelte.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import {
    albumHref,
    clearBrowseFilter,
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
  const artistName = $derived(browse?.artist ?? null);
  const isArtistView = $derived(artistName !== null && !albumKey);
  const isUnifiedLibraryRoot = $derived(
    !albumKey && !isArtistView && !browse && page.url.searchParams.get('view') !== 'source'
  );
  const desktopBack = $derived(
    compact ? undefined : tabMemory.backTarget(page.url, page.data.user)
  );

  const search = createLibrarySearchQuery('albums');

  let gridViewport = $state<HTMLElement | null>(null);
  useGridScrollRestoration(() => gridViewport);

  // ── derivations ─────────────────────────────────────────────────────────────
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
    genre: browse?.genre ?? null,
    decade: browse?.decadeUnknown ? 'unknown' : browse?.decade != null ? `${browse.decade}s` : null,
    format: browse?.format ?? null,
    unreleased: unreleased.active
  });
  const isAlbumFilterActive = $derived(browse !== null || unreleased.active);
  const albumFilterResource = createAsyncResource(
    async (key: string, requested: AlbumQuery) => ({
      key,
      dtos: await fetchAlbums(requested)
    }),
    { fallbackError: 'Could not load albums.' }
  );
  const albumFilterKey = $derived(
    isAlbumFilterActive
      ? [
          albumFilter.artist ?? '',
          albumFilter.year ?? '',
          albumFilter.genre ?? '',
          albumFilter.decade ?? '',
          albumFilter.format ?? '',
          albumFilter.unreleased
        ].join('\u0000')
      : ''
  );

  type BrowseChipKey = 'genre' | 'decade' | 'format';

  let browseFilterGroupEl = $state<HTMLDivElement | null>(null);
  let browseClearBtn = $state<HTMLElement | null>(null);
  let sortFilterTriggerEl = $state<HTMLElement | null>(null);

  function activeBrowseChipKeys(): BrowseChipKey[] {
    const keys: BrowseChipKey[] = [];
    if (albumFilter.genre) keys.push('genre');
    if (albumFilter.decade) keys.push('decade');
    if (albumFilter.format) keys.push('format');
    return keys;
  }

  function setBrowseParam(key: BrowseChipKey, value: string | null) {
    const handoff =
      value === null
        ? captureFilterRemovalHandoff({
            containers: browseFilterGroupEl,
            keys: activeBrowseChipKeys(),
            removedKey: key,
            resolveChip: (k) =>
              browseFilterGroupEl?.querySelector<HTMLElement>(`[data-browse-chip="${k}"]`),
            fallbacks: [() => browseClearBtn, () => sortFilterTriggerEl]
          })
        : null;
    const url = new URL(page.url.href);
    if (value) url.searchParams.set(key, value);
    else url.searchParams.delete(key);
    const pending = replaceUrl(url.pathname + url.search);
    if (handoff) {
      void handoff.complete(pending);
    } else {
      void pending;
    }
  }

  function handleClearBrowseFilter() {
    const handoff = captureFilterRemovalHandoff({
      containers: browseFilterGroupEl,
      fallbacks: [() => sortFilterTriggerEl]
    });
    void handoff.complete(clearBrowseFilter());
  }

  const matchingTracksHref = $derived.by(() => {
    const params = new URLSearchParams();
    if (albumFilter.artist) params.set('artist', albumFilter.artist);
    if (albumFilter.year) params.set('year', albumFilter.year);
    if (albumFilter.genre) params.set('genre', albumFilter.genre);
    if (albumFilter.decade) params.set('decade', albumFilter.decade);
    if (albumFilter.format) params.set('format', albumFilter.format);
    return `/tracks${params.size > 0 ? `?${params}` : ''}`;
  });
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
  const statusAlbums = $derived(
    isUnifiedLibraryRoot || albumKey ? [] : isAlbumFilterActive ? scopedAlbums : allAlbums
  );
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

  const albumSearchCache = new WeakMap<AlbumSummary, SearchEntry<AlbumSummary>>();
  const filteredAlbums = $derived.by(() =>
    sortAlbums(
      filterRowsBySearch(scopedAlbums, search.value, (a) => [a.title, a.artist], albumSearchCache),
      albumSort
    )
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
  const sharedBySuffix = $derived(formatSharedBySuffix(songsStore.grantors));

  const toolbarMeta = $derived.by(() => {
    if (libraryPending) return null;
    if (compact) {
      const year = browse && !browse.artist ? `${browseFilterLabel(browse)} · ` : '';
      return `${year}${formatCount(filteredAlbums.length, 'album')}${sharedBySuffix}`;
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
    const year = compact && browse && !browse.artist ? ` · ${browseFilterLabel(browse)}` : '';
    const detail = `${year}${sharedBySuffix}`.replace(/^ · /, '');
    return { shown: filteredAlbums.length, total: scopedAlbums.length, detail };
  });

  useSearchStatusAnnouncer({
    channel: 'library-albums-search',
    query: () => search.value,
    shown: () => filteredAlbums.length,
    total: () => scopedAlbums.length,
    singular: 'album',
    plural: 'albums',
    loading: () => libraryPending || albumFilterLoading,
    error: () => Boolean((loadError && songCount === 0) || albumFilterError),
    enabled: () => !isUnifiedLibraryRoot && !albumKey && !isArtistView
  });
</script>

{#snippet searchField()}
  <SearchField bind:value={search.value} label="Search albums" />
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
  {:else if search.value.trim()}
    <LibrarySearchEmptyStateV2
      query={search.value}
      filtersActive={unreleased.active}
      onClearFilters={() => (unreleased.only = false)}
      onClearSearch={() => search.clear()}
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
      title={browse.yearUnknown || browse.decadeUnknown
        ? 'No albums without a year'
        : `No albums matching ${browseFilterLabel(browse)}`}
      hint="No albums in your library match these filters."
      action={{ label: 'Clear filters', onclick: clearBrowseFilter }}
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
  <LibraryLoadErrorV2
    title={albumKey ? 'Album' : (artistName ?? 'Albums')}
    back={albumKey || isArtistView ? desktopBack : undefined}
    retrying={isLoading}
    onRetry={() => void songsStore.loadSongs()}
  />
{:else if albumKey}
  <!-- Album drilldown: lazily loaded on demand while showing the exact AlbumPage loading state. -->
  <LazyOverlay
    active={Boolean(albumKey)}
    keepMounted={false}
    load={() => import('#lib/components/file-browser/AlbumPage.svelte')}
    loadingAnnouncement="Loading album…"
  >
    {#snippet children(AlbumPageView)}
      <AlbumPageView album={openAlbum} isLoading={isLoading || libraryPending} />
    {/snippet}
    {#snippet fallback()}
      <ScrollArea class="min-h-0 flex-1">
        <PageToolbarV2 title="Album" largeTitle={false} back={desktopBack} />
        <div
          role="status"
          aria-live="off"
          class="text-muted-foreground text-subheadline flex items-center justify-center p-8 md:text-sm"
        >
          Loading album…
        </div>
      </ScrollArea>
    {/snippet}
    {#snippet error(retry, info)}
      <ScrollArea class="min-h-0 flex-1">
        <PageToolbarV2 title="Album" largeTitle={false} back={desktopBack} />
        <LoadErrorState
          variant="empty"
          title={info.updateReady ? 'MusicHoarder was updated' : "Couldn't load album"}
          detail={info.updateReady
            ? 'Refresh to open this album.'
            : 'Check your connection and try again.'}
          retryLabel={info.updateReady ? 'Refresh' : 'Retry'}
          onRetry={info.updateReady ? info.reload : retry}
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
    loadingAnnouncement="Loading artist…"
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
          role="status"
          aria-live="off"
          class="text-muted-foreground text-subheadline flex items-center justify-center p-8 md:text-sm"
        >
          Loading artist…
        </div>
      </ScrollArea>
    {/snippet}
    {#snippet error(retry, info)}
      <ScrollArea class="min-h-0 flex-1">
        <PageToolbarV2 title={artistName} largeTitle={false} back={desktopBack} />
        <LoadErrorState
          variant="empty"
          title={info.updateReady ? 'MusicHoarder was updated' : "Couldn't load artist"}
          detail={info.updateReady
            ? 'Refresh to open this artist.'
            : 'Check your connection and try again.'}
          retryLabel={info.updateReady ? 'Refresh' : 'Retry'}
          onRetry={info.updateReady ? info.reload : retry}
        />
      </ScrollArea>
    {/snippet}
  </LazyOverlay>
{:else}
  <!-- Albums grid (e.g. ?year= or ?view=source): statically imported for zero chunk hop. -->
  <ScrollArea bind:viewportRef={gridViewport} class="min-h-0 flex-1">
    <PageToolbarV2
      title={browse && !browse.artist ? browseFilterLabel(browse) : 'Albums'}
      meta={toolbarMeta}
      metaFrom="lg"
      back={desktopBack}
      search={searchField}
      matches={gridMatches}
    >
      {#snippet actions()}
        {#if browse}
          <Button
            variant="ghost"
            size="sm"
            href={matchingTracksHref}
            title="Tracks"
            class="gap-1.5"
          >
            <ListMusic class="size-4" aria-hidden="true" />
            <span class="max-sm:sr-only">Tracks</span>
          </Button>
        {/if}
        <LibraryAlbumsMenuV2
          bind:triggerRef={sortFilterTriggerEl}
          {albumSort}
          onAlbumSortChange={(v) => (albumSort = v)}
          canFilterUnreleased={unreleased.canFilter}
          unreleasedOnly={unreleased.only}
          onUnreleasedOnlyChange={(v) => (unreleased.only = v)}
          unreleasedDetail={unreleased.detail}
          unreleasedCount={unreleased.count}
          formatFilter={albumFilter.format}
          onFormatFilterChange={(v) => setBrowseParam('format', v)}
          genreFilter={albumFilter.genre}
          availableGenres={songsStore.genreGroups}
          onGenreFilterChange={(v) => setBrowseParam('genre', v)}
          decadeFilter={albumFilter.decade}
          availableDecades={songsStore.decadeGroups}
          onDecadeFilterChange={(v) => setBrowseParam('decade', v)}
        />
      {/snippet}
    </PageToolbarV2>

    {#if browse}
      <div
        bind:this={browseFilterGroupEl}
        role="group"
        aria-label="Active browse filters"
        class="flex flex-wrap items-center gap-2 px-4 pt-2 md:px-7"
      >
        {#if albumFilter.genre}
          <button
            type="button"
            data-browse-chip="genre"
            onclick={() => setBrowseParam('genre', null)}
            aria-label="Remove genre filter {albumFilter.genre}"
            class="bg-primary/12 text-primary text-subheadline focus-visible:ring-ring inline-flex h-7 items-center gap-1 rounded-full pr-2 pl-3 font-medium focus-visible:ring-2 focus-visible:outline-hidden"
          >
            {albumFilter.genre}
            <X class="size-3.5" aria-hidden="true" />
          </button>
        {/if}
        {#if albumFilter.decade}
          <button
            type="button"
            data-browse-chip="decade"
            onclick={() => setBrowseParam('decade', null)}
            aria-label="Remove decade filter {albumFilter.decade}"
            class="bg-primary/12 text-primary text-subheadline focus-visible:ring-ring inline-flex h-7 items-center gap-1 rounded-full pr-2 pl-3 font-medium focus-visible:ring-2 focus-visible:outline-hidden"
          >
            {albumFilter.decade === 'unknown' ? 'Unknown' : albumFilter.decade}
            <X class="size-3.5" aria-hidden="true" />
          </button>
        {/if}
        {#if albumFilter.format}
          <button
            type="button"
            data-browse-chip="format"
            onclick={() => setBrowseParam('format', null)}
            aria-label="Remove format filter {albumFilter.format}"
            class="bg-primary/12 text-primary text-subheadline focus-visible:ring-ring inline-flex h-7 items-center gap-1 rounded-full pr-2 pl-3 font-medium focus-visible:ring-2 focus-visible:outline-hidden"
          >
            {albumFilter.format === 'lossless' ? 'Lossless' : 'Lossy'}
            <X class="size-3.5" aria-hidden="true" />
          </button>
        {/if}
        <Button
          bind:ref={browseClearBtn}
          variant="ghost"
          size="sm"
          class="text-primary h-7 px-2"
          onclick={handleClearBrowseFilter}
        >
          Clear
        </Button>
      </div>
    {/if}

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
        <div class="text-muted-foreground text-footnote md:text-nav-xs text-center tabular-nums">
          {filteredAlbums.length.toLocaleString()} album{filteredAlbums.length === 1 ? '' : 's'}
        </div>
      {/if}
    </div>
  </ScrollArea>
{/if}
