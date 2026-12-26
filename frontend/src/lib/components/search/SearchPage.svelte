<script lang="ts">
  import { afterNavigate } from '$app/navigation';
  import { page } from '$app/state';
  import { Clock, Link, Search, X } from '@lucide/svelte';
  import { searchCatalog, toPlayerSong, type CatalogSearchResult } from '#lib/api-client.ts';
  import { trackEvent } from '#lib/analytics/umami.ts';
  import { canRequestMusic, canStreamCatalog } from '#lib/auth/capabilities.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
  import { buildOwnedIndex } from '#lib/catalog-match.ts';
  import { loadCatalog } from '#lib/catalog-page.svelte.ts';
  import { catalogPlayerSong } from '#lib/catalog-song.ts';
  import { warmCatalog } from '#lib/catalog-warm.ts';
  import {
    albumSearchFields,
    getPaletteArtistSummaries,
    indexPaletteArtists,
    paletteSearchCaches,
    playlistSearchFields,
    trackSearchFields
  } from '#lib/components/command-palette-search.ts';
  import SearchHitRow from '#lib/components/search/SearchHitRow.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import { Skeleton } from '#lib/components/ui/skeleton/index.ts';
  import FilterChip from '#lib/components/v2/FilterChip.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { useSongsStoreLifecycle } from '#lib/library/library-route.svelte.ts';
  import { parseLoopingCommand } from '#lib/looping.svelte.ts';
  import { parseMusicLink } from '#lib/music-link.ts';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import { indexForSearch, searchTerms } from '#lib/search/match.ts';
  import { recentSearches } from '#lib/search/recent-searches.svelte.ts';
  import {
    mergeSearchResults,
    parseSearchView,
    SEARCH_VIEWS,
    searchLibrary,
    VIEW_LIMIT,
    type SearchHit,
    type SearchView
  } from '#lib/search/unified-search.ts';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { playerStore, type PlayerSong } from '#lib/stores/player.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { artistOf } from '#lib/track-list-view.svelte.ts';

  // One search over the library and, for everyone but the demo, the catalog behind it. The
  // library answers per keystroke; the catalog is an outside service, so it is asked once the
  // typing pauses.

  const TYPING_PAUSE_MS = 350;
  const MIN_CATALOG_QUERY = 2;
  const VIEW_LABEL: Record<SearchView, string> = {
    all: 'All',
    songs: 'Songs',
    albums: 'Albums',
    artists: 'Artists',
    playlists: 'Playlists'
  };

  const isMobile = new IsMobile();
  const userId = $derived(page.data.user?.id ?? '');
  const canSearchCatalog = $derived(canStreamCatalog(page.data.user));
  const canAdd = $derived(canRequestMusic(page.data.user));

  useSongsStoreLifecycle();
  $effect(() => {
    playlistsStore.revalidate();
  });

  // ── the query ───────────────────────────────────────────────────────────────
  // The URL holds the query the typing settled on, so Back from a result returns to its results.
  const settled = $derived(page.url.searchParams.get('q')?.trim() ?? '');
  const view = $derived(parseSearchView(page.url.searchParams.get('view')));
  let draft = $state(page.url.searchParams.get('q') ?? '');
  /** What this page last put in the URL: a different value there came from outside, such as ⌘K. */
  let written = page.url.searchParams.get('q') ?? '';
  const query = $derived(draft.trim());
  const terms = $derived(searchTerms(query));

  afterNavigate(({ to }) => {
    const arrived = to?.url.searchParams.get('q') ?? '';
    if (arrived === written) return;
    written = arrived;
    draft = arrived;
  });

  function writeUrl(nextQuery: string, nextView: SearchView) {
    const url = new URL(page.url.href);
    if (nextQuery) url.searchParams.set('q', nextQuery);
    else url.searchParams.delete('q');
    if (nextView === 'all') url.searchParams.delete('view');
    else url.searchParams.set('view', nextView);
    written = nextQuery;
    void replaceUrl(url.pathname + url.search);
  }

  /** A `looping:<key>` command holds a secret: it goes into neither the URL nor a catalog search. */
  const mayLeaveDevice = $derived(parseLoopingCommand(query) === null);
  $effect(() => {
    const next = query;
    if (next === settled || !mayLeaveDevice) return;
    const timer = setTimeout(() => writeUrl(next, view), TYPING_PAUSE_MS);
    return () => clearTimeout(timer);
  });

  function clearSearch() {
    draft = '';
    fieldEl?.focus();
  }

  let fieldEl = $state<HTMLInputElement | null>(null);
  $effect(() => {
    // Not on a phone, where focus would bring the keyboard up over the page.
    if (fieldEl && !isMobile.current && !page.url.searchParams.has('q')) fieldEl.focus();
  });

  // ── the library ─────────────────────────────────────────────────────────────
  const builtSongs = $derived(songsStore.builtSongs);
  const indexes = $derived({
    songs: indexForSearch(builtSongs, trackSearchFields, paletteSearchCaches.tracks),
    albums: indexForSearch(songsStore.albums, albumSearchFields, paletteSearchCaches.albums),
    artists: indexPaletteArtists(
      getPaletteArtistSummaries(builtSongs, paletteSearchCaches),
      paletteSearchCaches.artists
    ),
    playlists: indexForSearch(
      playlistsStore.playlists,
      playlistSearchFields,
      paletteSearchCaches.playlists
    )
  });
  const libraryHits = $derived(terms.length > 0 ? searchLibrary(indexes, terms, view) : []);
  const libraryPending = $derived(!songsStore.loaded && !songsStore.error);
  const libraryFailed = $derived(Boolean(songsStore.error) && songsStore.songs.length === 0);

  // ── the catalog ─────────────────────────────────────────────────────────────
  const pastedLink = $derived(parseMusicLink(query));
  const inCatalog = $derived(
    canSearchCatalog &&
      view !== 'playlists' &&
      query.length >= MIN_CATALOG_QUERY &&
      mayLeaveDevice &&
      !pastedLink
  );
  const link = $derived(canAdd ? pastedLink : null);
  const catalogQuery = $derived(
    canSearchCatalog && settled.length >= MIN_CATALOG_QUERY && !parseMusicLink(settled)
      ? settled
      : ''
  );
  const NOTHING: CatalogSearchResult = { artists: [], albums: [], tracks: [] };
  const load = loadCatalog(async (signal) => {
    const asked = catalogQuery;
    return { asked, result: asked ? await searchCatalog(asked, signal) : NOTHING };
  });
  const catalogResult = $derived(
    inCatalog && load.state.status === 'ready' && load.state.data.asked === query
      ? load.state.data.result
      : null
  );
  const catalogError = $derived(
    inCatalog && settled === query && load.state.status === 'error' ? load.state.message : null
  );
  const catalogPending = $derived(inCatalog && !catalogResult && !catalogError);

  $effect(() => {
    if (catalogResult) catalogAdds.remember(catalogResult.tracks);
  });

  const owned = $derived(buildOwnedIndex(builtSongs));
  const results = $derived(
    mergeSearchResults({ library: libraryHits, catalog: catalogResult, owned, terms, view })
  );
  const resultCount = $derived(
    results.library.length + results.catalog.length + (results.top ? 1 : 0)
  );
  const working = $derived(libraryPending || catalogPending);

  // The song most likely to be played next, once the results have been looked at for a moment: each
  // pause in the typing brings new ones, and each song asked for is work for the server.
  const LOOKED_AT_MS = 800;
  const likelyPlay = $derived.by(() => {
    if (results.top?.from === 'library') return null;
    const hit = results.top?.kind === 'song' ? results.top : results.catalog.find(isCatalogSongHit);
    return hit && isCatalogSongHit(hit) ? hit.track.deezerId : null;
  });
  $effect(() => {
    const id = likelyPlay;
    if (!id) return;
    const timer = setTimeout(() => warmCatalog(id), LOOKED_AT_MS);
    return () => clearTimeout(timer);
  });

  $effect(() => {
    if (!query || working || link) return;
    const count = resultCount;
    const timer = setTimeout(() => {
      trackEvent(count > 0 ? 'search-run' : 'search-no-results', { results: count });
      liveAnnouncer.announce(
        count === 0
          ? `No results for “${query}”.`
          : `${count} ${count === 1 ? 'result' : 'results'} for “${query}”.`,
        { politeness: 'polite', channel: 'search' }
      );
    }, 1_000);
    return () => clearTimeout(timer);
  });

  // ── playing ─────────────────────────────────────────────────────────────────
  function isCatalogSongHit(
    hit: SearchHit
  ): hit is Extract<SearchHit, { from: 'catalog'; kind: 'song' }> {
    return hit.from === 'catalog' && hit.kind === 'song';
  }

  function entryOf(hit: SearchHit): PlayerSong | null {
    if (hit.kind !== 'song') return null;
    if (hit.from === 'library') return toPlayerSong(hit.song, artistOf(hit.song));
    return catalogPlayerSong(hit.track);
  }

  /**
   * Plays `hit` and then the other songs from the same place. Library songs never run on into the
   * catalog, where each song has to be found on YouTube first.
   */
  function play(hit: SearchHit) {
    const list: readonly SearchHit[] = hit.from === 'library' ? results.library : results.catalog;
    const all = hit.key === results.top?.key ? [hit, ...list] : list;
    const songs = all.flatMap((other) => {
      const entry = entryOf(other);
      return entry ? [{ key: other.key, entry }] : [];
    });
    void playerStore.startQueue(
      songs.map((song) => song.entry),
      songs.findIndex((song) => song.key === hit.key),
      {
        source: {
          label: `Search: ${query}`,
          href: page.url.pathname + page.url.search,
          shuffleScope: shuffleScopes.library
        }
      }
    );
  }

  const remember = () => {
    if (mayLeaveDevice) recentSearches.remember(userId, query);
  };
  const recent = $derived(recentSearches.of(userId));

  const headingClass = 'text-title-3 px-2 pb-1 md:text-base md:font-semibold';
</script>

{#snippet row(hit: SearchHit, prominent = false)}
  <SearchHitRow
    {hit}
    {prominent}
    compact={isMobile.current}
    {canAdd}
    entry={entryOf(hit)}
    onplay={() => play(hit)}
    onuse={remember}
  />
{/snippet}

{#snippet skeletonRows(count: number)}
  <div aria-hidden="true">
    {#each { length: count } as _, i (i)}
      <div class="flex min-h-14 items-center gap-3 px-2 py-1.5">
        <Skeleton class="size-12 shrink-0 rounded-[6px]" />
        <span class="flex min-w-0 flex-1 flex-col gap-1.5">
          <Skeleton class="h-3.5 w-2/5 rounded-full" />
          <Skeleton class="h-3 w-1/4 rounded-full" />
        </span>
      </div>
    {/each}
  </div>
{/snippet}

<ScrollArea class="min-h-0 flex-1">
  <PageToolbarV2 title="Search" />

  <div class="mx-auto flex w-full max-w-5xl flex-col gap-5 px-3 pt-2 pb-6 md:px-6 md:pt-5">
    <div class="flex flex-col gap-3">
      <SearchField
        bind:ref={fieldEl}
        bind:value={draft}
        label={canSearchCatalog ? 'Search your library and beyond' : 'Search your library'}
        class="md:h-11"
        onkeydown={(event) => {
          if (event.key !== 'Enter' || !query || !mayLeaveDevice) return;
          remember();
          writeUrl(query, view);
          if (isMobile.current) fieldEl?.blur();
        }}
      />
      {#if query}
        <div
          class="no-scrollbar -mx-3 flex gap-2 overflow-x-auto overflow-y-hidden px-3 py-1.5 md:mx-0 md:px-0"
          role="group"
          aria-label="Show"
        >
          {#each SEARCH_VIEWS as option (option)}
            <FilterChip
              pressed={view === option}
              data-ui="Search: View"
              onclick={() => writeUrl(mayLeaveDevice ? query : settled, option)}
            >
              {VIEW_LABEL[option]}
            </FilterChip>
          {/each}
        </div>
      {/if}
    </div>

    {#if !query}
      {#if recent.length > 0}
        <section aria-labelledby="recent-searches">
          <div class="flex items-center justify-between">
            <h2 id="recent-searches" class={headingClass}>Recent searches</h2>
            <Button variant="ghost" onclick={() => recentSearches.clear(userId)}>Clear</Button>
          </div>
          <ul>
            {#each recent as term (term)}
              <li>
                <button
                  type="button"
                  data-ui="Search: Recent search"
                  onclick={() => (draft = term)}
                  class="focus-visible:ring-ring hover:bg-accent active:bg-accent text-body flex min-h-11 w-full items-center gap-3 rounded-lg px-2 text-left focus-visible:ring-2 focus-visible:outline-hidden md:text-sm"
                >
                  <Clock class="text-muted-foreground size-4 shrink-0" aria-hidden="true" />
                  <span class="truncate">{term}</span>
                </button>
              </li>
            {/each}
          </ul>
        </section>
      {:else}
        <EmptyState
          icon={Search}
          title={canSearchCatalog ? 'Find any song' : 'Search your library'}
          hint={canSearchCatalog
            ? 'Search what you have, and what you don’t have yet.'
            : 'Songs, albums, artists and playlists.'}
        />
      {/if}
    {:else if link}
      <EmptyState
        icon={Link}
        title="That’s a link"
        hint="Add the song, album or playlist it points to."
        action={{
          label: 'Add from link',
          icon: Link,
          onclick: () => addLinkDialog.open({ initialUrl: link })
        }}
      />
    {:else}
      {#if libraryFailed}
        <LoadErrorState
          variant="banner"
          title="Couldn’t load your library"
          detail={songsStore.error}
          onRetry={() => songsStore.loadSongs()}
        />
      {/if}

      {#if results.top}
        <section aria-labelledby="top-result">
          <h2 id="top-result" class={headingClass}>Top result</h2>
          {@render row(results.top, true)}
        </section>
      {/if}

      {#if results.library.length > 0 || libraryPending}
        <section aria-labelledby="library-results" aria-busy={libraryPending}>
          <h2 id="library-results" class={headingClass}>In your library</h2>
          {#if libraryPending}
            {@render skeletonRows(4)}
          {:else}
            <ul>
              {#each results.library as hit (hit.key)}
                <li>{@render row(hit)}</li>
              {/each}
            </ul>
            {#if view === 'songs' && libraryHits.length >= VIEW_LIMIT}
              <Button variant="ghost" href="/tracks?q={encodeURIComponent(query)}">
                Show all in My tracks
              </Button>
            {/if}
          {/if}
        </section>
      {/if}

      {#if results.catalog.length > 0 || catalogPending || catalogError}
        <section aria-labelledby="catalog-results" aria-busy={catalogPending}>
          <h2 id="catalog-results" class={headingClass}>From the catalog</h2>
          {#if catalogPending}
            {@render skeletonRows(6)}
          {:else if catalogError}
            <LoadErrorState
              variant="banner"
              title="Couldn’t search beyond your library"
              detail={catalogError}
              onRetry={load.retry}
            />
          {:else}
            <ul>
              {#each results.catalog as hit (hit.key)}
                <li>{@render row(hit)}</li>
              {/each}
            </ul>
          {/if}
        </section>
      {/if}

      {#if resultCount === 0 && !working && !catalogError && !libraryFailed}
        <EmptyState
          icon={Search}
          title="No results for “{query}”"
          hint="Check the spelling, or try fewer words."
          action={view === 'all'
            ? { label: 'Clear search', icon: X, onclick: clearSearch }
            : { label: 'Search everything', onclick: () => writeUrl(query, 'all') }}
        />
      {/if}
    {/if}
  </div>
</ScrollArea>
