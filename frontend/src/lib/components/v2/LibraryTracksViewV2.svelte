<script lang="ts">
  import { untrack } from 'svelte';
  import { page } from '$app/state';
  import { afterNavigate } from '$app/navigation';
  import { isFavouritesView } from '#lib/nav.ts';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import {
    ArrowDownToLine,
    ArrowUpDown,
    ChevronRight,
    FileText,
    HardDrive,
    Heart,
    Link2,
    ListMusic,
    Music2,
    Play,
    Search,
    Sparkles,
    Video,
    X
  } from '@lucide/svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import DownloadButton from '#lib/components/v2/DownloadButton.svelte';
  import ShuffleToggle from '#lib/components/v2/ShuffleToggle.svelte';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import TrackList from '#lib/components/file-browser/TrackList.svelte';
  import FilterChip from '#lib/components/v2/FilterChip.svelte';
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
  import { rowCoverUrlForSong, type ApiSong } from '#lib/api-client.ts';
  import { parseBrowseFilter, applyBrowseFilter, browseFilterLabel } from '#lib/browse-filter.ts';
  import { formatCount, formatFileSize, formatTotalDuration } from '#lib/formatters.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { useSearchStatusAnnouncer } from '#lib/hooks/search-status-announcer.svelte.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import {
    createEmptyLibraryController,
    createUnreleasedFilter,
    formatSharedBySuffix,
    playAll,
    playQueue,
    sessionGet,
    sessionSet,
    useSongDeepLink,
    useSongsStoreLifecycle
  } from '#lib/library/library-route.svelte.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { cn } from '#lib/utils.ts';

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
  const localFilesView = $derived(chips.length === 1 && chips[0] === 'local');
  const downloadedView = $derived(chips.length === 1 && chips[0] === 'downloaded');
  const offlinePlaylist = $derived(downloadedView && page.url.searchParams.get('offline') === '1');
  const tracksTitle = $derived(
    favouritesView
      ? CHIP_LABELS['mh-liked']
      : downloadedView
        ? offlinePlaylist
          ? 'Offline Songs'
          : CHIP_LABELS.downloaded
        : localFilesView
          ? 'Local Files'
          : 'My tracks'
  );
  const localNeedsReviewCount = $derived(
    !isFriend && chips.includes('local')
      ? summarizeScannedLocalFiles(songsStore.trackListSongs).needsReview
      : 0
  );

  function setChips(next: ChipKey[]) {
    const url = new URL(page.url.href);
    const value = serializeChips(next);
    if (value) url.searchParams.set('f', value);
    else url.searchParams.delete('f');
    // A replace, not a page: Back must leave Tracks, not step through chip states.
    void replaceUrl(url.pathname + url.search);
  }

  function clearBrowseFilter() {
    const url = new URL(page.url.href);
    url.searchParams.delete('year');
    url.searchParams.delete('artist');
    void replaceUrl(url.pathname + url.search);
  }

  let query = $state(untrack(() => sessionGet('mh-lib-search:tracks')) ?? '');
  afterNavigate(({ to }) => {
    const search = to?.url.searchParams.get('q');
    if (search != null) query = search;
  });
  $effect(() => {
    sessionSet('mh-lib-search:tracks', query);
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
      if (song) list.push(song);
    }
    return list;
  });
  const trackListBase = $derived(
    chips.includes('downloaded') ? downloadedSongs : songsStore.trackListSongs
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
    searchQuery: () => query,
    chips: () => chips,
    onChipsChange: setChips,
    likedAtOf: (s) => songsStore.likedAtOf(s),
    isDownloaded: (s) => downloadsStore.downloadedSongIds.has(s.id)
  });

  const playbackSource = $derived.by(() => {
    const url = new URL(page.url.href);
    url.searchParams.delete('song');
    url.searchParams.delete('track');
    url.searchParams.set('q', query);
    const label = offlinePlaylist
      ? 'Offline Songs'
      : chips.length === 1
        ? CHIP_LABELS[chips[0]]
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
    video: Video,
    lyrics: FileText,
    unreleased: Sparkles
  };
  const CHIP_TITLE = $derived<Record<ChipKey, string>>({
    'spotify-liked': 'Tracks you own that are saved in your Spotify Liked Songs, newest save first',
    'mh-liked': 'Tracks you added to your favourites here — independent of Spotify',
    downloaded: 'Tracks downloaded to this iPhone for offline listening',
    local:
      'Files a scan found already sitting in your source library, rather than something MusicHoarder downloaded. Includes ones still waiting on review.',
    added: 'Tracks you imported yourself from a URL',
    video: 'Tracks with a music video downloaded',
    lyrics: 'Tracks with synced or plain lyrics',
    unreleased: `Unreleased tracks — ${unreleased.detail}`
  });

  const visibleChipKeys = $derived.by((): readonly ChipKey[] => {
    if (isFriend) {
      return downloadsStore.available
        ? ['mh-liked', 'downloaded', 'video', 'lyrics']
        : FRIEND_CHIP_KEYS;
    }
    return downloadsStore.available ? CHIP_KEYS : CHIP_KEYS.filter((key) => key !== 'downloaded');
  });
  function chipCountFor(key: ChipKey): number {
    if (key === 'downloaded' && !listView.hasFilters && !browse && !query.trim()) {
      return downloadedSongs.length;
    }
    return listView.countFor(key);
  }
  const visibleSortKeys = $derived(isFriend ? SORT_KEYS.filter((k) => k !== 'spotify') : SORT_KEYS);
  const sharedBySuffix = $derived(formatSharedBySuffix(songsStore.grantors));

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
    query: () => query,
    shown: () => listView.sorted.length,
    total: () => listView.songs.length,
    singular: 'track',
    plural: 'tracks',
    loading: () => libraryPending,
    error: () => Boolean(loadError && songCount === 0)
  });
</script>

{#snippet searchField()}
  <!-- Warm the search cache before typing starts, so the first keystroke only has to assemble
       already-folded rows instead of folding all of them inside it. -->
  <SearchField
    bind:value={query}
    label="Search tracks"
    onfocus={() => warmSearchCache(trackListBase)}
    onpointerdown={() => warmSearchCache(trackListBase)}
  />
{/snippet}

{#snippet sortItems()}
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
    <DropdownMenu.Content align="end" class="max-h-[min(75svh,40rem)] w-64 pointer-coarse:w-72">
      {#if compact}
        <DropdownMenu.Sub>
          <DropdownMenu.SubTrigger>
            <span class="flex min-w-0 flex-1 flex-col">
              <span>Sort by</span>
              <span class="text-muted-foreground text-footnote truncate">
                {SORT_MENU_LABELS[listView.sortKey]} · {listView.sortDir === 'asc'
                  ? 'Ascending'
                  : 'Descending'}
              </span>
            </span>
          </DropdownMenu.SubTrigger>
          <DropdownMenu.SubContent class="max-h-[min(70svh,36rem)] overflow-y-auto">
            {@render sortItems()}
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
        {@render sortItems()}
      {/if}
      {#if listView.hasFilters}
        <DropdownMenu.Separator />
        <DropdownMenu.Item onSelect={() => listView.clearFilters()}>Clear filters</DropdownMenu.Item
        >
      {/if}
    </DropdownMenu.Content>
  </DropdownMenu.Root>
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
      variant="ghost"
      size="sm"
      class="text-primary h-8 px-2.5"
      onclick={() => listView.clearFilters()}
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

{#snippet desktopPlayButtons(onplay: () => void, disabled = false)}
  <div class="flex shrink-0 gap-2">
    <Button size="sm" class="h-8 gap-1.5 rounded-full px-3" {disabled} onclick={onplay}>
      <Play class="size-4" fill="currentColor" /> Play
    </Button>
    <ShuffleToggle scope={shuffleScopes.library} appearance="sm" />
    {@render downloadButton()}
  </div>
{/snippet}

{#snippet playPills(onplay: () => void, className = '', disabled = false)}
  {#if compact}
    <div class={cn('flex shrink-0 gap-3 px-4', className)}>
      <Button variant="gray" size="pill" class="text-primary flex-1" {disabled} onclick={onplay}>
        <Play fill="currentColor" /> Play
      </Button>
      <ShuffleToggle scope={shuffleScopes.library} appearance="pill" class="flex-1" />
      {@render downloadButton()}
    </div>
  {:else}
    {@render desktopPlayButtons(onplay, disabled)}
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
    matches={{ shown: listView.sorted.length, total: listView.songs.length, detail: listDetail }}
    filterRow={compact ? undefined : chipRow}
  >
    {#snippet actions()}
      {#if !compact && (listView.sorted.length > 0 || libraryPending)}
        {@render desktopPlayButtons(playList, playDisabled)}
      {/if}
      {@render tracksMenu()}
    {/snippet}
  </PageToolbarV2>
  {#if compact && listView.hasFilters}
    <div
      data-scroll-x=""
      role="group"
      aria-label="Active filters"
      class="no-scrollbar flex shrink-0 scroll-px-4 items-center gap-2 overflow-x-auto overflow-y-hidden px-4 py-1"
    >
      {#each listView.chips as key (key)}
        <button
          type="button"
          onclick={() => listView.toggleChip(key)}
          aria-label="Remove filter {CHIP_LABELS[key]}"
          class="bg-primary/12 text-primary text-subheadline focus-visible:ring-ring relative flex h-8 shrink-0 items-center gap-1 rounded-full pr-2 pl-3 font-medium whitespace-nowrap transition-transform duration-150 ease-[cubic-bezier(0.23,1,0.32,1)] after:absolute after:inset-x-0 after:-inset-y-1.5 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97]"
        >
          {CHIP_LABELS[key]}
          <X class="size-4" aria-hidden="true" />
        </button>
      {/each}
      <button
        type="button"
        onclick={() => listView.clearFilters()}
        class="text-primary text-subheadline relative flex h-8 shrink-0 items-center px-2 font-medium after:absolute after:inset-x-0 after:-inset-y-1.5 focus-visible:underline focus-visible:outline-hidden"
      >
        Clear
      </button>
    </div>
  {/if}
  {#if compact && (listView.sorted.length > 0 || libraryPending)}
    {@render playPills(playList, 'pb-1', playDisabled)}
  {/if}
  {#if !isFriend && listView.isChipActive('local') && localNeedsReviewCount > 0}
    <div class="px-4 pt-1.5 pb-1 md:px-7">
      <a
        href="/inbox?tab=review"
        data-mh-local-review-banner=""
        class="border-border bg-card hover:bg-accent focus-visible:ring-ring flex items-center justify-between gap-3 rounded-xl border px-3.5 py-2.5 transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
      >
        <span class="flex min-w-0 items-center gap-2.5">
          <span class="bg-warning size-2 shrink-0 rounded-full" aria-hidden="true"></span>
          <span class="text-subheadline min-w-0 truncate md:text-sm">
            <strong class="font-semibold tabular-nums"
              >{localNeedsReviewCount.toLocaleString()}</strong
            >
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
  {#if query.trim()}
    <!-- In Favourites, clearing the filters would leave Favourites for My tracks: offer the search. -->
    {@const filtersOn = listView.hasFilters && !favouritesView}
    <EmptyState
      role={null}
      icon={Search}
      title={`No results for “${query.trim()}”`}
      hint={filtersOn
        ? 'Nothing matches both the search and the filters.'
        : 'Check the spelling or try another search.'}
      action={filtersOn
        ? { label: 'Clear filters', onclick: () => listView.clearFilters() }
        : { label: 'Clear search', onclick: () => (query = '') }}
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
      hint="Download an album, playlist, or song to play it on this iPhone without a connection."
      action={{ label: 'Show My tracks', onclick: () => listView.clearFilters() }}
    />
  {:else if listView.hasFilters}
    <EmptyState
      icon={ListMusic}
      title="No tracks match these filters"
      hint="Each filter's number is what it would leave, so a zero is the dead end."
      action={{ label: 'Clear filters', onclick: () => listView.clearFilters() }}
    />
  {:else if browse && trackListBase.length > 0}
    <EmptyState
      icon={ListMusic}
      title={browse.artist
        ? `No tracks by ${browseFilterLabel(browse)}`
        : browse.yearUnknown
          ? 'No tracks without a year'
          : `No tracks from ${browseFilterLabel(browse)}`}
      hint={browse.artist
        ? 'No tracks in your library match this artist filter.'
        : 'No tracks in your library match this year filter.'}
      action={{
        label: browse.artist ? 'Clear artist filter' : 'Clear year filter',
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
  <ScrollArea class="min-h-0 flex-1">
    <PageToolbarV2 title={tracksTitle} />
    <LoadErrorState
      variant="empty"
      title="Couldn't load your library"
      detail="MusicHoarder couldn't reach the server. Your library is safe. Try again in a moment."
      retrying={isLoading}
      onRetry={() => void songsStore.loadSongs()}
    />
  </ScrollArea>
{:else}
  <!-- Tracks: the virtualized TrackList. The min-h-0 flex chain keeps its scroll viewport bounded
       so virtualization works. On a phone a row tap follows the tap rule; on desktop it toggles
       the detail overlay. -->
  <div class="flex min-h-0 flex-1 flex-col overflow-hidden">
    <TrackList
      view={listView}
      {playbackSource}
      {isLoading}
      selectedId={tracksSelectedId}
      onSelect={selectTrack}
      onActivate={compact ? activateListTrack : undefined}
      header={tracksHeader}
      empty={tracksEmpty}
    />
  </div>
{/if}
