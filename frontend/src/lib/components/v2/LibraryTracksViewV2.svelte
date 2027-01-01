<script lang="ts">
  import TrackSelectionToggleButton from '#lib/components/v2/TrackSelectionToggleButton.svelte';
  import { page } from '$app/state';
  import { afterNavigate } from '$app/navigation';
  import { isFavouritesView } from '#lib/nav.ts';
  import { param } from '#lib/nav-surface.ts';
  import { SHARED_WITH_ME_PATH } from '#lib/shared-with-me.ts';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import {
    ArrowDownToLine,
    ArrowUpDown,
    AudioLines,
    ChevronRight,
    FileText,
    HardDrive,
    Heart,
    Link2,
    ListMusic,
    Music2,
    Sparkles,
    UsersRound,
    Video,
    X
  } from '@lucide/svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import DownloadButton from '#lib/components/v2/DownloadButton.svelte';
  import PlaybackActionBar from '#lib/components/v2/PlaybackActionBar.svelte';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import type { DropdownMenuModule } from '#lib/components/ui/dropdown-menu/lazy-dropdown-menu.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import TrackList from '#lib/components/file-browser/TrackList.svelte';
  import ActiveBrowseFiltersV2 from '#lib/components/v2/ActiveBrowseFiltersV2.svelte';
  import BulkTrackActionBar from '#lib/components/v2/BulkTrackActionBar.svelte';
  import FilterChip from '#lib/components/v2/FilterChip.svelte';
  import LibraryLoadErrorV2 from '#lib/components/v2/LibraryLoadErrorV2.svelte';
  import LibrarySearchEmptyStateV2 from '#lib/components/v2/LibrarySearchEmptyStateV2.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { summarizeScannedLocalFiles } from '#lib/library-feed.ts';
  import { activateTrack } from '#lib/components/v2/activate-track.ts';
  import {
    CHIP_KEYS,
    CHIP_LABELS,
    createTrackListView,
    FRIEND_CHIP_KEYS,
    parseChips,
    serializeChips,
    SORT_KEYS,
    SORT_LABELS,
    SORT_MENU_LABELS,
    warmSearchCache,
    type ChipKey,
    type SortKey
  } from '#lib/track-list-view.svelte.ts';
  import { rowCoverUrlForSong, type ApiSong } from '#lib/api/songs.ts';
  import { parseBrowseFilter, applyBrowseFilter, browseFilterLabel } from '#lib/browse-filter.ts';
  import { captureFilterRemovalHandoff } from '#lib/focus-handoff.ts';
  import { formatCount, formatFileSize, formatTotalDuration } from '#lib/formatters.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { useSearchStatusAnnouncer } from '#lib/hooks/search-status-announcer.svelte.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import {
    clearBrowseFilter,
    createEmptyLibraryController,
    createLibrarySearchQuery,
    createUnreleasedFilter,
    formatSharedBySuffix,
    playAll,
    playQueue,
    stripBrowseFilterParams,
    useSongDeepLink,
    useSongsStoreLifecycle
  } from '#lib/library/library-route.svelte.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { ratingPrefs } from '#lib/stores/rating-prefs.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { createTrackSelection } from '#lib/track-selection.svelte.ts';

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  useSongsStoreLifecycle();
  useSongDeepLink();

  const songCount = $derived(songsStore.songs.length);
  const isLoading = $derived(songsStore.isLoading);
  const loadError = $derived(songsStore.error);
  const libraryPending = $derived(!songsStore.loaded && !loadError);
  const isFriend = $derived(!isAdmin(page.data.user));
  const emptyController = createEmptyLibraryController('tracks');
  const tracksEmptyCopy = $derived(emptyController.copy);

  // ── URL state ───────────────────────────────────────────────────────────────
  const browse = $derived(parseBrowseFilter(page.url.searchParams));
  const rawChips = $derived(parseChips(page.url.searchParams.get('f')));
  const chips = $derived(
    downloadsStore.available ? rawChips : rawChips.filter((key) => key !== 'downloaded')
  );
  const favouritesView = $derived(isFavouritesView(page.url));
  /** `?from=`: everything one person shares, instead of My tracks. */
  const sharedFrom = $derived(param(page.url, 'from'));
  const sharedName = $derived(
    songsStore.grantors.find((g) => g.userId === sharedFrom)?.displayName?.trim() ||
      'Shared with me'
  );
  const localFilesView = $derived(!sharedFrom && chips.length === 1 && chips[0] === 'local');
  const downloadedView = $derived(!sharedFrom && chips.length === 1 && chips[0] === 'downloaded');
  const offlinePlaylist = $derived(downloadedView && page.url.searchParams.get('offline') === '1');
  // The title already names the one filter these views are, so no token repeats it.
  const titledByFilter = $derived(favouritesView || downloadedView || localFilesView);
  const tracksTitle = $derived(
    favouritesView
      ? CHIP_LABELS['mh-liked']
      : downloadedView
        ? offlinePlaylist
          ? 'Offline Songs'
          : CHIP_LABELS.downloaded
        : localFilesView
          ? 'Local Files'
          : sharedFrom
            ? sharedName
            : 'My tracks'
  );
  const localNeedsReviewCount = $derived(
    !isFriend && chips.includes('local')
      ? summarizeScannedLocalFiles(songsStore.trackListSongs).needsReview
      : 0
  );

  let pendingClearBrowse = false;
  let tracksRootEl = $state<HTMLDivElement | null>(null);
  let sortFilterTriggerEl = $state<HTMLElement | null>(null);
  let desktopClearBtn = $state<HTMLElement | null>(null);
  let compactFilterGroupEl = $state<HTMLDivElement | null>(null);
  let compactClearBtn = $state<HTMLButtonElement | null>(null);
  let pendingChipsReplace: Promise<void> = Promise.resolve();

  function setChips(next: ChipKey[]) {
    const clearBrowse = pendingClearBrowse;
    pendingClearBrowse = false;
    const url = new URL(page.url.href);
    const value = serializeChips(next);
    if (value) url.searchParams.set('f', value);
    else url.searchParams.delete('f');
    // "Offline Songs" is the Downloaded filter on its own.
    if (value !== 'downloaded') url.searchParams.delete('offline');
    if (clearBrowse) stripBrowseFilterParams(url);
    // It only seeds the search field on arrival; kept, it would overwrite what was typed since.
    url.searchParams.delete('q');
    // A replace, not a page: Back must leave Tracks, not step through chip states.
    pendingChipsReplace = replaceUrl(url.pathname + url.search);
    void pendingChipsReplace;
  }

  function firstVisibleDesktopChip(): HTMLElement | null {
    return tracksRootEl?.querySelector<HTMLElement>('[data-slot="filter-chip"]') ?? null;
  }

  function handleDesktopClearFilters() {
    const handoff = captureFilterRemovalHandoff({
      containers: desktopClearBtn,
      fallbacks: [firstVisibleDesktopChip, () => sortFilterTriggerEl]
    });
    listView.clearFilters();
    void handoff.complete(pendingChipsReplace);
  }

  function handleCompactRemoveChip(key: ChipKey) {
    const handoff = captureFilterRemovalHandoff({
      containers: compactFilterGroupEl,
      keys: [...listView.chips],
      removedKey: key,
      resolveChip: (k) =>
        compactFilterGroupEl?.querySelector<HTMLElement>(`[data-compact-filter-chip="${k}"]`),
      fallbacks: [() => compactClearBtn, () => sortFilterTriggerEl]
    });
    listView.toggleChip(key);
    void handoff.complete(pendingChipsReplace);
  }

  function handleCompactClearFilters() {
    const handoff = captureFilterRemovalHandoff({
      containers: compactFilterGroupEl,
      fallbacks: [() => sortFilterTriggerEl]
    });
    listView.clearFilters();
    void handoff.complete(pendingChipsReplace);
  }

  function clearTrackAndBrowseFilters() {
    if (favouritesView) {
      if (browse) void clearBrowseFilter();
      return;
    }
    if (listView.hasFilters) {
      pendingClearBrowse = Boolean(browse);
      listView.clearFilters();
      return;
    }
    if (browse) void clearBrowseFilter();
  }

  const search = createLibrarySearchQuery('tracks');
  afterNavigate(({ to }) => {
    const param = to?.url.searchParams.get('q');
    if (param != null) search.value = param;
  });

  // ── track-list state ───────────────────────────────────────────────────────
  // Resolve downloaded songs in O(|downloaded|) via `songsStore.songsById` so opening the
  // Downloaded chip includes albums, playlists, and single tracks saved via `keepSong` even when
  // they sit outside `trackListSongs`.
  const downloadedSongs = $derived.by(() => {
    if (!downloadsStore.available) return [];
    const ids = downloadsStore.downloadedSongIds;
    if (ids.size === 0) return [];
    const list: ApiSong[] = [];
    for (const id of ids) {
      if ((offlinePlaylist || offlineStore.active) && downloadsStore.stateOf(id) !== 'ready')
        continue;
      const song = songsStore.songsById.get(id);
      if (song && (!sharedFrom || song.sharedByUserId === sharedFrom)) list.push(song);
    }
    return list;
  });
  const trackListBase = $derived(
    chips.includes('downloaded')
      ? downloadedSongs
      : sharedFrom
        ? songsStore.builtSongs.filter((song) => song.sharedByUserId === sharedFrom)
        : songsStore.trackListSongs
  );
  const tracksScoped = $derived(applyBrowseFilter(trackListBase, browse));
  const unreleased = createUnreleasedFilter();

  /** Newest first, as a list of favourites is played. Empty outside their own view. */
  const favourites = $derived.by(() => {
    if (!favouritesView) return [];
    const likedAt = (song: ApiSong) => songsStore.likedAtOf(song) ?? '';
    return songsStore.trackListSongs
      .filter((song) => likedAt(song) !== '')
      .toSorted((a, b) => likedAt(b).localeCompare(likedAt(a)));
  });

  const listView = createTrackListView({
    songs: () => tracksScoped,
    searchQuery: () => search.value,
    chips: () => chips,
    onChipsChange: setChips,
    likedAtOf: (s) => songsStore.likedAtOf(s),
    ratingOf: (s) => songsStore.ratingOf(s),
    playCountOf: (s) => songsStore.playStatsOf(s).playCount ?? 0,
    isDownloaded: (s) => downloadsStore.downloadedSongIds.has(s.id)
  });

  /** What a search narrows: a view of its own counts against itself, not the whole library. */
  const listTotal = $derived(
    favouritesView
      ? favourites.length
      : localFilesView
        ? summarizeScannedLocalFiles(tracksScoped).total
        : listView.songs.length
  );

  const playbackSource = $derived.by(() => {
    const url = new URL(page.url.href);
    url.searchParams.delete('song');
    url.searchParams.delete('track');
    url.searchParams.set('q', search.value);
    const label = offlinePlaylist
      ? 'Offline Songs'
      : chips.length === 1
        ? CHIP_LABELS[chips[0]]
        : sharedFrom
          ? sharedName
          : 'My tracks';
    return { label, href: url.pathname + url.search, shuffleScope: shuffleScopes.library };
  });

  /**
   * The list as a queue. Under the Downloaded chip it also shows songs still on their way; those
   * would stall playback without a connection, so only the one that was asked for is kept.
   */
  function queueSongs(picked?: ApiSong): ApiSong[] {
    if (!chips.includes('downloaded')) return listView.sorted;
    return listView.sorted.filter(
      (song) => song.id === picked?.id || downloadsStore.stateOf(song.id) === 'ready'
    );
  }

  const playDisabled = $derived(
    libraryPending ||
      (offlineStore.active && !listView.sorted.some((song) => offlineStore.canPlay(song.id)))
  );

  function playList() {
    playAll(queueSongs(), playbackSource);
  }

  const tracksSelectedId = $derived(songDetail.isOpen ? (songDetail.target?.songId ?? null) : null);

  let bulkBar = $state<BulkTrackActionBar | undefined>(undefined);
  const selection = createTrackSelection({
    tracks: () => listView.sorted,
    onBeforeEscapeClear: () => bulkBar?.handoffOnDismiss()
  });

  function playListFrom(song: ApiSong) {
    const list = queueSongs(song);
    playQueue(
      list,
      list.findIndex((s) => s.id === song.id),
      playbackSource
    );
  }

  function selectTrack(song: ApiSong, play: () => void = () => playListFrom(song)) {
    if (songDetail.isOpen && songDetail.target?.songId === song.id) songDetail.close();
    else songDetail.open(song.id, undefined, { play });
  }

  function activateListTrack(song: ApiSong) {
    activateTrack(song.id, () => playListFrom(song));
  }

  // ── chips & toolbar text ────────────────────────────────────────────────────
  const CHIP_ICON: Record<ChipKey, typeof Heart> = {
    'spotify-liked': Music2,
    'mh-liked': Heart,
    downloaded: ArrowDownToLine,
    local: HardDrive,
    added: Link2,
    lossless: AudioLines,
    video: Video,
    lyrics: FileText,
    unreleased: Sparkles
  };
  const CHIP_TITLE = $derived<Record<ChipKey, string>>({
    'spotify-liked': 'Tracks you own that are saved in your Spotify Liked Songs, newest save first',
    'mh-liked': 'Tracks you added to your favourites here — independent of Spotify',
    downloaded: 'Tracks downloaded to this phone for offline listening',
    local:
      'Files a scan found already sitting in your source library, rather than something MusicHoarder downloaded. Includes ones still waiting on review.',
    added: 'Tracks you imported yourself from a URL',
    lossless: 'Lossless audio formats (FLAC, ALAC, WAV, AIFF, APE, WavPack)',
    video: 'Tracks with a music video downloaded',
    lyrics: 'Tracks with synced or plain lyrics',
    unreleased: `Unreleased tracks — ${unreleased.detail}`
  });

  const visibleChipKeys = $derived.by((): readonly ChipKey[] => {
    if (isFriend) {
      return downloadsStore.available
        ? ['mh-liked', 'downloaded', ...FRIEND_CHIP_KEYS.filter((key) => key !== 'mh-liked')]
        : FRIEND_CHIP_KEYS;
    }
    return downloadsStore.available ? CHIP_KEYS : CHIP_KEYS.filter((key) => key !== 'downloaded');
  });
  function chipCountFor(key: ChipKey): number {
    if (key === 'downloaded' && !listView.hasFilters && !browse && !search.value.trim()) {
      return downloadedSongs.length;
    }
    return listView.countFor(key);
  }
  const visibleSortKeys = $derived(
    SORT_KEYS.filter(
      (k) => (k !== 'spotify' || !isFriend) && (k !== 'rating' || ratingPrefs.enabled)
    )
  );
  /** Only who is in this list: My tracks can hold songs of one person and none of another. */
  const sharedBySuffix = $derived.by(() => {
    const ids = new Set(trackListBase.map((song) => song.sharedByUserId));
    return formatSharedBySuffix(songsStore.grantors.filter((g) => ids.has(g.userId)));
  });

  const listDetail = $derived.by(() => {
    const { sorted, stats, sortKey, sortDir } = listView;
    if (sorted.length === 0) return '';
    const rest = compact
      ? formatTotalDuration(stats.totalSec)
      : `${formatFileSize(stats.totalBytes)} · ${formatTotalDuration(stats.totalSec)} · by ${SORT_LABELS[sortKey]} ${sortDir === 'asc' ? '↑' : '↓'}`;
    return `${rest}${sharedBySuffix}`;
  });

  const toolbarMeta = $derived.by(() => {
    if (libraryPending) return null;
    const head = formatCount(listView.sorted.length, 'track');
    return listDetail ? `${head} · ${listDetail}` : head;
  });

  useSearchStatusAnnouncer({
    channel: 'library-tracks-search',
    query: () => search.value,
    shown: () => listView.sorted.length,
    total: () => listTotal,
    singular: 'track',
    plural: 'tracks',
    loading: () => libraryPending,
    error: () => Boolean(loadError && songCount === 0)
  });
</script>

<svelte:window onkeydown={(e) => void selection.handleKeydown(e)} />

{#snippet searchField()}
  <!-- Warm the search cache before typing starts, so the first keystroke only has to assemble
       already-folded rows instead of folding all of them inside it. -->
  <SearchField
    bind:value={search.value}
    label="Search tracks"
    onfocus={() => warmSearchCache(trackListBase)}
    onpointerdown={() => warmSearchCache(trackListBase)}
  />
{/snippet}

{#snippet sortItems(DropdownMenu: DropdownMenuModule)}
  <DropdownMenu.RadioGroup
    value={listView.sortKey}
    onValueChange={(v) => listView.setSortKey(v as SortKey)}
  >
    {#if !compact}
      <DropdownMenu.GroupHeading class="text-muted-foreground px-2 py-1 text-xs font-medium">
        Sort by
      </DropdownMenu.GroupHeading>
    {/if}
    {#each visibleSortKeys as key (key)}
      <DropdownMenu.RadioItem value={key}>{SORT_MENU_LABELS[key]}</DropdownMenu.RadioItem>
    {/each}
  </DropdownMenu.RadioGroup>
  <DropdownMenu.Separator />
  <DropdownMenu.RadioGroup
    value={listView.sortDir}
    onValueChange={(v) => listView.setSortDir(v as 'asc' | 'desc')}
  >
    <DropdownMenu.RadioItem value="asc">Ascending</DropdownMenu.RadioItem>
    <DropdownMenu.RadioItem value="desc">Descending</DropdownMenu.RadioItem>
  </DropdownMenu.RadioGroup>
{/snippet}

{#snippet tracksMenu()}
  <LazyDropdownMenu bind:triggerRef={sortFilterTriggerEl}>
    {#snippet trigger({ props })}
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
    {#snippet content(DropdownMenu)}
      <DropdownMenu.Content align="end" class="max-h-[min(75svh,40rem)] w-64 pointer-coarse:w-72">
        {#if compact}
          <DropdownMenu.Sub>
            <DropdownMenu.SubTrigger>
              <span class="flex min-w-0 flex-1 flex-col">
                <span>Sort by</span>
                <span class="text-muted-foreground text-footnote truncate">
                  {SORT_MENU_LABELS[listView.sortKey]} ·
                  {listView.sortDir === 'asc' ? 'Ascending' : 'Descending'}
                </span>
              </span>
            </DropdownMenu.SubTrigger>
            <DropdownMenu.SubContent class="max-h-[min(70svh,36rem)] overflow-y-auto">
              {@render sortItems(DropdownMenu)}
            </DropdownMenu.SubContent>
          </DropdownMenu.Sub>
          <DropdownMenu.Separator />
          <DropdownMenu.Group>
            <DropdownMenu.GroupHeading>Filter</DropdownMenu.GroupHeading>
            {#each visibleChipKeys as key (key)}
              {@const active = listView.isChipActive(key)}
              {@const count = chipCountFor(key)}
              <DropdownMenu.CheckboxItem
                checked={active}
                onCheckedChange={() => listView.toggleChip(key)}
                disabled={!active && count === 0}
                closeOnSelect={false}
              >
                <span class="min-w-0 flex-1 truncate">{CHIP_LABELS[key]}</span>
                <span class="text-muted-foreground tabular-nums">{count.toLocaleString()}</span>
              </DropdownMenu.CheckboxItem>
            {/each}
          </DropdownMenu.Group>
        {:else}
          {@render sortItems(DropdownMenu)}
        {/if}
        {#if listView.hasFilters}
          <DropdownMenu.Separator />
          <DropdownMenu.Item onSelect={() => listView.clearFilters()}>
            Clear filters
          </DropdownMenu.Item>
        {/if}
      </DropdownMenu.Content>
    {/snippet}
  </LazyDropdownMenu>
{/snippet}

{#snippet chipRow()}
  {#each visibleChipKeys as key (key)}
    <FilterChip
      pressed={listView.isChipActive(key)}
      onclick={() => listView.toggleChip(key)}
      icon={CHIP_ICON[key]}
      count={chipCountFor(key)}
      title={CHIP_TITLE[key]}
    >
      {CHIP_LABELS[key]}
    </FilterChip>
  {/each}
  {#if listView.hasFilters}
    <Button
      bind:ref={desktopClearBtn}
      variant="ghost"
      size="sm"
      class="text-primary h-8 px-2.5"
      onclick={handleDesktopClearFilters}
    >
      Clear
    </Button>
  {/if}
{/snippet}

<!-- The favourites only: the whole library is more than a phone holds. All of them, whatever is
     typed in the search field. -->
{#snippet downloadButton()}
  {#if favouritesView}
    <DownloadButton
      collection={{
        id: 'favourites',
        title: CHIP_LABELS['mh-liked'],
        subtitle: '',
        artwork: favourites[0] ? rowCoverUrlForSong(favourites[0]) : null
      }}
      songs={favourites}
    />
  {/if}
{/snippet}

<!-- Tracks header: rendered by TrackList INSIDE its scroller, so the bar is sticky and the large
     title, search, filter tokens and Play/Shuffle scroll away with the rows. -->
{#snippet tracksHeader()}
  <PageToolbarV2
    title={tracksTitle}
    meta={toolbarMeta}
    metaFrom="lg"
    search={searchField}
    matches={{ shown: listView.sorted.length, total: listTotal, detail: listDetail }}
    filterRow={compact ? undefined : chipRow}
  >
    {#snippet actions()}
      {#if !compact && (listView.sorted.length > 0 || libraryPending)}
        <PlaybackActionBar
          appearance="sm"
          onplay={playList}
          shuffleScope={shuffleScopes.library}
          disabled={playDisabled}
          trailing={downloadButton}
        />
      {/if}
      {#if listView.sorted.length > 0}
        <TrackSelectionToggleButton {selection} {compact} />
      {/if}
      {@render tracksMenu()}
    {/snippet}
  </PageToolbarV2>
  {#if browse}
    <ActiveBrowseFiltersV2
      {browse}
      focusFallbacks={[firstVisibleDesktopChip, () => sortFilterTriggerEl]}
      class="px-4 pt-1 pb-1 md:px-7"
    />
  {/if}
  {#if compact && listView.hasFilters && !titledByFilter}
    <div
      bind:this={compactFilterGroupEl}
      data-scroll-x=""
      role="group"
      aria-label="Active filters"
      class="no-scrollbar flex shrink-0 scroll-px-4 items-center gap-2 overflow-x-auto overflow-y-hidden px-4 py-1"
    >
      {#each listView.chips as key (key)}
        <button
          type="button"
          data-compact-filter-chip={key}
          onclick={() => handleCompactRemoveChip(key)}
          aria-label="Remove filter {CHIP_LABELS[key]}"
          class="bg-primary/12 text-primary text-subheadline focus-visible:ring-ring relative flex h-8 shrink-0 items-center gap-1 rounded-full pr-2 pl-3 font-medium whitespace-nowrap transition-transform duration-150 ease-[cubic-bezier(0.23,1,0.32,1)] after:absolute after:inset-x-0 after:-inset-y-1.5 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97]"
        >
          {CHIP_LABELS[key]}
          <X class="size-4" aria-hidden="true" />
        </button>
      {/each}
      <button
        bind:this={compactClearBtn}
        type="button"
        onclick={handleCompactClearFilters}
        class="text-primary text-subheadline focus-ring relative flex h-8 shrink-0 items-center rounded-xs px-2 font-medium after:absolute after:inset-x-0 after:-inset-y-1.5"
      >
        Clear
      </button>
    </div>
  {/if}
  {#if compact && (listView.sorted.length > 0 || libraryPending)}
    <PlaybackActionBar
      appearance="pill"
      onplay={playList}
      shuffleScope={shuffleScopes.library}
      disabled={playDisabled}
      trailing={downloadButton}
      class="px-4 pb-1"
    />
  {/if}
  {#if !isFriend && listView.isChipActive('local') && localNeedsReviewCount > 0}
    <div class="px-4 pt-1.5 pb-1 md:px-7">
      <a
        href="/inbox?tab=review"
        class="border-border bg-card hover:bg-accent focus-visible:ring-ring flex items-center justify-between gap-3 rounded-xl border px-3.5 py-2.5 transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
      >
        <span class="flex min-w-0 items-center gap-2.5">
          <span class="bg-warning size-2 shrink-0 rounded-full" aria-hidden="true"></span>
          <span class="text-subheadline min-w-0 truncate md:text-sm">
            <strong class="font-semibold tabular-nums">
              {localNeedsReviewCount.toLocaleString()}
            </strong>
            {localNeedsReviewCount === 1
              ? ' local file needs tag review'
              : ' local files need tag review'}
          </span>
        </span>
        <span
          class="text-warning-text text-subheadline flex shrink-0 items-center gap-0.5 font-semibold md:text-sm"
        >
          Review
          <ChevronRight class="size-4" aria-hidden="true" />
        </span>
      </a>
    </div>
  {/if}
{/snippet}

{#snippet tracksEmpty()}
  {#if search.value.trim()}
    <!-- In Favourites, clearing track chips would leave Favourites for My tracks: keep mh-liked
         and only clear active browse filters. -->
    {@const filtersOn = Boolean(browse) || (listView.hasFilters && !favouritesView)}
    <LibrarySearchEmptyStateV2
      query={search.value}
      filtersActive={filtersOn}
      onClearFilters={clearTrackAndBrowseFilters}
      onClearSearch={() => search.clear()}
      showSecondaryClearSearch
    />
  {:else if sharedFrom && trackListBase.length === 0 && !listView.hasFilters}
    <EmptyState
      icon={UsersRound}
      title="Nothing shared here"
      hint="This person shares no music with you at the moment."
      action={{ label: 'Open Shared with me', href: SHARED_WITH_ME_PATH }}
    />
  {:else if
    !sharedFrom &&
    !downloadedView &&
    songsStore.trackListSongs.length === 0 &&
    songsStore.grantors.length > 0
  }
    <EmptyState
      icon={Heart}
      title={favouritesView ? 'No favourites yet' : 'No tracks yet'}
      hint="Heart a song to add it here. Everything people share with you is in Shared with me."
      action={{ label: 'Open Shared with me', href: SHARED_WITH_ME_PATH }}
    />
  {:else if favouritesView}
    <EmptyState
      icon={Heart}
      title="No favourites yet"
      hint="Heart a track to add it here. My tracks holds everything you chose, hearted or not."
      action={{ label: 'Show My tracks', onclick: () => listView.clearFilters() }}
    />
  {:else if downloadedView}
    <EmptyState
      icon={ArrowDownToLine}
      title="No downloaded tracks"
      hint="Download an album, playlist, or song to play it on this phone without a connection."
      action={{ label: 'Show My tracks', onclick: () => listView.clearFilters() }}
    />
  {:else if listView.hasFilters}
    <EmptyState
      icon={ListMusic}
      title="No tracks match these filters"
      hint="Each filter's number is what it would leave, so a zero is the dead end."
      action={{ label: 'Clear filters', onclick: clearTrackAndBrowseFilters }}
    />
  {:else if browse && trackListBase.length > 0}
    <EmptyState
      icon={ListMusic}
      title={
        browse.yearUnknown || browse.decadeUnknown
          ? 'No tracks without a year'
          : `No tracks matching ${browseFilterLabel(browse)}`
      }
      hint="No tracks in your library match these filters."
      action={{
        label: 'Clear filters',
        onclick: clearBrowseFilter
      }}
    />
  {:else}
    <EmptyState
      icon={ListMusic}
      title={tracksEmptyCopy.title}
      hint={tracksEmptyCopy.hint}
      action={tracksEmptyCopy.action}
      secondaryActions={tracksEmptyCopy.secondaryActions}
    />
  {/if}
{/snippet}

{#if loadError && songCount === 0}
  <LibraryLoadErrorV2
    title={tracksTitle}
    retrying={isLoading}
    onRetry={() => void songsStore.loadSongs()}
  />
{:else}
  <!-- Tracks: the virtualized TrackList. The min-h-0 flex chain keeps its scroll viewport bounded
       so virtualization works. On a phone a row tap follows the tap rule; on desktop it toggles
       the detail overlay. -->
  <div bind:this={tracksRootEl} class="flex min-h-0 flex-1 flex-col overflow-hidden">
    <TrackList
      view={listView}
      {playbackSource}
      {isLoading}
      selectedId={tracksSelectedId}
      {selection}
      onSelect={selectTrack}
      onActivate={compact ? activateListTrack : undefined}
      header={tracksHeader}
      empty={tracksEmpty}
    />
    <BulkTrackActionBar bind:this={bulkBar} {selection} totalCount={listView.sorted.length} />
  </div>
{/if}
