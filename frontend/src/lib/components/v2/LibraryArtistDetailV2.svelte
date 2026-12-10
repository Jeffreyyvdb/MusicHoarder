<script lang="ts">
  import { untrack } from 'svelte';
  import { page } from '$app/state';
  import { ArrowUpDown, Heart } from '@lucide/svelte';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { Skeleton } from '#lib/components/ui/skeleton/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import LibraryAlbumsGridV2 from '#lib/components/v2/LibraryAlbumsGridV2.svelte';
  import TrackRowMenu from '#lib/components/v2/TrackRowMenu.svelte';
  import { activateTrack } from '#lib/components/v2/activate-track.ts';
  import TrackRowText from '#lib/components/v2/TrackRowText.svelte';
  import ArtistActionsV2 from '#lib/components/v2/ArtistActionsV2.svelte';
  import ArtistDiscographyV2 from '#lib/components/v2/ArtistDiscographyV2.svelte';
  import { ArtistPageState } from '#lib/stores/artist-page.svelte.ts';
  import { popularSongs, releaseCaption } from '#lib/artist-discography.ts';
  import { longpress, type LongPressPoint } from '#lib/actions/long-press.ts';
  import { swipeRow } from '#lib/actions/swipe-row.ts';
  import { ADD_TO_QUEUE_ICON, queueSong } from '#lib/queue/queue-actions.ts';
  import { DYNAMIC_TYPE_CHANGE, dynamicTypeScale } from '#lib/dynamic-type.ts';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import { titleOf } from '#lib/track-list-view.svelte.ts';
  import {
    ALBUM_SORT_OPTIONS,
    getArtistImageUrl,
    isAlbumSortKey,
    rowCoverFallbackForSong,
    rowCoverUrlForSong,
    sortAlbums,
    type AlbumSortKey,
    type AlbumStatusInfo,
    type AlbumSummary,
    type ApiSong,
    type ArtistRelease
  } from '#lib/api-client.ts';
  import { formatCount, formatDuration } from '#lib/formatters.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { canRequestMusic } from '#lib/auth/capabilities.ts';
  import {
    albumHref,
    fallbackArtist,
    playAll,
    playQueue,
    useGridScrollRestoration
  } from '#lib/library/library-route.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    artistName: string;
    scopedAlbums: AlbumSummary[];
    albumStatuses: Map<string, AlbumStatusInfo>;
    albumFilterLoading: boolean;
    albumFilterError: boolean;
    albumFilterRetrying: boolean;
    onRetryAlbumFilter: () => void;
    albumSort: AlbumSortKey;
    onAlbumSortChange: (sort: AlbumSortKey) => void;
    unreleasedOnly: boolean;
    onUnreleasedOnlyChange: (value: boolean) => void;
    unreleasedActive: boolean;
    canFilterUnreleased: boolean;
    unreleasedDetail: string;
    unreleasedCount: number;
    isLoading: boolean;
    libraryPending: boolean;
  };

  const {
    artistName,
    scopedAlbums,
    albumStatuses,
    albumFilterLoading,
    albumFilterError,
    albumFilterRetrying,
    onRetryAlbumFilter,
    albumSort,
    onAlbumSortChange,
    unreleasedOnly,
    onUnreleasedOnlyChange,
    unreleasedActive,
    canFilterUnreleased,
    unreleasedDetail,
    unreleasedCount,
    isLoading,
    libraryPending
  }: Props = $props();

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  let gridViewport = $state<HTMLElement | null>(null);
  useGridScrollRestoration(() => gridViewport);

  /** An artist page's songs come from the library and the artist's albums: both have to be in. */
  const artistPending = $derived(libraryPending || albumFilterLoading);

  const playbackSource = $derived.by(() => {
    const url = new URL(page.url.href);
    url.searchParams.delete('song');
    url.searchParams.delete('track');
    return {
      label: artistName,
      href: url.pathname + url.search,
      shuffleScope: shuffleScopes.library
    };
  });

  // The artist's albums are the server-narrowed cards (a compilation shows only this artist's
  // tracks), and their songs, in album order, are the artist's song list.
  const artistAlbums = $derived(sortAlbums(scopedAlbums, albumSort));
  const artistSongs = $derived(artistAlbums.flatMap((a) => a.songs));

  // Virtualize an artist's Tracks list just like TrackList: an artist can have thousands of tracks
  // (2,746 for one artist in a real library), and building them all into the DOM (even in idle
  // slices on desktop) left tens of thousands of nodes and thousands of hardware-skin covers in the
  // page, tanking scroll frames and INP. Only the rows within the viewport + overscan exist in the
  // DOM, positioned inside a full-height <ul> so the page keeps its exact height and scrollbar.
  let typeScale = $state(dynamicTypeScale());
  $effect(() => {
    const onChange = () => (typeScale = dynamicTypeScale());
    window.addEventListener(DYNAMIC_TYPE_CHANGE, onChange);
    return () => window.removeEventListener(DYNAMIC_TYPE_CHANGE, onChange);
  });
  const artistRowH = $derived(compact ? Math.max(64, Math.round(64 * typeScale)) : 56);
  const ARTIST_ROW_OVERSCAN = 8;

  let artistContentEl = $state<HTMLElement | null>(null);
  let artistSongsEl = $state<HTMLElement | null>(null);
  let artistScrollTop = $state(0);
  let artistViewportH = $state(typeof ResizeObserver === 'undefined' ? 900 : 0);
  let artistSongsTop = $state(0);

  const artistStart = $derived(
    artistViewportH > 0
      ? Math.max(
          0,
          Math.floor((artistScrollTop - artistSongsTop) / artistRowH) - ARTIST_ROW_OVERSCAN
        )
      : 0
  );
  const artistEnd = $derived(
    artistViewportH > 0
      ? Math.min(
          artistSongs.length,
          Math.max(
            0,
            Math.ceil((artistScrollTop - artistSongsTop + artistViewportH) / artistRowH) +
              ARTIST_ROW_OVERSCAN
          )
        )
      : 0
  );
  const visibleArtistSongs = $derived(artistSongs.slice(artistStart, artistEnd));

  $effect(() => {
    const vp = gridViewport;
    const content = artistContentEl;
    const list = artistSongsEl;
    if (!vp || !content || !list) return;

    const onScroll = () => {
      artistScrollTop = vp.scrollTop;
    };
    vp.addEventListener('scroll', onScroll, { passive: true });

    // Measure inside ResizeObserver (after layout, before paint) so we never force an early layout
    // pass, and re-measure whenever anything above the Tracks list mounts or changes height
    // (Popular, Discography, "Show all", the album grid, or window resizes).
    const measure = () => {
      const vpRect = vp.getBoundingClientRect();
      artistViewportH = vp.clientHeight;
      artistScrollTop = vp.scrollTop;
      artistSongsTop = list.getBoundingClientRect().top - vpRect.top + vp.scrollTop;
    };
    const ro = new ResizeObserver(measure);
    const observeAll = () => {
      ro.disconnect();
      ro.observe(vp);
      ro.observe(list);
      for (const child of content.children) ro.observe(child);
    };
    const mo = new MutationObserver(observeAll);
    observeAll();
    mo.observe(content, { childList: true });

    return () => {
      vp.removeEventListener('scroll', onScroll);
      ro.disconnect();
      mo.disconnect();
    };
  });

  $effect(() => {
    if (artistName) tabMemory.setTitle(page.url, artistName);
  });

  // A desktop bar shows Back only when a page asks; a pushed artist view does.
  const desktopBack = $derived(
    compact ? undefined : tabMemory.backTarget(page.url, page.data.user)
  );

  function selectTrack(song: ApiSong, play: () => void) {
    if (songDetail.isOpen && songDetail.target?.songId === song.id) songDetail.close();
    else songDetail.open(song.id, undefined, { play });
  }

  function activateArtistSong(song: ApiSong, index: number, list: ApiSong[] = artistSongs) {
    const play = () => playQueue(list, index, playbackSource);
    if (compact) activateTrack(song.id, play);
    else selectTrack(song, play);
  }

  // ── the artist page's Spotify half: Popular, what you liked, the discography, Follow ──
  // "Popular" is your own most-played songs of theirs: the only listener counted here is you.
  function statsFor(song: ApiSong) {
    const stats = songsStore.playStatsOf(song);
    return {
      plays: stats.playCount ?? 0,
      lastPlayed: stats.lastPlayedAtUtc ? Date.parse(stats.lastPlayedAtUtc) || 0 : 0,
      liked: Boolean(songsStore.likedAtOf(song))
    };
  }
  let popularExpanded = $state(false);
  let artistHeroTitle = $state<HTMLElement | null>(null);
  const popularAll = $derived(popularSongs(artistSongs, statsFor, 10));
  const popular = $derived(popularExpanded ? popularAll : popularAll.slice(0, 5));
  const likedArtistSongs = $derived(artistSongs.filter((s) => Boolean(songsStore.likedAtOf(s))));
  $effect(() => {
    // A new artist starts collapsed.
    void artistName;
    popularExpanded = false;
  });

  // The catalog side queues downloads, so only an account that may request music asks for it.
  const showCatalog = $derived(canRequestMusic(page.data.user));
  const artistPage = new ArtistPageState();
  $effect(() => {
    if (showCatalog && artistName && untrack(() => artistPage.artist) !== artistName) {
      void artistPage.load(artistName);
    }
  });
  /** The newest release that is out — Spotify's "Artist pick" spot. */
  const latestRelease = $derived(
    showCatalog ? (artistPage.data?.releases.find((r) => !r.upcoming) ?? null) : null
  );
  const artistAlbumByTitle = $derived.by(() => {
    const map = new Map<string, AlbumSummary>();
    for (const album of artistAlbums) {
      const key = album.title.toLowerCase();
      if (!map.has(key)) map.set(key, album);
    }
    return map;
  });
  function releaseHref(release: ArtistRelease): string | null {
    const album = artistAlbumByTitle.get((release.libraryAlbum ?? release.title).toLowerCase());
    return album ? albumHref(album) : null;
  }

  type RowMenu = { openAt: (point: LongPressPoint) => void };
  const artistMenus: Record<number, RowMenu | undefined> = {};

  const artistMeta = $derived.by(() => {
    // Held open (not dropped) while this artist's songs and albums load, so the title doesn't jump
    // or flash "0 tracks" when the library arrives after the album filter.
    if (artistPending || albumFilterError) return '\u00a0';
    const albums = `${artistAlbums.length} album${artistAlbums.length === 1 ? '' : 's'}`;
    // "tracks", as the nav, the Artists list and every other count say.
    const tracks = `${artistSongs.length} track${artistSongs.length === 1 ? '' : 's'}`;
    return `${albums} · ${tracks}${unreleasedActive ? ' · Unreleased only' : ''}`;
  });
  /** Loaded, and none of this artist's songs are here: a followed artist's page is catalog only. */
  const ownsNothing = $derived(artistSongs.length === 0 && !artistPending && !albumFilterError);
  /** The hero's line: what you have of them (or that you have nothing yet), and the follow. */
  const heroMeta = $derived.by(() => {
    const following = showCatalog && artistPage.data?.follow ? 'Following' : null;
    const have = ownsNothing ? 'Not in your library yet' : artistMeta;
    return [have, following].filter(Boolean).join(' · ');
  });
</script>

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
          if (isAlbumSortKey(v)) onAlbumSortChange(v);
        }}
      >
        <DropdownMenu.GroupHeading class="text-muted-foreground px-2 py-1 text-xs font-medium">
          Sort by
        </DropdownMenu.GroupHeading>
        {#each ALBUM_SORT_OPTIONS as option (option.key)}
          <DropdownMenu.RadioItem value={option.key}>{option.label}</DropdownMenu.RadioItem>
        {/each}
      </DropdownMenu.RadioGroup>
      {#if canFilterUnreleased}
        <DropdownMenu.Separator />
        <!-- The two confidence tiers used to live in a hover tooltip; they are a resting footnote now. -->
        <DropdownMenu.CheckboxItem
          checked={unreleasedOnly}
          onCheckedChange={(v) => onUnreleasedOnlyChange(v)}
          closeOnSelect={false}
        >
          <span class="flex min-w-0 flex-1 flex-col">
            <span>Unreleased only</span>
            <span class="text-muted-foreground pointer-coarse:text-footnote text-xs"
              >{unreleasedDetail}</span
            >
          </span>
          <span class="text-muted-foreground tabular-nums">{unreleasedCount.toLocaleString()}</span>
        </DropdownMenu.CheckboxItem>
      {/if}
    </DropdownMenu.Content>
  </DropdownMenu.Root>
{/snippet}

<!-- An artist's song row: the phone row design (48pt art, title over album, ⋯). Used in flow for
     Popular (5–10 rows) and virtually positioned inside the Tracks list (`virtual = true`). -->
{#snippet artistSongRow(
  song: ApiSong,
  index: number,
  list: ApiSong[] = artistSongs,
  ranked = false,
  virtual = false,
  /** Rows on screen, when fewer than `list` (Popular before See more): the last one has no hairline. */
  shown = list.length
)}
  {@const isLoaded = playerStore.currentSong?.id === song.id}
  {@const plays = ranked ? (songsStore.playStatsOf(song).playCount ?? 0) : 0}
  <li
    aria-setsize={virtual ? list.length : undefined}
    aria-posinset={virtual ? index + 1 : undefined}
    use:longpress={{ onlongpress: (p) => artistMenus[song.id]?.openAt(p) }}
    use:swipeRow={{
      side: 'leading',
      tone: 'primary',
      icon: ADD_TO_QUEUE_ICON,
      onswipe: () => queueSong(song)
    }}
    oncontextmenu={(e) => {
      e.preventDefault();
      artistMenus[song.id]?.openAt({ x: e.clientX, y: e.clientY });
    }}
    style={virtual ? `top: ${index * artistRowH}px; height: ${artistRowH}px;` : undefined}
    class={cn(
      'group has-[[data-row-main]:active]:bg-accent md:hover:bg-accent flex items-center pr-1 transition-colors duration-100 md:rounded-lg',
      virtual ? 'absolute inset-x-0' : 'relative min-h-16 md:min-h-14',
      index < shown - 1 &&
        "after:bg-separator after:absolute after:right-0 after:bottom-0 after:left-[76px] after:h-(--hairline) after:content-[''] md:after:left-[68px]",
      ranked && index < shown - 1 && 'after:left-[104px] md:after:left-[96px]'
    )}
  >
    <button
      type="button"
      data-row-main=""
      onclick={() => activateArtistSong(song, index, list)}
      aria-current={isLoaded ? 'true' : undefined}
      class={cn(
        'focus-visible:ring-ring flex min-w-0 flex-1 items-center gap-3 pl-4 text-left focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset md:pl-2',
        virtual ? 'h-full' : 'min-h-16 md:min-h-14'
      )}
    >
      {#if ranked}
        <span
          class="text-muted-foreground text-body w-4 shrink-0 text-center tabular-nums md:text-sm"
          aria-hidden="true"
        >
          {index + 1}
        </span>
      {/if}
      <span class="relative shrink-0">
        <Cover
          artist={fallbackArtist(song)}
          title={song.album ?? titleOf(song)}
          coverUrl={rowCoverUrlForSong(song)}
          fallbackUrl={rowCoverFallbackForSong(song)}
          size={48}
          corner={6}
          caption={false}
          dprCap={3}
          class="md:size-10!"
        />
        {#if isLoaded}
          <!-- The loaded song: an equalizer over its art, as in Tracks. -->
          <span
            class="absolute inset-0 grid place-items-center rounded-[6px] bg-black/45 text-white"
            aria-hidden="true"
          >
            <span class={cn('mh-eq', playerStore.isPlaying && 'is-playing')}>
              <i></i><i></i><i></i>
            </span>
          </span>
        {/if}
      </span>
      <!-- The same text column as Tracks (heart, Review and shared marks included); the artist
           is the page, so the second line names the album. -->
      <TrackRowText
        {song}
        loaded={isLoaded}
        opensPlayer={isLoaded && compact}
        secondary={ranked
          ? `${plays > 0 ? `${plays.toLocaleString()} play${plays === 1 ? '' : 's'} · ` : ''}${song.album ?? '—'}`
          : `${song.album ?? '—'}${song.year ? ` · ${song.year}` : ''}`}
      />
      <span class="text-muted-foreground hidden text-xs tabular-nums md:inline">
        {formatDuration(song.durationSeconds)}
      </span>
    </button>
    <TrackRowMenu
      bind:this={() => artistMenus[song.id], (m) => (artistMenus[song.id] = m)}
      {song}
      showArtist={false}
      onplay={() => playQueue(list, index, playbackSource)}
    />
  </li>
{/snippet}

<!-- Artist view: a pushed page (Back → wherever you came from, else Artists). -->
<ScrollArea bind:viewportRef={gridViewport} class="min-h-0 flex-1">
  <!-- The hero's name is the title (Apple Music's album page): the bar's inline title fades in
       once it scrolls under, so the name is never shown twice at rest. -->
  <PageToolbarV2
    title={artistName}
    back={desktopBack}
    largeTitle={false}
    collapseAfter={artistHeroTitle}
  >
    {#snippet actions()}
      {@render albumsMenu()}
    {/snippet}
  </PageToolbarV2>

  <div bind:this={artistContentEl} class="flex flex-col gap-7 pb-6 md:gap-8 md:px-7">
    <!-- Hero, after Spotify's artist header: a big round portrait, the name large, what you have
         of them, then the action row (Play, Shuffle, Follow, More). -->
    <div class="flex flex-col gap-5">
      <div class="flex flex-col items-center gap-4 pt-2 md:flex-row md:items-end md:gap-7 md:pt-4">
        <Cover
          eager
          artist={artistAlbums[0]?.artist ?? artistName}
          title={artistAlbums[0]?.title ?? artistName}
          coverUrl={getArtistImageUrl(artistName)}
          fallbackUrl={artistPage.data?.catalog.pictureUrl ?? artistAlbums[0]?.coverUrl ?? null}
          size={compact ? 160 : 208}
          corner={compact ? 80 : 104}
          caption={false}
          dprCap={3}
          class="shrink-0 shadow-[0_10px_30px_rgb(0_0_0/0.25)]"
        />
        <div
          class="flex w-full min-w-0 flex-col items-center gap-1 text-center md:w-auto md:flex-1 md:items-start md:pb-2 md:text-left"
        >
          <!-- Wraps rather than truncates: the name is what identifies the page. A name with no
               spaces breaks anywhere instead of running off both edges of a centred column. -->
          <h2
            bind:this={artistHeroTitle}
            data-mh-hero-title=""
            title={artistName}
            class="line-clamp-3 max-w-full text-[34px] leading-tight font-black tracking-tight text-balance [overflow-wrap:anywhere] md:text-5xl lg:text-7xl"
          >
            {artistName}
          </h2>
          <p class="text-muted-foreground text-subheadline md:text-sm">
            {heroMeta}
          </p>
        </div>
      </div>
      <ArtistActionsV2
        page={showCatalog ? artistPage : null}
        canPlay={artistSongs.length > 0}
        playPending={artistPending}
        onplay={() => playAll(artistSongs, playbackSource)}
        shuffleScope={shuffleScopes.library}
      />
    </div>

    {#if artistPending}
      <!-- Until the artist's songs are in, the page is the hero and a Popular list of the size it
           will have. Everything under Popular waits for it too: Popular, You liked and Latest
           release come from the library, so a section drawn earlier would be pushed down. -->
      <section aria-busy="true" aria-label="Loading popular songs">
        <h2 class="text-title-2 mb-1 px-4 md:px-0 md:text-lg">Popular</h2>
        <ul aria-hidden="true">
          {#each { length: 5 } as _, i (i)}
            <li class="flex min-h-16 items-center gap-3 pr-1 pl-4 md:min-h-14 md:pl-2">
              <span class="w-4 shrink-0"></span>
              <Skeleton class="size-12 shrink-0 rounded-[6px] md:size-10" />
              <span class="flex min-w-0 flex-1 flex-col gap-1.5">
                <Skeleton class="h-3.5 w-2/5 rounded-full" />
                <Skeleton class="h-3 w-3/5 rounded-full" />
              </span>
            </li>
          {/each}
        </ul>
      </section>
    {:else if popularAll.length > 0 || likedArtistSongs.length > 0 || latestRelease}
      <div class="grid grid-cols-1 gap-7 lg:grid-cols-[minmax(0,1fr)_320px] lg:gap-10">
        {#if popularAll.length > 0}
          <section aria-labelledby="artist-popular-heading">
            <h2 id="artist-popular-heading" class="text-title-2 mb-1 px-4 md:px-0 md:text-lg">
              Popular
            </h2>
            <ul id="artist-popular-list">
              {#each popular as song, index (song.id)}
                {@render artistSongRow(song, index, popularAll, true, false, popular.length)}
              {/each}
            </ul>
            {#if popularAll.length > 5}
              <button
                type="button"
                aria-expanded={popularExpanded}
                aria-controls="artist-popular-list"
                class="text-muted-foreground hover:text-foreground focus-visible:ring-ring text-subheadline relative mt-1 ml-4 h-11 rounded-sm font-semibold focus-visible:ring-2 focus-visible:outline-hidden md:ml-2 md:h-8 md:text-sm"
                onclick={() => (popularExpanded = !popularExpanded)}
              >
                {popularExpanded ? 'Show less' : 'See more'}
              </button>
            {/if}
          </section>
        {/if}

        {#if likedArtistSongs.length > 0 || latestRelease}
          <div class="flex flex-col gap-7 px-4 md:px-0">
            {#if likedArtistSongs.length > 0}
              <section aria-labelledby="artist-liked-heading">
                <h2 id="artist-liked-heading" class="text-title-2 mb-3 md:text-lg">You liked</h2>
                <button
                  type="button"
                  class="hover:bg-accent focus-visible:ring-ring -mx-2 flex w-[calc(100%+1rem)] items-center gap-4 rounded-xl p-2 text-left focus-visible:ring-2 focus-visible:outline-hidden"
                  onclick={() => playAll(likedArtistSongs, playbackSource)}
                  aria-label={`Play the ${formatCount(likedArtistSongs.length, 'song')} you liked by ${artistName}`}
                >
                  <span class="relative shrink-0">
                    <Cover
                      artist={artistName}
                      title={artistName}
                      coverUrl={getArtistImageUrl(artistName)}
                      fallbackUrl={artistAlbums[0]?.coverUrl ?? null}
                      size={72}
                      corner={36}
                      caption={false}
                    />
                    <span
                      class="bg-primary text-primary-foreground absolute -right-0.5 -bottom-0.5 grid size-6 place-items-center rounded-full ring-2 ring-(--background)"
                    >
                      <Heart class="size-3.5" fill="currentColor" aria-hidden="true" />
                    </span>
                  </span>
                  <span class="min-w-0">
                    <span class="text-headline block md:text-sm md:font-semibold">
                      {likedArtistSongs.length} song{likedArtistSongs.length === 1 ? '' : 's'}
                    </span>
                    <span class="text-muted-foreground text-subheadline block truncate md:text-xs"
                      >By {artistName}</span
                    >
                  </span>
                </button>
              </section>
            {/if}

            {#if latestRelease}
              {@const href = releaseHref(latestRelease)}
              <section aria-labelledby="artist-latest-heading">
                <h2 id="artist-latest-heading" class="text-title-2 mb-3 md:text-lg">
                  Latest release
                </h2>
                <svelte:element
                  this={href ? 'a' : 'div'}
                  {href}
                  class="hover:bg-accent focus-visible:ring-ring -mx-2 flex items-center gap-4 rounded-xl p-2 focus-visible:ring-2 focus-visible:outline-hidden"
                >
                  <Cover
                    artist={artistName}
                    title={latestRelease.title}
                    coverUrl={latestRelease.coverUrl}
                    size={72}
                    corner={8}
                    caption={false}
                    class="shrink-0"
                  />
                  <span class="min-w-0">
                    <span class="text-headline block truncate md:text-sm md:font-semibold"
                      >{latestRelease.title}</span
                    >
                    <span class="text-muted-foreground text-subheadline block md:text-xs"
                      >{releaseCaption(latestRelease)}</span
                    >
                  </span>
                </svelte:element>
              </section>
            {/if}
          </div>
        {/if}
      </div>
    {/if}

    {#if showCatalog && !artistPending}
      <ArtistDiscographyV2 state={artistPage} hrefFor={releaseHref} {compact} />
    {/if}

    <!-- An artist you follow but own nothing of has only the catalog to show; no empty grid. -->
    {#if albumFilterError}
      <section aria-labelledby="artist-albums-heading">
        <h2 id="artist-albums-heading" class="text-title-2 mb-2 px-4 md:px-0 md:text-lg">
          {showCatalog ? 'In your library' : 'Albums'}
        </h2>
        <LoadErrorState
          variant="row"
          title="Couldn't load albums"
          detail="MusicHoarder couldn't load this artist's albums from your library."
          retrying={albumFilterRetrying}
          onRetry={onRetryAlbumFilter}
        />
      </section>
    {:else if !artistPending && !(showCatalog && ownsNothing)}
      <section aria-labelledby="artist-albums-heading">
        <h2 id="artist-albums-heading" class="text-title-2 mb-2 px-4 md:px-0 md:text-lg">
          {showCatalog ? 'In your library' : 'Albums'}
        </h2>
        <div class="px-3 md:-mx-1 md:px-0">
          <LibraryAlbumsGridV2
            albums={artistAlbums}
            hrefFor={albumHref}
            isLoading={isLoading || albumFilterLoading}
            statuses={albumStatuses}
            menu
            showArtistLink={false}
          />
        </div>
      </section>
    {/if}

    {#if artistSongs.length > 0}
      <section aria-labelledby="artist-songs-heading">
        <h2 id="artist-songs-heading" class="text-title-2 mb-1 px-4 md:px-0 md:text-lg">Tracks</h2>
        <ul
          bind:this={artistSongsEl}
          class="relative [contain:layout_style]"
          style="height: {artistSongs.length * artistRowH}px;"
        >
          {#each visibleArtistSongs as song, vi (song.id)}
            {@const index = artistStart + vi}
            {@render artistSongRow(song, index, artistSongs, false, true)}
          {/each}
        </ul>
      </section>
    {/if}
  </div>
</ScrollArea>
