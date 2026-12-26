<script lang="ts" module>
  // Survive the unmount while an album or artist is open, so Back restores the search and the
  // scroll position. Scroll is kept per URL (the filter is in it): each view has its own place.
  let rememberedQuery = '';
  const rememberedScrollTop = new Map<string, number>();
  // The measured lines of each layout, so Back can place the window before anything is measured.
  const rememberedLines = new Map<LibraryViewMode, ListGeometry & { offset: number }>();

  /**
   * Test helper for seeding or resetting the module-scoped query across remounts.
   *
   * @internal
   */
  export function setRememberedLibraryQuery(next: string): void {
    rememberedQuery = next;
  }
</script>

<script lang="ts">
  import { untrack } from 'svelte';
  import { MediaQuery } from 'svelte/reactivity';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import {
    ArrowDownToLine,
    ArrowUpDown,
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
    X,
    FileUp
  } from '@lucide/svelte';
  import { longpress, type LongPressPoint } from '#lib/actions/long-press.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { MoreActionsButton } from '#lib/components/ui/more-actions-button/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import { Skeleton, SkeletonRegion } from '#lib/components/ui/skeleton/index.ts';
  import DownloadMark from '#lib/components/v2/DownloadMark.svelte';
  import DownloadsLink from '#lib/components/v2/DownloadsLink.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import PlaylistCover from '#lib/components/v2/PlaylistCover.svelte';
  import PlaylistNameSheet from '#lib/components/v2/PlaylistNameSheet.svelte';
  import { useSearchStatusAnnouncer } from '#lib/hooks/search-status-announcer.svelte.ts';
  import { useArtistPortraits } from '#lib/library/artist-portraits.svelte.ts';
  import { canRequestMusic, isAdmin } from '#lib/auth/capabilities.ts';
  import { disclosureProps } from '#lib/disclosure.ts';
  import { COLLECTION_DOWNLOAD_LABELS, collectionMarks } from '#lib/download-status.ts';
  import { formatCount } from '#lib/formatters.ts';
  import { FAVOURITES_COLLECTION_ID } from '#lib/native/downloads.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import {
    availableLibraryFilters,
    buildDownloadedSongsItem,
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
  import { importListDialog } from '#lib/stores/import-list-dialog.svelte.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { libraryFeedStore } from '#lib/stores/library-feed.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import { DYNAMIC_TYPE_CHANGE } from '#lib/dynamic-type.ts';
  import { windowOf, type ListGeometry } from '#lib/list-window.ts';
  import {
    attachVelocityTracker,
    FLING_VELOCITY_PX_S,
    watchNearViewport
  } from '#lib/viewport-fill.ts';
  import { createViewportBuildState } from '#lib/viewport-fill.svelte.ts';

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
    'genres',
    'decades',
    'downloaded',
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
  let searchOpen = $state(rememberedQuery.trim().length > 0);
  const hasActiveQuery = $derived(query.trim().length > 0);
  const compactSearchOpen = $derived(searchOpen || hasActiveQuery);
  $effect(() => {
    if (compact && hasActiveQuery) searchOpen = true;
  });
  let newPlaylistOpen = $state(false);

  $effect(() => {
    writeLibrarySort(sort);
  });
  $effect(() => {
    writeLibraryViewMode(viewMode);
  });

  // Bulk-fetch artist portraits for the interleaved artist rows/cards.
  const artistPortraits = useArtistPortraits(() => songsStore.leadArtistGroups.map((g) => g.label));

  const feed = $derived(libraryFeedStore.feedFor(admin));

  const hasDownloaded = $derived(
    downloadsStore.available &&
      (downloadsStore.downloadedCollectionIds.size > 0 || downloadsStore.downloadedSongIds.size > 0)
  );

  const filterPills = $derived(
    availableLibraryFilters({ isAdmin: admin, hasSynced: feed.hasSynced, hasDownloaded })
  );

  // If the active filter is no longer available (e.g. non-admin deep-linking `?filter=local`), drop it.
  const effectiveFilter = $derived(
    activeFilter && filterPills.includes(activeFilter) ? activeFilter : null
  );

  // What each collection's row says about being on the phone.
  const downloadMarks = $derived(
    downloadsStore.available && hasDownloaded ? collectionMarks(downloadsStore.library) : null
  );
  function markOf(item: LibraryFeedItem) {
    return downloadMarks?.get(item.kind === 'pinned-liked' ? FAVOURITES_COLLECTION_ID : item.id);
  }

  const downloadedCollectionIds = $derived(
    hasDownloaded && effectiveFilter === 'downloaded'
      ? downloadsStore.downloadedCollectionIds
      : undefined
  );
  const downloadedSongsItem = $derived.by(() => {
    if (!hasDownloaded) return null;
    if (
      effectiveFilter === null ||
      effectiveFilter === 'playlists' ||
      effectiveFilter === 'downloaded'
    ) {
      const ids = downloadsStore.readySongIds.filter((id) => songsStore.songsById.has(id));
      if (!ids.length) return null;
      return {
        ...buildDownloadedSongsItem(ids, songsStore.songsById, songsStore.playStatsOf),
        title: 'Offline Songs' as const,
        subtitle: formatCount(ids.length, 'song'),
        href: '/tracks?f=downloaded&offline=1' as const,
        searchTerms: ['Offline Songs', 'Downloaded']
      };
    }
    if (effectiveFilter !== 'local') {
      return null;
    }
    // Playing this collection must work offline, so a song still on its way is not part of it yet.
    const ready = downloadsStore.readyPickedSongIds;
    if (ready.length === 0) return null;
    return buildDownloadedSongsItem(ready, songsStore.songsById, (song) =>
      songsStore.playStatsOf(song)
    );
  });

  const queriedPinned = $derived(
    queryLibraryPinned(feed.pinned, {
      filter: effectiveFilter,
      query,
      downloadedCollectionIds
    })
  );
  const queriedItems = $derived(
    queryLibraryItems(downloadedSongsItem ? [...feed.items, downloadedSongsItem] : feed.items, {
      filter: effectiveFilter,
      sort,
      query,
      downloadedCollectionIds
    })
  );
  const queriedTotalCount = $derived(queriedPinned.length + queriedItems.length);

  // Defer heavy item subtrees (Cover/PlaylistCover, long-press gesture listeners, hover Play and
  // overflow buttons, and artistPortraitFor reactivity) until an item is within two screens of the
  // viewport or takes focus. Every item keeps its link, title, subtitle, and art placeholder box so
  // scroll height, scroll restoration, find-in-page, and keyboard navigation stay unchanged.
  const FIRST_FILL = $derived(compact ? 20 : viewMode === 'grid' ? 36 : 24);
  let itemsContainer = $state<HTMLElement | null>(null);

  // Even a light item per album and artist adds up to thousands of nodes, and mounting them in one
  // go held the tab switch up. The page opens with the items it shows (down to the scroll position
  // it restores), and the rest follow in steps, each in a task of its own.
  const MOUNT_STEP = 120;
  function firstMount(): number {
    const top = rememberedScrollTop.get(page.url.search) ?? 0;
    const screen = typeof window === 'undefined' ? 0 : window.innerHeight;
    // Never under what the position needs: the shortest item, and the most columns, of each layout.
    const [height, columns] = viewMode === 'list' ? [72, 1] : [150, compact ? 3 : 6];
    return Math.max(MOUNT_STEP / 2, Math.ceil((top + 2 * screen) / height) * columns);
  }
  let mountLimit = $state(untrack(firstMount));

  // On a phone or tablet only the items near the screen are mounted, with a spacer on each side
  // standing in for the rest: filling a big library in took seconds, and scrolling stuttered the
  // whole time. With a mouse at md and wider everything is mounted, so find-in-page sees it all.
  const mountsAll = new MediaQuery('(min-width: 768px) and (pointer: fine)');
  const windowed = $derived(!mountsAll.current);
  let lines = $state.raw(untrack(() => linesFor(viewMode)));
  let scrollTop = $state(rememberedScrollTop.get(untrack(() => page.url.search)) ?? 0);
  let screenHeight = $state(typeof window === 'undefined' ? 800 : window.innerHeight);
  function linesFor(mode: LibraryViewMode) {
    return (
      rememberedLines.get(mode) ??
      (mode === 'list'
        ? { columns: 1, pitch: 72, gap: 0, offset: 0 }
        : { columns: 2, pitch: 240, gap: 20, offset: 0 })
    );
  }
  const itemWindow = $derived(
    windowed
      ? windowOf(
          queriedItems.length,
          queriedPinned.length,
          lines,
          scrollTop - lines.offset,
          screenHeight
        )
      : { head: 0, start: 0, end: mountLimit, before: 0, after: 0 }
  );
  const mountedStart = $derived(itemWindow.start);
  const mountedEnd = $derived(itemWindow.end);
  const headItems = $derived(queriedItems.slice(0, itemWindow.head));
  const mountedItems = $derived(queriedItems.slice(mountedStart, mountedEnd));

  $effect(() => {
    const el = viewport;
    const container = itemsContainer;
    const mode = viewMode;
    if (!windowed || !el || !container) return;
    lines = linesFor(mode);
    let measuredWidth = -1;
    // In the observer's callback the layout is already done, and what it writes is on screen in
    // the same frame.
    const measure = () => {
      if (el.clientHeight <= 0 || container.clientWidth <= 0) return;
      screenHeight = el.clientHeight;
      scrollTop = el.scrollTop;
      const { head, before } = untrack(() => itemWindow);
      const tiles = container.querySelectorAll<HTMLElement>('[data-library-key]');
      const first = tiles[head];
      if (!first) return;
      let { columns, pitch, gap } = untrack(() => linesFor(mode));
      let anchorIndex = head;
      let anchor = first;
      // Line height follows the width and the text size only. Measuring it again on every change
      // of height would let rounding move the list under the reader.
      if (container.clientWidth !== measuredWidth) {
        const style = getComputedStyle(container);
        const gridCols = style.gridTemplateColumns.trim();
        columns =
          mode === 'list'
            ? 1
            : gridCols && gridCols !== 'none'
              ? Math.max(1, gridCols.split(/\s+/).length)
              : columns;
        gap = parseFloat(style.rowGap) || 0;
        // When there is no top spacer yet and column count changed (e.g. initial 3+/4-col grid),
        // measure from the first item of the moving run under the discovered column count.
        if (before === 0) {
          const pinnedCount = untrack(() => queriedPinned.length);
          const nextHead =
            mode === 'list'
              ? 0
              : Math.min(tiles.length, (columns - (pinnedCount % columns)) % columns);
          if (tiles[nextHead]) {
            anchorIndex = nextHead;
            anchor = tiles[nextHead];
          }
        }
        const top = anchor.getBoundingClientRect().top;
        const spans = Math.floor((tiles.length - anchorIndex - 1) / columns);
        if (spans > 0) {
          const measuredPitch =
            (tiles[anchorIndex + spans * columns].getBoundingClientRect().top - top) / spans;
          if (measuredPitch > 0) {
            measuredWidth = container.clientWidth;
            pitch = measuredPitch;
          }
        }
      }
      const top = anchor.getBoundingClientRect().top;
      // Subtract the spacer actually rendered in the DOM (not the newly measured columns/pitch),
      // so rotation, text-size changes, or view-mode switches while scrolled keep offset exact.
      const above = before > 0 ? before + gap : 0;
      const offset = top - el.getBoundingClientRect().top + el.scrollTop - above;
      lines = { columns, pitch, gap, offset };
      rememberedLines.set(mode, lines);
    };
    const onTextSize = () => {
      measuredWidth = -1;
      measure();
    };
    const onScroll = () => (scrollTop = el.scrollTop);
    const observer = new ResizeObserver(measure);
    observer.observe(el);
    observer.observe(container);
    // What is above the list (the toolbar, search field, banners) moves it without resizing it.
    if (container.parentElement) observer.observe(container.parentElement);
    if (el.firstElementChild && el.firstElementChild !== container.parentElement) {
      observer.observe(el.firstElementChild);
    }
    onScroll();
    el.addEventListener('scroll', onScroll, { passive: true });
    window.addEventListener(DYNAMIC_TYPE_CHANGE, onTextSize);
    return () => {
      observer.disconnect();
      el.removeEventListener('scroll', onScroll);
      window.removeEventListener(DYNAMIC_TYPE_CHANGE, onTextSize);
    };
  });
  $effect(() => {
    if (windowed) return;
    const currentTop = untrack(() => viewport?.scrollTop ?? scrollTop);
    const currentScreen = untrack(() => viewport?.clientHeight || screenHeight);
    const [rowHeight, cols] = untrack(() => viewMode) === 'list' ? [72, 1] : [150, compact ? 3 : 6];
    const needed = Math.ceil((currentTop + 2 * currentScreen) / rowHeight) * cols;
    if (mountLimit < needed && mountLimit < queriedItems.length) {
      mountLimit = Math.min(queriedItems.length, needed);
      return;
    }
    if (mountLimit >= queriedItems.length) return;
    const timer = setTimeout(() => (mountLimit += MOUNT_STEP), 16);
    return () => clearTimeout(timer);
  });
  const buildState = createViewportBuildState();
  buildState.sync(
    untrack(() => queriedItems),
    untrack(() => FIRST_FILL),
    (item) => item.id
  );
  $effect(() => {
    const list = queriedItems;
    const firstFill = FIRST_FILL;
    // Before the container check: a list that emptied has no container, and must still be forgotten.
    untrack(() => buildState.sync(list, firstFill, (item) => item.id));
  });
  $effect(() => {
    const container = itemsContainer;
    void mountedItems;
    if (!container || windowed) return;
    // A new watcher per list, mounted step or view-mode switch: each can hold items that did not
    // exist a moment ago.
    const watcher = watchNearViewport(container, {
      attribute: 'data-library-key',
      isBuilt: (key) => buildState.peekBuilt(key),
      onnear: (keys) => buildState.markBuilt(keys)
    });
    return () => watcher.destroy();
  });
  // The window already is what the watcher would report. While it is flung past, its items wait
  // for their covers until the scroll slows.
  $effect(() => {
    const el = viewport;
    if (!windowed || !el) return;
    const tracker = attachVelocityTracker(el);
    let settle: ReturnType<typeof setTimeout> | undefined;
    const build = () => {
      clearTimeout(settle);
      if (tracker.velocity() > FLING_VELOCITY_PX_S) settle = setTimeout(build, 150);
      else buildState.markBuilt(untrack(() => mountedItems).map((item) => item.id));
    };
    $effect(() => {
      void mountedItems;
      build();
    });
    return () => {
      clearTimeout(settle);
      tracker.destroy();
    };
  });

  const isPlaylistOnlyFilter = $derived(
    effectiveFilter === 'playlists' || effectiveFilter === 'synced'
  );
  const playlistsPending = $derived(!playlistsStore.hasLoaded && !playlistsStore.error);
  const isLoading = $derived(
    (songsStore.isLoading && !songsStore.loaded) || (isPlaylistOnlyFilter && playlistsPending)
  );
  const playlistsOnlyLoadError = $derived(
    isPlaylistOnlyFilter && Boolean(playlistsStore.error) && !playlistsStore.hasLoaded
  );
  const loadingLabel = $derived(
    effectiveFilter === 'playlists'
      ? 'Loading playlists…'
      : effectiveFilter === 'synced'
        ? 'Loading synced playlists…'
        : 'Loading library…'
  );
  const loadError = $derived(songsStore.error && songsStore.songs.length === 0);
  // Offline Songs is on the unfiltered list too, or that list would show more items than its total.
  const hasOfflineSongs = $derived(
    hasDownloaded && downloadsStore.readySongIds.some((id) => songsStore.songsById.has(id))
  );
  const totalUnfiltered = $derived(
    feed.pinned.length +
      // Genres and decades are listed only under their own pill.
      feed.items.filter((i) => i.kind !== 'genre' && i.kind !== 'decade').length +
      (hasOfflineSongs ? 1 : 0)
  );

  useSearchStatusAnnouncer({
    channel: 'your-library-search',
    query: () => query,
    shown: () => queriedTotalCount,
    total: () => totalUnfiltered,
    singular: 'item',
    plural: 'items',
    loading: () => isLoading,
    error: () => Boolean(loadError)
  });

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

  // On a phone the strip is wider than the screen, so the active pill moves up beside Clear, where
  // it is always in view.
  const shownPills = $derived(
    compact && effectiveFilter
      ? [effectiveFilter, ...filterPills.filter((pill) => pill !== effectiveFilter)]
      : filterPills
  );
  function handleFilterClick(event: MouseEvent, pill: LibraryFilter) {
    (event.currentTarget as HTMLElement).closest('[data-scroll-x]')?.scrollTo({ left: 0 });
    setFilter(toggleLibraryFilter(effectiveFilter, pill));
  }

  function toggleViewMode() {
    const next: LibraryViewMode = viewMode === 'list' ? 'grid' : 'list';
    lines = linesFor(next);
    viewMode = next;
  }

  function toggleSearch() {
    if (compactSearchOpen) {
      query = '';
      rememberedQuery = '';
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
  function isPinnedItem(item: LibraryFeedItem): item is LibraryPinnedItem {
    return item.kind === 'pinned-liked' || item.kind === 'pinned-local';
  }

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
    openMenu(item, { x: rect.left, y: rect.bottom }, button);
  }
  const searchFieldId = $props.id();
</script>

{#snippet searchField()}
  <SearchField id={searchFieldId} bind:value={query} label="Search in Your Library" />
{/snippet}

{#snippet createMenu()}
  {#if canAddFromLink}
    <LazyDropdownMenu>
      {#snippet trigger({ props })}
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
      {#snippet content(DropdownMenu)}
        <DropdownMenu.Content align="end" class="w-56">
          <DropdownMenu.Item onSelect={() => (newPlaylistOpen = true)}>
            <ListPlus /> New playlist
          </DropdownMenu.Item>
          <DropdownMenu.Item onSelect={() => addLinkDialog.open()}>
            <Link /> Add from link
          </DropdownMenu.Item>
          <DropdownMenu.Item onSelect={() => importListDialog.open()}>
            <FileUp /> Import a list…
          </DropdownMenu.Item>
        </DropdownMenu.Content>
      {/snippet}
    </LazyDropdownMenu>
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
  {:else if item.kind === 'downloaded-songs'}
    <div
      aria-hidden="true"
      class={cn(
        'bg-primary/15 text-primary grid shrink-0 place-items-center shadow-sm',
        mode === 'list' ? 'size-14 rounded-[6px]' : 'aspect-square w-full rounded-[8px]'
      )}
    >
      <ArrowDownToLine class={mode === 'list' ? 'size-6' : 'size-12'} />
    </div>
  {:else if item.kind === 'genre'}
    <Cover
      artist={item.genre.coverArtist}
      title={item.genre.coverTitle}
      coverUrl={item.genre.coverUrl}
      {size}
      {corner}
      dprCap={mode === 'list' ? 3 : 2}
      class={mode === 'grid'
        ? 'aspect-square h-auto! w-full! shadow-[0_2px_10px_rgba(0,0,0,0.12)] dark:shadow-[0_4px_14px_rgba(0,0,0,0.5)]'
        : 'shrink-0'}
    />
  {:else if item.kind === 'decade'}
    <Cover
      artist={item.decade.coverArtist}
      title={item.decade.coverTitle}
      coverUrl={item.decade.coverUrl}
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
      coverUrl={artistPortraits.urlFor(item.artist.label)}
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

{#snippet downloadMark(item: LibraryFeedItem)}
  {@const mark = markOf(item)}
  {#if mark}<DownloadMark state={mark} label={COLLECTION_DOWNLOAD_LABELS[mark]} />{/if}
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
  {#each shownPills as pill (pill)}
    {@const active = effectiveFilter === pill}
    <button
      type="button"
      aria-pressed={active}
      onclick={(event) => handleFilterClick(event, pill)}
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

{#snippet libraryListRow(
  item: LibraryFeedItem,
  position: number,
  built = true,
  deferred = false,
  key?: string
)}
  <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
  <li
    aria-setsize={queriedTotalCount}
    aria-posinset={position}
    data-library-item=""
    data-library-key={key}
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
          {#if isPinnedItem(item)}
            {@render pinnedArt(item, 'size-14', 'size-6', 'rounded-[6px]')}
          {:else}
            {@render collectionArt(item, 'list')}
          {/if}
          <div class="min-w-0 flex-1">
            <p
              class={cn(
                'text-body truncate md:text-[0.9375rem]',
                isPinnedItem(item) ? 'font-semibold' : 'font-medium'
              )}
            >
              {item.title}
            </p>
            {#if isPinnedItem(item)}
              <div class="mt-0.5 flex flex-wrap items-center gap-1.5">
                <Pin class="text-primary size-3 shrink-0 -rotate-45" aria-hidden="true" />
                {@render downloadMark(item)}
                <span class="text-footnote text-muted-foreground md:text-nav truncate">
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
            {:else}
              <p
                class="text-footnote text-muted-foreground md:text-nav mt-0.5 flex items-center gap-1.5"
              >
                {@render downloadMark(item)}
                <span class="truncate">{item.subtitle}</span>
              </p>
            {/if}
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
            <p class="text-body truncate font-medium md:text-[0.9375rem]">{item.title}</p>
            <p class="text-footnote text-muted-foreground md:text-nav mt-0.5 truncate">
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
      <MoreActionsButton
        label={`More actions for ${item.title}`}
        expanded={menuOpen && menuItem?.id === item.id}
        onclick={(e) => openMenuFromButton(e, item)}
        class="relative z-10 mr-1"
      />
    {/if}
  </li>
{/snippet}

{#snippet libraryGridCard(item: LibraryFeedItem, built = true, deferred = false, key?: string)}
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div
    data-library-item=""
    data-library-key={key}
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
          {#if isPinnedItem(item)}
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
          {:else}
            {@render collectionArt(item, 'grid')}
          {/if}
          <div class={cn('min-w-0 px-0.5', item.kind === 'artist' && 'text-center')}>
            <p class="text-subheadline md:text-nav truncate font-semibold">{item.title}</p>
            {#if isPinnedItem(item)}
              <p
                class="text-footnote text-muted-foreground mt-0.5 flex items-center gap-1 truncate md:text-[0.75rem]"
              >
                <Pin class="text-primary size-3 shrink-0 -rotate-45" aria-hidden="true" />
                {@render downloadMark(item)}
                <span class="truncate">{item.subtitle}</span>
              </p>
            {:else}
              <p
                class={cn(
                  'text-footnote text-muted-foreground mt-0.5 flex items-center gap-1 md:text-[0.75rem]',
                  item.kind === 'artist' && 'justify-center'
                )}
              >
                {@render downloadMark(item)}
                <span class="truncate">{item.subtitle}</span>
              </p>
            {/if}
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
            <p class="text-subheadline md:text-nav truncate font-semibold">{item.title}</p>
            <p class="text-footnote text-muted-foreground mt-0.5 truncate md:text-[0.75rem]">
              {item.subtitle}
            </p>
          </div>
        </div>
      {/if}
    </a>
    {#if built}
      <div class="pointer-events-none absolute inset-x-1 top-1 aspect-square">
        <MoreActionsButton
          label={`More actions for ${item.title}`}
          expanded={menuOpen && menuItem?.id === item.id}
          onclick={(e) => openMenuFromButton(e, item)}
          class="pointer-events-auto absolute top-2 right-2 z-10 bg-black/55 text-white shadow-sm hover:bg-black/75 hover:text-white focus-visible:ring-offset-2"
        />
        {#if isPlayable(item)}
          <button
            type="button"
            aria-label={`Play ${item.title}`}
            onclick={() => playItem(item)}
            class="bg-primary text-primary-foreground focus-visible:ring-ring pointer-events-auto absolute right-2 bottom-2 z-10 grid size-9 translate-y-1 place-items-center rounded-full opacity-0 shadow-md transition-[opacity,transform] duration-150 ease-out group-focus-within:opacity-100 group-hover:translate-y-0 group-hover:opacity-100 focus-visible:translate-y-0 focus-visible:opacity-100 focus-visible:ring-2 focus-visible:ring-offset-2 focus-visible:outline-hidden pointer-coarse:hidden"
          >
            <Play class="size-4 translate-x-px" fill="currentColor" aria-hidden="true" />
          </button>
        {/if}
      </div>
    {/if}
  </div>
{/snippet}

<ScrollArea bind:viewportRef={viewport} class="min-h-0 flex-1">
  <PageToolbarV2
    title="Your Library"
    meta={toolbarMeta}
    metaFrom="lg"
    search={!compact || compactSearchOpen ? searchField : undefined}
    matches={{ shown: queriedTotalCount, total: totalUnfiltered }}
    filters={filterStrip}
  >
    {#snippet actions()}
      <DownloadsLink />
      {#if compact}
        <Button
          variant="ghost"
          size="icon"
          aria-label="Search library"
          {...disclosureProps(compactSearchOpen, searchFieldId)}
          onclick={toggleSearch}
        >
          {#if compactSearchOpen}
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
      <LazyDropdownMenu>
        {#snippet trigger({ props })}
          <button
            {...props}
            type="button"
            class="text-muted-foreground hover:text-foreground focus-visible:ring-ring md:text-nav -ml-1.5 flex h-9 items-center gap-1.5 rounded-full px-2 text-xs font-medium transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
          >
            <ArrowUpDown class="size-3.5 shrink-0" aria-hidden="true" />
            <span>{LIBRARY_SORT_LABELS[sort]}</span>
          </button>
        {/snippet}
        {#snippet content(DropdownMenu)}
          <DropdownMenu.Content align="start" class="w-48">
            <DropdownMenu.RadioGroup
              value={sort}
              onValueChange={(v) => {
                if (isLibrarySort(v)) sort = v;
              }}
            >
              <DropdownMenu.GroupHeading
                class="text-muted-foreground px-2 py-1 text-xs font-medium"
              >
                Sort by
              </DropdownMenu.GroupHeading>
              {#each LIBRARY_SORT_KEYS as key (key)}
                <DropdownMenu.RadioItem value={key}>
                  {LIBRARY_SORT_LABELS[key]}
                </DropdownMenu.RadioItem>
              {/each}
            </DropdownMenu.RadioGroup>
          </DropdownMenu.Content>
        {/snippet}
      </LazyDropdownMenu>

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
          onclick={() => void playlistsStore.load()}
        >
          Retry
        </Button>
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
      <SkeletonRegion label={loadingLabel} announceChannel="your-library-loading">
        {#if viewMode === 'list'}
          <div class="flex flex-col gap-3">
            {#each { length: 8 } as _, i (i)}
              <div class="flex items-center gap-3.5 py-1">
                <Skeleton class="size-14 shrink-0 rounded-[6px]" />
                <div class="flex min-w-0 flex-1 flex-col gap-2">
                  <Skeleton class="h-4 w-2/5 rounded-full" />
                  <Skeleton class="h-3 w-1/3 rounded-full" />
                </div>
              </div>
            {/each}
          </div>
        {:else}
          <div
            class="-mx-1 grid grid-cols-2 gap-x-3 gap-y-5 sm:grid-cols-3 md:grid-cols-4 md:gap-x-4 md:gap-y-6 lg:grid-cols-5 xl:grid-cols-6"
          >
            {#each { length: 12 } as _, i (i)}
              <div class="flex flex-col gap-2 p-1">
                <Skeleton class="aspect-square w-full rounded-[8px]" />
                <div class="space-y-1.5 px-0.5">
                  <Skeleton class="h-3.5 w-3/4 rounded-full" />
                  <Skeleton class="h-3 w-1/2 rounded-full" />
                </div>
              </div>
            {/each}
          </div>
        {/if}
      </SkeletonRegion>
    {:else if queriedTotalCount === 0}
      {#if query.trim()}
        <EmptyState
          role={null}
          icon={Search}
          title={`No results for “${query.trim()}”`}
          hint={effectiveFilter
            ? 'Nothing matches both the search and the active filter.'
            : 'Check the spelling or try another search.'}
          action={effectiveFilter
            ? { label: 'Clear filter', onclick: () => setFilter(null) }
            : { label: 'Clear search', onclick: () => (query = '') }}
        />
      {:else if effectiveFilter && !playlistsOnlyLoadError}
        <EmptyState
          icon={LayoutGrid}
          title={`No ${LIBRARY_FILTER_LABELS[effectiveFilter].toLowerCase()} yet`}
          hint="Try another filter or show everything in Your Library."
          action={{ label: 'Show all', onclick: () => setFilter(null) }}
        />
      {:else if !effectiveFilter}
        <EmptyState
          icon={LayoutGrid}
          title="Your Library is empty"
          hint="Create a playlist or add music to start building your collection."
          action={{ label: 'New playlist', onclick: () => (newPlaylistOpen = true) }}
        />
      {/if}
    {:else if viewMode === 'list'}
      <ul bind:this={itemsContainer} class="-mx-2 flex flex-col">
        {#each queriedPinned as item, i (item.id)}
          {@render libraryListRow(item, i + 1)}
        {/each}

        {#if itemWindow.before > 0}
          <li role="presentation" aria-hidden="true" style:height="{itemWindow.before}px"></li>
        {/if}
        {#each mountedItems as item, i (item.id)}
          {@const at = mountedStart + i}
          {@render libraryListRow(
            item,
            queriedPinned.length + at + 1,
            at < FIRST_FILL || buildState.isBuilt(item.id),
            !windowed && at >= FIRST_FILL,
            item.id
          )}
        {/each}
        {#if itemWindow.after > 0}
          <li role="presentation" aria-hidden="true" style:height="{itemWindow.after}px"></li>
        {/if}
      </ul>
    {:else}
      <div
        bind:this={itemsContainer}
        class="-mx-1 grid grid-cols-2 gap-x-3 gap-y-5 sm:grid-cols-3 md:grid-cols-4 md:gap-x-4 md:gap-y-6 lg:grid-cols-5 xl:grid-cols-6"
      >
        {#each queriedPinned as item (item.id)}
          {@render libraryGridCard(item)}
        {/each}

        {#each headItems as item, i (item.id)}
          {@render libraryGridCard(
            item,
            i < FIRST_FILL || buildState.isBuilt(item.id),
            !windowed && i >= FIRST_FILL,
            item.id
          )}
        {/each}
        {#if itemWindow.before > 0}
          <div aria-hidden="true" class="col-span-full" style:height="{itemWindow.before}px"></div>
        {/if}
        {#each mountedItems as item, i (item.id)}
          {@const at = mountedStart + i}
          {@render libraryGridCard(
            item,
            at < FIRST_FILL || buildState.isBuilt(item.id),
            !windowed && at >= FIRST_FILL,
            item.id
          )}
        {/each}
        {#if itemWindow.after > 0}
          <div aria-hidden="true" class="col-span-full" style:height="{itemWindow.after}px"></div>
        {/if}
      </div>
    {/if}
  </div>
</ScrollArea>

<LazyDropdownMenu bind:open={menuOpen}>
  {#snippet content(DropdownMenu)}
    <DropdownMenu.Content
      customAnchor={menuAnchor}
      detached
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
  {/snippet}
</LazyDropdownMenu>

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
