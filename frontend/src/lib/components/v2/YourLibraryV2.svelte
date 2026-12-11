<script lang="ts" module>
  // Survive the unmount while an album or artist is open, so Back restores the search and the
  // scroll position. Scroll is kept per URL (the filter is in it): each view has its own place.
  let rememberedQuery = '';
  const rememberedScrollTop = new Map<string, number>();
</script>

<script lang="ts">
  import { untrack } from 'svelte';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import {
    ArrowUpDown,
    Ellipsis,
    ExternalLink,
    FolderOpen,
    Heart,
    LayoutGrid,
    Link,
    List,
    ListPlus,
    Mic2,
    Music2,
    Pin,
    Play,
    Plus,
    Search,
    Shuffle,
    X
  } from '@lucide/svelte';
  import { longpress, type LongPressPoint } from '#lib/actions/long-press.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import { Skeleton } from '#lib/components/ui/skeleton/index.ts';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import PlaylistCover from '#lib/components/v2/PlaylistCover.svelte';
  import PlaylistNameSheet from '#lib/components/v2/PlaylistNameSheet.svelte';
  import { fetchArtistImages, getArtistImageUrl, type ArtistPortrait } from '#lib/api-client.ts';
  import { canRequestMusic, isAdmin } from '#lib/auth/capabilities.ts';
  import { formatCount } from '#lib/formatters.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import {
    availableLibraryFilters,
    isLibrarySort,
    LIBRARY_FILTER_LABELS,
    LIBRARY_SORT_KEYS,
    LIBRARY_SORT_LABELS,
    queryLibraryItems,
    queryLibraryPinned,
    readLibrarySort,
    readLibraryViewMode,
    toggleLibraryFilter,
    writeLibrarySort,
    writeLibraryViewMode,
    type LibraryCollectionItem,
    type LibraryFilter,
    type LibraryPinnedItem,
    type LibrarySort,
    type LibraryViewMode
  } from '#lib/library-feed.ts';
  import {
    hasPlayableLibraryTracks,
    resolveLibraryPlayback,
    type LibraryFeedItem
  } from '#lib/library-playback.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { libraryFeedStore } from '#lib/stores/library-feed.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import { carryBuiltTiles, watchNearViewport } from '#lib/viewport-fill.ts';

  // Unified "Your Library" view at `/library`: pinned Liked Songs & Local Files (admin) above
  // an interleaved collection of playlists, albums, and artists with instant filtering, sorting,
  // and List/Grid switching.

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);
  const user = $derived(page.data.user);
  const admin = $derived(isAdmin(user));
  const canAddFromLink = $derived(canRequestMusic(user));

  // Ensure playlists are loaded alongside the library songs.
  $effect(() => {
    playlistsStore.revalidate();
  });

  // Optional `?filter=` deep-link (e.g. from Home shelf "See all") seeds the active pill once.
  const VALID_FILTERS = new Set<LibraryFilter>([
    'playlists',
    'albums',
    'artists',
    'local',
    'synced'
  ]);
  // The filter lives in ?filter= so Back from an album lands on the same pill.
  const activeFilter = $derived.by<LibraryFilter | null>(() => {
    const raw = page.url.searchParams.get('filter');
    return raw && VALID_FILTERS.has(raw as LibraryFilter) ? (raw as LibraryFilter) : null;
  });
  function setFilter(next: LibraryFilter | null) {
    const url = new URL(page.url.href);
    if (next) url.searchParams.set('filter', next);
    else url.searchParams.delete('filter');
    void replaceUrl(url.pathname + url.search);
  }
  let sort = $state<LibrarySort>(untrack(readLibrarySort));
  let viewMode = $state<LibraryViewMode>(untrack(readLibraryViewMode));
  let query = $state(rememberedQuery);
  $effect(() => {
    rememberedQuery = query;
  });

  let viewport = $state<HTMLElement | null>(null);
  let scrollRestored = false;
  $effect(() => {
    const el = viewport;
    if (!el || isLoading || scrollRestored) return;
    scrollRestored = true;
    el.scrollTop = rememberedScrollTop.get(untrack(() => page.url.search)) ?? 0;
  });
  $effect(() => {
    const el = viewport;
    if (!el) return;
    const save = () => rememberedScrollTop.set(page.url.search, el.scrollTop);
    el.addEventListener('scroll', save, { passive: true });
    return () => el.removeEventListener('scroll', save);
  });
  // A filter switch that lands at the top fires no scroll event, so record that view's position
  // whenever the URL changes too.
  $effect(() => {
    const key = page.url.search;
    const el = viewport;
    if (el && scrollRestored) untrack(() => rememberedScrollTop.set(key, el.scrollTop));
  });
  let searchOpen = $state(false);
  let newPlaylistOpen = $state(false);

  $effect(() => {
    writeLibrarySort(sort);
  });
  $effect(() => {
    writeLibraryViewMode(viewMode);
  });

  // Bulk-fetch artist portraits for the interleaved artist rows/cards.
  let artistPortraits = $state<ReadonlyMap<string, ArtistPortrait>>(new Map());
  const artistLabelsKey = $derived(songsStore.leadArtistGroups.map((g) => g.label).join('\u0001'));
  $effect(() => {
    const key = artistLabelsKey;
    if (key === '') {
      artistPortraits = new Map();
      return;
    }
    let cancelled = false;
    // eslint-disable-next-line local/no-silent-fetch-catch -- artist portraits fall back cleanly to album art / initials
    void fetchArtistImages(key.split('\u0001'))
      .then((map) => {
        if (!cancelled) artistPortraits = map;
      })
      .catch(() => {});
    return () => {
      cancelled = true;
    };
  });

  function artistPortraitFor(label: string): string {
    return artistPortraits.get(label)?.url ?? getArtistImageUrl(label);
  }

  const feed = $derived(libraryFeedStore.feedFor(admin));

  const filterPills = $derived(
    availableLibraryFilters({ isAdmin: admin, hasSynced: feed.hasSynced })
  );

  // If the active filter is no longer available (e.g. non-admin deep-linking `?filter=local`), drop it.
  const effectiveFilter = $derived(
    activeFilter && filterPills.includes(activeFilter) ? activeFilter : null
  );

  const queriedPinned = $derived(
    queryLibraryPinned(feed.pinned, {
      filter: effectiveFilter,
      query
    })
  );
  const queriedItems = $derived(
    queryLibraryItems(feed.items, {
      filter: effectiveFilter,
      sort,
      query
    })
  );
  const queriedTotalCount = $derived(queriedPinned.length + queriedItems.length);

  // Defer heavy item subtrees (Cover/PlaylistCover, long-press gesture listeners, hover Play and
  // overflow buttons, and artistPortraitFor reactivity) until an item is within two screens of the
  // viewport or takes focus. Every item keeps its link, title, subtitle, and art placeholder box so
  // scroll height, scroll restoration, find-in-page, and keyboard navigation stay unchanged.
  const FIRST_FILL = $derived(compact ? 20 : viewMode === 'grid' ? 36 : 24);
  let itemsContainer = $state<HTMLElement | null>(null);
  let builtKeys = $state.raw<ReadonlySet<string>>(
    carryBuiltTiles(
      new Set(),
      untrack(() => queriedItems),
      untrack(() => FIRST_FILL),
      (item) => item.id
    )
  );
  $effect(() => {
    const container = itemsContainer;
    const list = queriedItems;
    const firstFill = FIRST_FILL;
    // Before the container check: a list that emptied has no container, and must still be forgotten.
    untrack(() => (builtKeys = carryBuiltTiles(builtKeys, list, firstFill, (item) => item.id)));
    if (!container) return;
    // A new watcher per list or view-mode switch: a changed list or switched container can hold
    // items that did not exist a moment ago.
    const watcher = watchNearViewport(container, {
      attribute: 'data-library-key',
      onnear: (keys) =>
        untrack(() => {
          const fresh = keys.filter((key) => !builtKeys.has(key));
          if (fresh.length > 0) builtKeys = new Set([...builtKeys, ...fresh]);
        })
    });
    return () => watcher.destroy();
  });

  const isLoading = $derived(songsStore.isLoading && !songsStore.loaded);
  const loadError = $derived(songsStore.error && songsStore.songs.length === 0);
  const totalUnfiltered = $derived(feed.pinned.length + feed.items.length);

  const toolbarMeta = $derived.by(() => {
    if (isLoading) return null;
    if (songsStore.albums.length === 0 && playlistsStore.playlists.length === 0) return null;
    const parts = [
      playlistsStore.playlists.length > 0
        ? formatCount(playlistsStore.playlists.length, 'playlist')
        : null,
      songsStore.albums.length > 0 ? formatCount(songsStore.albums.length, 'album') : null,
      songsStore.leadArtistGroups.length > 0
        ? formatCount(songsStore.leadArtistGroups.length, 'artist')
        : null
    ].filter(Boolean);
    return parts.join(' · ') || null;
  });

  function handleFilterClick(pill: LibraryFilter) {
    setFilter(toggleLibraryFilter(effectiveFilter, pill));
  }

  function toggleViewMode() {
    viewMode = viewMode === 'list' ? 'grid' : 'list';
  }

  function toggleSearch() {
    if (searchOpen) {
      query = '';
      searchOpen = false;
    } else {
      searchOpen = true;
    }
  }

  async function createPlaylist(name: string) {
    const playlist = await playlistsStore.create(name);
    void goto(`/playlists/${playlist.id}`);
  }

  // ── quick-play & shared context menu ───────────────────────────────────────
  function isPlayable(item: LibraryFeedItem): boolean {
    return hasPlayableLibraryTracks(item, {
      trackListSongs: songsStore.trackListSongs,
      songsById: songsStore.songsById,
      builtSongs: songsStore.builtSongs
    });
  }

  // Play and Shuffle never pause. Play follows the collection's remembered Shuffle;
  // Shuffle plays it shuffled (which turns that scope's shuffle on).
  function playItem(item: LibraryFeedItem, shuffled?: boolean) {
    const resolved = resolveLibraryPlayback(item, {
      trackListSongs: songsStore.trackListSongs,
      songsById: songsStore.songsById,
      builtSongs: songsStore.builtSongs,
      likedAtOf: (song) => songsStore.likedAtOf(song)
    });
    if (resolved.songs.length === 0) return;
    void playerStore.startQueue(resolved.songs, 0, {
      shuffle: shuffled ?? playerStore.shuffleFor(resolved.shuffleScope),
      source: resolved.source
    });
  }

  let menuItem = $state<LibraryFeedItem | null>(null);
  let menuOpen = $state(false);
  let menuPoint = $state<LongPressPoint>({ x: 0, y: 0 });
  const menuAnchor = $derived.by(() => {
    const { x, y } = menuPoint;
    return { getBoundingClientRect: () => new DOMRect(x, y, 0, 0) };
  });
  const menuPlayable = $derived(menuItem ? isPlayable(menuItem) : false);

  // The originating row or card link so focus returns there when the menu closes.
  let menuReturnTarget: HTMLElement | null = null;

  function openMenu(item: LibraryFeedItem, point: LongPressPoint, target: HTMLElement | null) {
    menuItem = item;
    menuPoint = point;
    menuReturnTarget = target;
    menuOpen = true;
  }

  /** The row or card link under a long-press point (the hold is on its inner box). */
  function itemLinkOf(point: LongPressPoint): HTMLElement | null {
    const el = document.elementFromPoint(point.x, point.y);
    return (
      el?.closest<HTMLElement>('a[href]') ??
      el?.closest<HTMLElement>('[data-library-item]')?.querySelector<HTMLElement>('a[href]') ??
      null
    );
  }

  function onItemContextMenu(e: MouseEvent, item: LibraryFeedItem) {
    e.preventDefault();
    const wrapper = e.currentTarget as HTMLElement;
    const link = wrapper.querySelector<HTMLElement>('a[href]') ?? wrapper;
    // The keyboard's Menu key (or Shift+F10) sends a contextmenu with no pointer position: open it
    // under the originating row or card link instead of at the corner of the window.
    if (e.clientX === 0 && e.clientY === 0) {
      const r = link.getBoundingClientRect();
      openMenu(item, { x: r.left + 8, y: r.top + Math.min(r.height, r.width) }, link);
      return;
    }
    openMenu(item, { x: e.clientX, y: e.clientY }, link);
  }

  function openMenuFromButton(e: MouseEvent, item: LibraryFeedItem) {
    const button = e.currentTarget as HTMLElement;
    const rect = button.getBoundingClientRect();
    const link =
      button.closest<HTMLElement>('[data-library-item]')?.querySelector<HTMLElement>('a[href]') ??
      button;
    openMenu(item, { x: rect.left, y: rect.bottom }, link);
  }
</script>

{#snippet searchField()}
  <SearchField bind:value={query} label="Search in Your Library" />
{/snippet}

{#snippet createMenu()}
  {#if canAddFromLink}
    <DropdownMenu.Root>
      <DropdownMenu.Trigger>
        {#snippet child({ props })}
          <Button
            {...props}
            variant="ghost"
            size="icon"
            aria-label="Create playlist or add music"
            title="Create playlist or add music"
          >
            <Plus />
          </Button>
        {/snippet}
      </DropdownMenu.Trigger>
      <DropdownMenu.Content align="end" class="w-56">
        <DropdownMenu.Item onSelect={() => (newPlaylistOpen = true)}>
          <ListPlus /> New playlist
        </DropdownMenu.Item>
        <DropdownMenu.Item onSelect={() => addLinkDialog.open()}>
          <Link /> Add from link
        </DropdownMenu.Item>
      </DropdownMenu.Content>
    </DropdownMenu.Root>
  {:else}
    <Button
      variant="ghost"
      size="icon"
      aria-label="New playlist"
      title="New playlist"
      onclick={() => (newPlaylistOpen = true)}
    >
      <Plus />
    </Button>
  {/if}
{/snippet}

{#snippet pinnedArt(
  item: LibraryPinnedItem,
  sizeClass: string,
  iconClass: string,
  roundedClass: string
)}
  {#if item.kind === 'pinned-liked'}
    <div
      aria-hidden="true"
      class={cn(
        'grid shrink-0 place-items-center bg-linear-to-br from-emerald-400 via-[#2fbd55] to-emerald-900 text-white shadow-sm',
        sizeClass,
        roundedClass
      )}
    >
      <Heart class={iconClass} fill="currentColor" />
    </div>
  {:else}
    <div
      aria-hidden="true"
      class={cn(
        'border-border grid shrink-0 place-items-center border bg-linear-to-br from-zinc-700 via-zinc-800 to-zinc-950 text-[#2fbd55] shadow-sm',
        sizeClass,
        roundedClass
      )}
    >
      <FolderOpen class={iconClass} />
    </div>
  {/if}
{/snippet}

{#snippet collectionArt(item: LibraryCollectionItem, mode: LibraryViewMode)}
  {@const size = mode === 'list' ? 56 : 180}
  {@const corner = mode === 'list' ? 6 : 8}
  {#if item.kind === 'playlist'}
    <PlaylistCover
      playlist={item.playlist}
      {size}
      {corner}
      dprCap={mode === 'list' ? 3 : 2}
      class={mode === 'grid'
        ? 'aspect-square h-auto! w-full! shadow-[0_2px_10px_rgba(0,0,0,0.12)] dark:shadow-[0_4px_14px_rgba(0,0,0,0.5)]'
        : 'shrink-0'}
    />
  {:else if item.kind === 'spotify-liked'}
    <div
      aria-hidden="true"
      class={cn(
        'grid shrink-0 place-items-center bg-linear-to-br from-teal-500 via-emerald-600 to-emerald-950 text-white shadow-sm',
        mode === 'list' ? 'size-14 rounded-[6px]' : 'aspect-square w-full rounded-[8px]'
      )}
    >
      <Music2 class={mode === 'list' ? 'size-6' : 'size-12'} />
    </div>
  {:else if item.kind === 'album'}
    <Cover
      artist={item.album.artist}
      title={item.album.title}
      coverUrl={item.album.coverUrl}
      {size}
      {corner}
      dprCap={mode === 'list' ? 3 : 2}
      class={mode === 'grid'
        ? 'aspect-square h-auto! w-full! shadow-[0_2px_10px_rgba(0,0,0,0.12)] dark:shadow-[0_4px_14px_rgba(0,0,0,0.5)]'
        : 'shrink-0'}
    />
  {:else}
    <Cover
      artist={item.artist.coverArtist}
      title={item.artist.coverTitle}
      coverUrl={artistPortraitFor(item.artist.label)}
      fallbackUrl={item.artist.coverUrl}
      {size}
      corner={mode === 'list' ? 28 : 90}
      dprCap={mode === 'list' ? 3 : 2}
      class={cn(
        'rounded-full!',
        mode === 'grid'
          ? 'aspect-square h-auto! w-full! shadow-[0_2px_10px_rgba(0,0,0,0.15)]'
          : 'shrink-0'
      )}
    />
  {/if}
{/snippet}

{#snippet filterStrip()}
  {#if effectiveFilter}
    <button
      type="button"
      onclick={() => setFilter(null)}
      aria-label="Clear filter"
      class="bg-secondary text-foreground hover:bg-secondary-hover focus-visible:ring-ring grid size-8 shrink-0 place-items-center rounded-full transition-transform duration-150 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.94]"
    >
      <X class="size-4" aria-hidden="true" />
    </button>
  {/if}
  {#each filterPills as pill (pill)}
    {@const active = effectiveFilter === pill}
    <button
      type="button"
      aria-pressed={active}
      onclick={() => handleFilterClick(pill)}
      class={cn(
        'text-nav-sm focus-visible:ring-ring relative flex h-8 shrink-0 items-center rounded-full px-3.5 font-medium whitespace-nowrap transition-colors duration-150 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97]',
        'after:absolute after:inset-x-0 after:-inset-y-1.5',
        active
          ? 'bg-primary text-primary-foreground font-semibold'
          : 'bg-secondary text-foreground hover:bg-secondary-hover'
      )}
    >
      {LIBRARY_FILTER_LABELS[pill]}
    </button>
  {/each}
{/snippet}

<ScrollArea bind:viewportRef={viewport} class="min-h-0 flex-1">
  <PageToolbarV2
    title="Your Library"
    meta={toolbarMeta}
    metaFrom="lg"
    search={!compact || searchOpen ? searchField : undefined}
    matches={{ shown: queriedTotalCount, total: totalUnfiltered }}
    filters={filterStrip}
  >
    {#snippet actions()}
      {#if compact}
        <Button
          variant="ghost"
          size="icon"
          aria-label={searchOpen ? 'Close search' : 'Search library'}
          aria-pressed={searchOpen}
          onclick={toggleSearch}
        >
          {#if searchOpen}
            <X />
          {:else}
            <Search />
          {/if}
        </Button>
      {/if}
      {@render createMenu()}
    {/snippet}
  </PageToolbarV2>

  <div class="mx-auto flex w-full max-w-[1400px] flex-col gap-3 px-4 pt-1 pb-6 md:px-7 md:pt-3">
    <!-- Sort + List/Grid toggle bar -->
    <div class="flex items-center justify-between gap-3">
      <DropdownMenu.Root>
        <DropdownMenu.Trigger>
          {#snippet child({ props })}
            <button
              {...props}
              type="button"
              class="text-muted-foreground hover:text-foreground focus-visible:ring-ring -ml-1.5 flex h-9 items-center gap-1.5 rounded-full px-2 text-xs font-medium transition-colors focus-visible:ring-2 focus-visible:outline-hidden md:text-[13px]"
            >
              <ArrowUpDown class="size-3.5 shrink-0" aria-hidden="true" />
              <span>{LIBRARY_SORT_LABELS[sort]}</span>
            </button>
          {/snippet}
        </DropdownMenu.Trigger>
        <DropdownMenu.Content align="start" class="w-48">
          <DropdownMenu.RadioGroup
            value={sort}
            onValueChange={(v) => {
              if (isLibrarySort(v)) sort = v;
            }}
          >
            <DropdownMenu.GroupHeading class="text-muted-foreground px-2 py-1 text-xs font-medium">
              Sort by
            </DropdownMenu.GroupHeading>
            {#each LIBRARY_SORT_KEYS as key (key)}
              <DropdownMenu.RadioItem value={key}>{LIBRARY_SORT_LABELS[key]}</DropdownMenu.RadioItem
              >
            {/each}
          </DropdownMenu.RadioGroup>
        </DropdownMenu.Content>
      </DropdownMenu.Root>

      <button
        type="button"
        data-mh-library-view-toggle=""
        onclick={toggleViewMode}
        aria-label={viewMode === 'list' ? 'Switch to grid view' : 'Switch to list view'}
        title={viewMode === 'list' ? 'Grid view' : 'List view'}
        class="text-muted-foreground hover:text-foreground hover:bg-accent focus-visible:ring-ring -mr-1.5 grid size-9 place-items-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
      >
        {#if viewMode === 'list'}
          <LayoutGrid class="size-4" aria-hidden="true" />
        {:else}
          <List class="size-4" aria-hidden="true" />
        {/if}
      </button>
    </div>

    {#if !loadError && playlistsStore.error && !playlistsStore.hasLoaded}
      <div
        role="alert"
        class="bg-muted mb-3 flex items-center justify-between gap-3 rounded-xl px-4 py-3"
      >
        <p class="text-destructive-text text-subheadline md:text-sm">
          Couldn't load your playlists. {playlistsStore.error}
        </p>
        <Button
          variant="gray"
          class="shrink-0 rounded-full"
          onclick={() => void playlistsStore.load()}>Retry</Button
        >
      </div>
    {/if}

    {#if loadError}
      <LoadErrorState
        variant="empty"
        title="Couldn't load your library"
        detail="MusicHoarder couldn't reach the server. Your library is safe. Try again in a moment."
        retrying={songsStore.isLoading}
        onRetry={() => void songsStore.loadSongs()}
      />
    {:else if isLoading}
      <div class="flex flex-col gap-3" role="status" aria-busy="true">
        <span class="sr-only">Loading library</span>
        {#each { length: 8 } as _, i (i)}
          <div class="flex items-center gap-3.5 py-1" aria-hidden="true">
            <Skeleton class="size-14 shrink-0 rounded-[6px]" />
            <div class="flex min-w-0 flex-1 flex-col gap-2">
              <Skeleton class="h-4 w-2/5 rounded-full" />
              <Skeleton class="h-3 w-1/3 rounded-full" />
            </div>
          </div>
        {/each}
      </div>
    {:else if queriedTotalCount === 0}
      {#if query.trim()}
        <EmptyState
          icon={Search}
          title={`No results for “${query.trim()}”`}
          hint={effectiveFilter
            ? 'Nothing matches both the search and the active filter.'
            : 'Check the spelling or try another search.'}
          action={effectiveFilter
            ? { label: 'Clear filter', onclick: () => setFilter(null) }
            : { label: 'Clear search', onclick: () => (query = '') }}
        />
      {:else if effectiveFilter}
        <EmptyState
          icon={LayoutGrid}
          title={`No ${LIBRARY_FILTER_LABELS[effectiveFilter].toLowerCase()} yet`}
          hint="Try another filter or show everything in Your Library."
          action={{ label: 'Show all', onclick: () => setFilter(null) }}
        />
      {:else}
        <EmptyState
          icon={LayoutGrid}
          title="Your Library is empty"
          hint="Create a playlist or add music to start building your collection."
          action={{ label: 'New playlist', onclick: () => (newPlaylistOpen = true) }}
        />
      {/if}
    {:else if viewMode === 'list'}
      <ul bind:this={itemsContainer} class="-mx-2 flex flex-col">
        {#each queriedPinned as item (item.id)}
          {@const playable = isPlayable(item)}
          <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
          <li
            data-library-item=""
            oncontextmenu={(e) => onItemContextMenu(e, item)}
            class="group hover:bg-accent active:bg-accent relative flex items-center rounded-xl transition-colors"
          >
            <a
              href={item.href}
              class="focus-visible:ring-ring flex min-w-0 flex-1 items-center gap-3.5 rounded-xl py-2 pr-1 pl-2 focus-visible:ring-2 focus-visible:outline-hidden"
            >
              <div
                class="flex min-w-0 flex-1 items-center gap-3.5"
                use:longpress={{ onlongpress: (p) => openMenu(item, p, itemLinkOf(p)) }}
              >
                {@render pinnedArt(item, 'size-14', 'size-6', 'rounded-[6px]')}
                <div class="min-w-0 flex-1">
                  <p class="text-body truncate font-semibold md:text-[15px]">{item.title}</p>
                  <div class="mt-0.5 flex flex-wrap items-center gap-1.5">
                    <Pin class="text-primary size-3 shrink-0 -rotate-45" aria-hidden="true" />
                    <span class="text-footnote text-muted-foreground truncate md:text-[13px]">
                      {item.subtitle}
                    </span>
                    {#if item.kind === 'pinned-local' && item.needsReviewCount > 0}
                      <span
                        class="bg-warning/15 text-warning-text text-caption-2 inline-flex items-center rounded-full px-2 py-0.5 font-semibold tabular-nums"
                      >
                        {item.needsReviewCount} review
                      </span>
                    {/if}
                  </div>
                </div>
              </div>
            </a>
            {#if playable}
              <button
                type="button"
                aria-label={`Play ${item.title}`}
                onclick={() => playItem(item)}
                class="focus-visible:ring-ring absolute top-2 left-2 z-10 grid size-14 place-items-center rounded-[6px] bg-black/55 text-white opacity-0 transition-opacity duration-150 group-focus-within:opacity-100 group-hover:opacity-100 focus-visible:opacity-100 focus-visible:ring-2 focus-visible:outline-hidden pointer-coarse:hidden"
              >
                <span
                  class="bg-primary text-primary-foreground grid size-8 place-items-center rounded-full shadow-md"
                >
                  <Play class="size-3.5 translate-x-px" fill="currentColor" aria-hidden="true" />
                </span>
              </button>
            {/if}
            <button
              type="button"
              aria-label={`More actions for ${item.title}`}
              aria-haspopup="menu"
              aria-expanded={menuOpen && menuItem?.id === item.id}
              onclick={(e) => openMenuFromButton(e, item)}
              class="text-muted-foreground hover:text-foreground hover:bg-secondary focus-visible:ring-ring relative z-10 mr-1 grid size-9 shrink-0 place-items-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
            >
              <Ellipsis class="size-4" aria-hidden="true" />
            </button>
          </li>
        {/each}

        {#each queriedItems as item, i (item.id)}
          {@const built = i < FIRST_FILL || builtKeys.has(item.id)}
          {@const deferred = i >= FIRST_FILL}
          <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
          <li
            data-library-item=""
            data-library-key={item.id}
            oncontextmenu={(e) => onItemContextMenu(e, item)}
            class={cn(
              'group hover:bg-accent active:bg-accent relative flex items-center rounded-xl transition-colors',
              deferred && 'mh-deferred-row'
            )}
          >
            <a
              href={item.href}
              class="focus-visible:ring-ring flex min-w-0 flex-1 items-center gap-3.5 rounded-xl py-2 pr-1 pl-2 focus-visible:ring-2 focus-visible:outline-hidden"
            >
              {#if built}
                <div
                  class="flex min-w-0 flex-1 items-center gap-3.5"
                  use:longpress={{ onlongpress: (p) => openMenu(item, p, itemLinkOf(p)) }}
                >
                  {@render collectionArt(item, 'list')}
                  <div class="min-w-0 flex-1">
                    <p class="text-body truncate font-medium md:text-[15px]">{item.title}</p>
                    <p class="text-footnote text-muted-foreground mt-0.5 truncate md:text-[13px]">
                      {item.subtitle}
                    </p>
                  </div>
                </div>
              {:else}
                <div class="flex min-w-0 flex-1 items-center gap-3.5">
                  <div
                    aria-hidden="true"
                    class={cn(
                      'bg-muted size-14 shrink-0',
                      item.kind === 'artist' ? 'rounded-full' : 'rounded-[6px]'
                    )}
                  ></div>
                  <div class="min-w-0 flex-1">
                    <p class="text-body truncate font-medium md:text-[15px]">{item.title}</p>
                    <p class="text-footnote text-muted-foreground mt-0.5 truncate md:text-[13px]">
                      {item.subtitle}
                    </p>
                  </div>
                </div>
              {/if}
            </a>
            {#if built && isPlayable(item)}
              <button
                type="button"
                aria-label={`Play ${item.title}`}
                onclick={() => playItem(item)}
                class={cn(
                  'focus-visible:ring-ring absolute top-2 left-2 z-10 grid size-14 place-items-center bg-black/55 text-white opacity-0 transition-opacity duration-150 group-focus-within:opacity-100 group-hover:opacity-100 focus-visible:opacity-100 focus-visible:ring-2 focus-visible:outline-hidden pointer-coarse:hidden',
                  item.kind === 'artist' ? 'rounded-full' : 'rounded-[6px]'
                )}
              >
                <span
                  class="bg-primary text-primary-foreground grid size-8 place-items-center rounded-full shadow-md"
                >
                  <Play class="size-3.5 translate-x-px" fill="currentColor" aria-hidden="true" />
                </span>
              </button>
            {/if}
            {#if built}
              <button
                type="button"
                aria-label={`More actions for ${item.title}`}
                aria-haspopup="menu"
                aria-expanded={menuOpen && menuItem?.id === item.id}
                onclick={(e) => openMenuFromButton(e, item)}
                class="text-muted-foreground hover:text-foreground hover:bg-secondary focus-visible:ring-ring relative z-10 mr-1 grid size-9 shrink-0 place-items-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
              >
                <Ellipsis class="size-4" aria-hidden="true" />
              </button>
            {/if}
          </li>
        {/each}
      </ul>
    {:else}
      <div
        bind:this={itemsContainer}
        class="-mx-1 grid grid-cols-2 gap-x-3 gap-y-5 sm:grid-cols-3 md:grid-cols-4 md:gap-x-4 md:gap-y-6 lg:grid-cols-5 xl:grid-cols-6"
      >
        {#each queriedPinned as item (item.id)}
          {@const playable = isPlayable(item)}
          <!-- svelte-ignore a11y_no_static_element_interactions -->
          <div
            data-library-item=""
            oncontextmenu={(e) => onItemContextMenu(e, item)}
            class="group relative flex flex-col rounded-xl p-1 transition-transform hover:-translate-y-0.5"
          >
            <a
              href={item.href}
              class="focus-visible:ring-ring flex flex-col rounded-xl after:absolute after:inset-0 after:content-[''] focus-visible:ring-2 focus-visible:ring-offset-2 focus-visible:outline-hidden"
            >
              <div
                class="flex flex-col gap-2"
                use:longpress={{ onlongpress: (p) => openMenu(item, p, itemLinkOf(p)) }}
              >
                <div class="relative">
                  {@render pinnedArt(item, 'aspect-square w-full', 'size-12', 'rounded-[8px]')}
                  {#if item.kind === 'pinned-local' && item.needsReviewCount > 0}
                    <span
                      class="bg-warning text-caption-2 absolute right-2 bottom-2 inline-flex items-center rounded-full px-2 py-0.5 font-semibold text-black tabular-nums shadow-sm"
                    >
                      {item.needsReviewCount} review
                    </span>
                  {/if}
                </div>
                <div class="min-w-0 px-0.5">
                  <p class="text-subheadline truncate font-semibold md:text-[13px]">{item.title}</p>
                  <p
                    class="text-footnote text-muted-foreground mt-0.5 flex items-center gap-1 truncate md:text-[12px]"
                  >
                    <Pin class="text-primary size-3 shrink-0 -rotate-45" aria-hidden="true" />
                    <span class="truncate">{item.subtitle}</span>
                  </p>
                </div>
              </div>
            </a>
            {#if playable}
              <div class="pointer-events-none absolute inset-x-1 top-1 aspect-square">
                <button
                  type="button"
                  aria-label={`Play ${item.title}`}
                  onclick={() => playItem(item)}
                  class="bg-primary text-primary-foreground focus-visible:ring-ring pointer-events-auto absolute right-2 bottom-2 z-10 grid size-9 translate-y-1 place-items-center rounded-full opacity-0 shadow-md transition-[opacity,transform] duration-150 ease-out group-focus-within:opacity-100 group-hover:translate-y-0 group-hover:opacity-100 focus-visible:translate-y-0 focus-visible:opacity-100 focus-visible:ring-2 focus-visible:ring-offset-2 focus-visible:outline-hidden pointer-coarse:hidden"
                >
                  <Play class="size-4 translate-x-px" fill="currentColor" aria-hidden="true" />
                </button>
              </div>
            {/if}
          </div>
        {/each}

        {#each queriedItems as item, i (item.id)}
          {@const built = i < FIRST_FILL || builtKeys.has(item.id)}
          {@const deferred = i >= FIRST_FILL}
          <!-- svelte-ignore a11y_no_static_element_interactions -->
          <div
            data-library-item=""
            data-library-key={item.id}
            oncontextmenu={(e) => onItemContextMenu(e, item)}
            class={cn(
              'group relative flex flex-col rounded-xl p-1 transition-transform hover:-translate-y-0.5',
              deferred && 'mh-deferred-tile'
            )}
          >
            <a
              href={item.href}
              class="focus-visible:ring-ring flex flex-col rounded-xl after:absolute after:inset-0 after:content-[''] focus-visible:ring-2 focus-visible:ring-offset-2 focus-visible:outline-hidden"
            >
              {#if built}
                <div
                  class="flex flex-col gap-2"
                  use:longpress={{ onlongpress: (p) => openMenu(item, p, itemLinkOf(p)) }}
                >
                  {@render collectionArt(item, 'grid')}
                  <div class={cn('min-w-0 px-0.5', item.kind === 'artist' && 'text-center')}>
                    <p class="text-subheadline truncate font-semibold md:text-[13px]">
                      {item.title}
                    </p>
                    <p class="text-footnote text-muted-foreground mt-0.5 truncate md:text-[12px]">
                      {item.subtitle}
                    </p>
                  </div>
                </div>
              {:else}
                <div class="flex flex-col gap-2">
                  <div
                    aria-hidden="true"
                    class={cn(
                      'bg-muted aspect-square w-full',
                      item.kind === 'artist' ? 'rounded-full' : 'rounded-[8px]'
                    )}
                  ></div>
                  <div class={cn('min-w-0 px-0.5', item.kind === 'artist' && 'text-center')}>
                    <p class="text-subheadline truncate font-semibold md:text-[13px]">
                      {item.title}
                    </p>
                    <p class="text-footnote text-muted-foreground mt-0.5 truncate md:text-[12px]">
                      {item.subtitle}
                    </p>
                  </div>
                </div>
              {/if}
            </a>
            {#if built && isPlayable(item)}
              <div class="pointer-events-none absolute inset-x-1 top-1 aspect-square">
                <button
                  type="button"
                  aria-label={`Play ${item.title}`}
                  onclick={() => playItem(item)}
                  class="bg-primary text-primary-foreground focus-visible:ring-ring pointer-events-auto absolute right-2 bottom-2 z-10 grid size-9 translate-y-1 place-items-center rounded-full opacity-0 shadow-md transition-[opacity,transform] duration-150 ease-out group-focus-within:opacity-100 group-hover:translate-y-0 group-hover:opacity-100 focus-visible:translate-y-0 focus-visible:opacity-100 focus-visible:ring-2 focus-visible:ring-offset-2 focus-visible:outline-hidden pointer-coarse:hidden"
                >
                  <Play class="size-4 translate-x-px" fill="currentColor" aria-hidden="true" />
                </button>
              </div>
            {/if}
          </div>
        {/each}
      </div>
    {/if}
  </div>
</ScrollArea>

<DropdownMenu.Root bind:open={menuOpen}>
  <!-- Anchored to pointer, long-press, focus target, or overflow button; never a tap target. -->
  <DropdownMenu.Trigger>
    {#snippet child({ props })}
      <span {...props} tabindex="-1" aria-hidden="true" class="sr-only"></span>
    {/snippet}
  </DropdownMenu.Trigger>
  <DropdownMenu.Content
    customAnchor={menuAnchor}
    side="bottom"
    align="start"
    class="w-60 pointer-coarse:w-72"
    onCloseAutoFocus={(e) => {
      if (!menuReturnTarget?.isConnected) return;
      e.preventDefault();
      menuReturnTarget.focus({ preventScroll: true });
    }}
  >
    {#if menuItem}
      {@const item = menuItem}
      <DropdownMenu.Label class="truncate">{item.title}</DropdownMenu.Label>
      <DropdownMenu.Group>
        <DropdownMenu.Item disabled={!menuPlayable} onSelect={() => playItem(item)}>
          <Play /> Play
        </DropdownMenu.Item>
        <DropdownMenu.Item disabled={!menuPlayable} onSelect={() => playItem(item, true)}>
          <Shuffle /> Shuffle
        </DropdownMenu.Item>
      </DropdownMenu.Group>
      <DropdownMenu.Separator />
      {#if item.kind === 'album'}
        <DropdownMenu.Item
          onSelect={() => void goto(`/library?artist=${encodeURIComponent(item.album.artist)}`)}
        >
          <Mic2 /> Go to artist
        </DropdownMenu.Item>
      {:else}
        <DropdownMenu.Item onSelect={() => void goto(item.href)}>
          <ExternalLink /> Open
        </DropdownMenu.Item>
      {/if}
    {/if}
  </DropdownMenu.Content>
</DropdownMenu.Root>

<PlaylistNameSheet
  bind:open={newPlaylistOpen}
  title="New Playlist"
  actionLabel="Create"
  onsubmit={createPlaylist}
/>

<style>
  /* Below-the-fold rows and tiles skip off-screen layout/paint; older browsers keep containment. */
  .mh-deferred-row {
    content-visibility: auto;
    contain-intrinsic-size: auto none auto 72px;
  }
  .mh-deferred-tile {
    content-visibility: auto;
    contain-intrinsic-size: auto none auto 13rem;
  }
  @supports not (content-visibility: auto) {
    .mh-deferred-row,
    .mh-deferred-tile {
      contain: layout style paint;
    }
  }
</style>
