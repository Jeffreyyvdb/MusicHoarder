<script lang="ts">
  import type { Snippet } from 'svelte';
  import { AudioLines, ChevronRight, Disc3 } from '@lucide/svelte';
  import { page } from '$app/state';
  import { toast } from 'svelte-sonner';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import AccountButton from '#lib/components/v2/AccountButton.svelte';
  import FilterChip from '#lib/components/v2/FilterChip.svelte';
  import LibraryAlbumsGridV2 from '#lib/components/v2/LibraryAlbumsGridV2.svelte';
  import LibraryArtV2 from '#lib/components/v2/LibraryArtV2.svelte';
  import LibraryEntryV2 from '#lib/components/v2/LibraryEntryV2.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import TrackRowMenu from '#lib/components/v2/TrackRowMenu.svelte';
  import { activateTrack } from '#lib/components/v2/activate-track.ts';
  import TrackRowText from '#lib/components/v2/TrackRowText.svelte';
  import { longpress, type LongPressPoint } from '#lib/actions/long-press.ts';
  import { verticalWheel } from '#lib/actions/vertical-wheel.ts';
  import {
    rowCoverFallbackForSong,
    rowCoverUrlForSong,
    seededOrder,
    sortAlbumsByRecency,
    sortSongsByRecentlyLiked,
    toPlayerSong,
    triggerEnrichmentScan,
    type AlbumSummary,
    type ApiSong,
    type GroupSummary
  } from '#lib/api-client.ts';
  import { canRequestMusic } from '#lib/auth/capabilities.ts';
  import { formatCount } from '#lib/formatters.ts';
  import {
    entryKey,
    entryTitle,
    entryHref,
    sortFeed,
    type LibraryEntry
  } from '#lib/library-feed.ts';
  import { emptyLibraryState } from '#lib/library/empty-library-actions.ts';
  import { albumHref } from '#lib/library/last-played.ts';
  import { overviewDailySeed } from '#lib/library/overview-seed.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { createLibraryFeed } from '#lib/stores/library-feed.svelte.ts';
  import { pipelineOverlay } from '#lib/stores/pipeline-overlay.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { titleOf } from '#lib/track-list-view.svelte.ts';
  import { cn } from '#lib/utils.ts';

  // Home: Spotify's information architecture in MusicHoarder's iOS dress. A phone opens on the
  // avatar and a row of pills (no large title, no list of library pages — Your Library is a tab
  // of its own now), then a compact grid of what to resume, then shelves the pills narrow. An
  // admin also gets a quiet pipeline pill, and only while a job actually runs.

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);
  const user = $derived(page.data.user);
  const canAddFromLink = $derived(canRequestMusic(user));
  const feed = createLibraryFeed(() => page.data.user);
  const admin = $derived(feed.admin);

  let scanning = $state(false);

  async function handleScan() {
    if (scanning) return;
    scanning = true;
    try {
      const res = await triggerEnrichmentScan();
      if (res.ok) {
        pipelineOverlay.setOpen(true);
      } else {
        toast.error(res.message);
      }
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Failed to start library scan');
    } finally {
      scanning = false;
    }
  }

  const emptyCopy = $derived(
    emptyLibraryState(user, 'overview', {
      onScan: () => void handleScan(),
      scanning,
      onAddFromLink: canAddFromLink ? () => addLinkDialog.open() : undefined
    })
  );

  // ── data (shared songs store, same live-refresh contract as LibraryV2) ──────
  const songCount = $derived(songsStore.songs.length);
  const isLoading = $derived(songsStore.isLoading);

  $effect(() => {
    feed.load();
    songsStore.startLive();
    return () => songsStore.stopLive();
  });

  const builtSongs = $derived(songsStore.builtSongs);
  // The library grid's own cards, so a folder-split album isn't two near-identical shelf tiles.
  // Play counts and last plays are read through `songsStore.playStatsOf`, which knows the plays
  // counted since those rows were fetched.
  const allAlbums = $derived(songsStore.albums);
  const artistGroups = $derived(songsStore.leadArtistGroups);
  const trackListSongs = $derived(songsStore.trackListSongs);

  // ── daily deterministic order that stays stable across navigation & refetches ──
  // Seeded from the account and local calendar day so the shelves stay put when you open an album
  // and come back, then rotate tomorrow. Each shelf adds its own salt so overlapping pools (e.g.
  // New to you vs Discover) don't open on the same leading albums.
  const seed = $derived(overviewDailySeed(user?.id));

  const SHELF_SIZE = 12;
  /** Tiles in the quick-resume grid: two columns of four on a phone, three columns of two on md+. */
  const QUICK_TILES = 8;
  /** Rows per column in the Favourite tracks list. */
  const FAVOURITE_ROWS = 4;
  /** Columns in the Favourite tracks list; the cap is whole columns, so none ends short. */
  const FAVOURITE_COLUMNS = 3;

  // ── the pills ───────────────────────────────────────────────────────────────
  type HomePill = 'all' | 'recents' | 'playlists' | 'discover' | 'local';
  const localCount = $derived(feed.pinned.find((p) => p.id === 'local')?.count ?? 0);
  const pills = $derived<{ id: HomePill; label: string }[]>([
    { id: 'all', label: 'All' },
    { id: 'recents', label: 'Recents' },
    { id: 'playlists', label: 'Playlists' },
    { id: 'discover', label: 'Discover' },
    ...(localCount > 0 ? [{ id: 'local' as const, label: 'Local' }] : [])
  ]);
  let pill = $state<HomePill>('all');
  // "All" is the resting state, so tapping the active pill returns to it (Spotify's behaviour).
  function choosePill(id: HomePill) {
    pill = pill === id ? 'all' : id;
  }
  const show = (...ids: HomePill[]) => pill === 'all' || ids.includes(pill);

  // ── quick resume ────────────────────────────────────────────────────────────
  const recents = $derived(sortFeed(feed.items, 'recents'));
  const quickEntries = $derived.by<LibraryEntry[]>(() => {
    const pinned: LibraryEntry[] = feed.pinned
      .filter((p) => p.count > 0)
      .map((p) => ({ type: 'pinned', pinned: p }));
    const resumable = recents
      .filter((i) => (i.kind === 'album' || i.kind === 'playlist') && i.playedAt > 0)
      .map((item): LibraryEntry => ({ type: 'item', item }));
    return [...pinned, ...resumable].slice(0, QUICK_TILES);
  });

  // ── sections ────────────────────────────────────────────────────────────────
  const recentlyPlayed = $derived(
    recents
      .filter((i) => (i.kind === 'album' || i.kind === 'playlist') && i.playedAt > 0)
      .slice(0, SHELF_SIZE)
      .map((item): LibraryEntry => ({ type: 'item', item }))
  );
  const playlistShelf = $derived(
    recents
      .filter((i) => i.kind === 'playlist' || i.kind === 'collection')
      .slice(0, SHELF_SIZE)
      .map((item): LibraryEntry => ({ type: 'item', item }))
  );
  const localAlbums = $derived(
    recents
      .filter((i) => i.kind === 'album' && i.local)
      .slice(0, SHELF_SIZE)
      .map((item): LibraryEntry => ({ type: 'item', item }))
  );
  // Plays across the library, for the Listening stats tile.
  const totalPlays = $derived(
    trackListSongs.reduce((n, s) => n + (songsStore.playStatsOf(s).playCount ?? 0), 0)
  );

  const favoriteTracks = $derived(
    sortSongsByRecentlyLiked(builtSongs.filter((s) => Boolean(s.likedAtUtc))).slice(
      0,
      FAVOURITE_ROWS * FAVOURITE_COLUMNS
    )
  );

  const recentAlbums = $derived(sortAlbumsByRecency(allAlbums).slice(0, SHELF_SIZE));

  function neverPlayed(a: AlbumSummary): boolean {
    return a.songs.every((s) => !songsStore.playStatsOf(s).playCount);
  }

  // Discover: albums you've never pressed play on — a random rummage through the
  // unlistened corners of the hoard.
  const discoverAlbums = $derived(
    seededOrder(allAlbums.filter(neverPlayed), (a) => a.key, `${seed}:discover`).slice(
      0,
      SHELF_SIZE
    )
  );

  // New to you: albums that album completion filled in and you haven't played yet. This is the
  // payoff of the feature — you liked one track, here's the rest of the record, waiting.
  const newToYouAlbums = $derived(
    seededOrder(
      allAlbums.filter(
        (a) =>
          a.songs.some((s) => s.acquisitionIntent === 'AlbumFill' && !s.likedAtUtc) &&
          neverPlayed(a)
      ),
      (a) => a.key,
      `${seed}:new-to-you`
    ).slice(0, SHELF_SIZE)
  );

  const randomArtists = $derived(
    seededOrder(artistGroups, (g) => g.key, `${seed}:artists`).slice(0, SHELF_SIZE)
  );
  const randomAlbums = $derived(
    seededOrder(allAlbums, (a) => a.key, `${seed}:shelves`).slice(0, SHELF_SIZE)
  );

  // ── the pipeline pill (admin) ───────────────────────────────────────────────
  // Admins only: a demo session has no pipeline stream, so the pill could only ever lie.
  const running = $derived(admin && pipelineOverlay.isAnyRunning);

  // ── playback ────────────────────────────────────────────────────────────────
  function fallbackArtist(s: ApiSong): string {
    return (s.albumArtist ?? s.artist ?? '').trim() || 'Unknown Artist';
  }
  const favouritesSource = {
    label: 'Favourite tracks',
    href: '/tracks?f=mh-liked',
    shuffleScope: shuffleScopes.library
  };

  /** The favourites from `target`; never pauses (the phone's tap rule, a menu's Play). */
  function playFavorite(target: ApiSong) {
    void playerStore.startQueue(
      favoriteTracks.map((s) => toPlayerSong(s, fallbackArtist(s))),
      favoriteTracks.findIndex((s) => s.id === target.id),
      { source: favouritesSource }
    );
  }
  /**
   * A phone follows the tap rule (play the favourites from here, or open the loaded song); a
   * desktop click plays, as it always has (a second click on the playing song pauses it).
   */
  function tapFavorite(song: ApiSong) {
    if (compact) {
      activateTrack(song.id, () => playFavorite(song));
      return;
    }
    const queue = favoriteTracks.map((s) => toPlayerSong(s, fallbackArtist(s)));
    const index = favoriteTracks.findIndex((s) => s.id === song.id);
    void playerStore.playSong(
      toPlayerSong(song, fallbackArtist(song)),
      queue,
      index,
      favouritesSource
    );
  }

  type RowMenu = { openAt: (point: LongPressPoint) => void };
  const menus: Record<number, RowMenu | undefined> = {};

  function artistHref(g: GroupSummary): string {
    return `/library?artist=${encodeURIComponent(g.key)}`;
  }

  const greeting = $derived.by(() => {
    const h = new Date().getHours();
    if (h < 12) return 'Good morning';
    if (h < 18) return 'Good afternoon';
    return 'Good evening';
  });
</script>

<!-- A shelf header: the title, and a tint "See all" text button (44pt tall) where the shelf has
     somewhere to go. Visible at rest — there is no hover on a phone. -->
{#snippet sectionHeader(title: string, href: string | null, id: string)}
  <div class="flex items-center justify-between gap-3 px-4 md:px-7">
    <h2 {id} class="text-title-2 min-w-0 md:text-lg md:font-semibold">{title}</h2>
    {#if href}
      <a
        {href}
        aria-label="See all {title.toLowerCase()}"
        class="text-primary text-body relative -mr-2 flex h-11 shrink-0 items-center gap-0.5 px-2 whitespace-nowrap hover:underline md:h-8 md:text-sm"
      >
        See all
        <ChevronRight class="size-4 md:hidden" aria-hidden="true" />
      </a>
    {/if}
  </div>
{/snippet}

<!-- A shelf of Your Library cards (mixed playlists and albums), paging sideways. -->
{#snippet entryShelf(entries: LibraryEntry[], tail?: Snippet)}
  <!-- Keyed by its order: the playlists arrive after the songs and re-sort the shelf, and Chrome
       re-snaps a snapping scroller to the card it was snapped to — wherever that card moved, which
       opened the shelf scrolled. A fresh scroller has no snap target to chase. -->
  {#key entries.map(entryKey).join('|')}
    <div
      use:verticalWheel
      data-scroll-x=""
      class="no-scrollbar flex snap-x snap-mandatory scroll-px-4 gap-3 overflow-x-auto overflow-y-hidden px-4 pt-1 pb-2 md:scroll-px-7 md:gap-4 md:px-7"
    >
      {#each entries as entry (entryKey(entry))}
        <div class="w-[140px] shrink-0 snap-start md:w-[168px]">
          <LibraryEntryV2 {entry} view="grid" />
        </div>
      {/each}
      {#if tail}{@render tail()}{/if}
    </div>
  {/key}
{/snippet}

{#snippet listeningTile()}
  <a
    href="/listening"
    aria-label="Listening stats, {totalPlays.toLocaleString()} plays"
    class="group focus-visible:ring-ring flex w-[140px] shrink-0 snap-start flex-col gap-2 rounded-lg p-1 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97] md:w-[168px]"
  >
    <span
      class="bg-secondary relative grid aspect-square w-full place-items-center overflow-hidden rounded-lg"
    >
      <AudioLines class="text-primary size-12" strokeWidth={1.75} aria-hidden="true" />
      <span class="text-muted-foreground absolute bottom-3 text-[12px] font-medium tabular-nums"
        >{totalPlays.toLocaleString()} plays</span
      >
    </span>
    <span class="flex min-w-0 flex-col px-0.5">
      <span class="text-subheadline truncate font-semibold md:text-[13px] md:font-medium"
        >Listening stats</span
      >
      <span class="text-muted-foreground truncate text-[12px]">Your tops, streaks and clock</span>
    </span>
  </a>
{/snippet}

{#snippet pillRow()}
  <div
    role="group"
    aria-label="Show on Home"
    data-scroll-x=""
    class="no-scrollbar flex min-w-0 flex-1 gap-2 overflow-x-auto overflow-y-hidden py-1.5"
  >
    {#each pills as p (p.id)}
      <FilterChip pressed={pill === p.id} onclick={() => choosePill(p.id)}>{p.label}</FilterChip>
    {/each}
  </div>
{/snippet}

<div class="flex min-h-0 flex-1 flex-col">
  <ScrollArea class="min-h-0 flex-1">
    {#if compact}
      <!-- Spotify's Home bar: the avatar and the pills, sticky, on the page's own black. -->
      <div
        data-mh-home-bar=""
        class="bg-background/85 sticky top-0 z-20 flex items-center gap-3 px-4 pt-1 pb-1 backdrop-blur-xl"
      >
        <AccountButton />
        {@render pillRow()}
      </div>
      <h1 class="sr-only">Home</h1>
    {:else}
      <PageToolbarV2
        title={greeting}
        meta={songsStore.loaded
          ? `${formatCount(trackListSongs.length, 'track')} · ${formatCount(allAlbums.length, 'album')} · ${formatCount(artistGroups.length, 'artist')}`
          : null}
        metaFrom="lg"
        filterRow={pillRow}
      />
    {/if}

    <div class="mx-auto flex w-full max-w-[1400px] flex-col gap-7 pt-2 pb-6 md:gap-8 md:pt-4">
      {#if running}
        <!-- Ambient, not a banner: there only while a job runs, gone the moment it stops. -->
        <a
          href="/pipeline"
          data-mh-pipeline-pill=""
          class="bg-primary/12 text-primary focus-visible:ring-ring mx-4 flex h-9 items-center gap-2 self-start rounded-full px-3.5 text-[13px] font-semibold focus-visible:ring-2 focus-visible:outline-hidden md:mx-7"
        >
          <span class="bg-primary mh-v2-pulse size-2 rounded-full" aria-hidden="true"></span>
          Pipeline running · {pipelineOverlay.processed.toLocaleString()} processed
          <ChevronRight class="size-4" aria-hidden="true" />
        </a>
      {/if}

      {#if songsStore.error && songCount === 0}
        <LoadErrorState
          variant="empty"
          title="Couldn't load your library"
          detail="MusicHoarder couldn't reach the server. Your library is safe. Try again in a moment."
          retrying={isLoading}
          onRetry={() => void songsStore.loadSongs()}
        />
      {:else if isLoading && songCount === 0}
        <div
          class="text-muted-foreground text-subheadline flex items-center justify-center py-24 md:text-sm"
        >
          Loading your library…
        </div>
      {:else if builtSongs.length === 0}
        <EmptyState
          icon={Disc3}
          iconClass="size-12 text-muted-foreground-dim"
          title={emptyCopy.title}
          hint={emptyCopy.hint}
          action={emptyCopy.action}
          secondaryActions={emptyCopy.secondaryActions}
          class="py-12 md:py-24"
        />
      {:else}
        {#if quickEntries.length > 0 && (pill === 'all' || pill === 'recents')}
          <!-- Quick resume: Spotify's compact tiles — art flush left, the name beside it. -->
          <nav aria-label="Jump back in">
            <ul class="grid grid-cols-2 gap-2 px-4 md:grid-cols-3 md:gap-3 md:px-7 xl:grid-cols-4">
              {#each quickEntries as entry (entryKey(entry))}
                <li class="min-w-0">
                  <a
                    href={entryHref(entry)}
                    data-mh-quick-tile=""
                    class="bg-secondary hover:bg-secondary-hover focus-visible:ring-ring flex h-14 min-w-0 items-center gap-2.5 overflow-hidden rounded-md pr-2 transition-[background-color,transform] duration-150 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97] md:h-16"
                  >
                    <LibraryArtV2 {entry} size={compact ? 56 : 64} class="!rounded-none" />
                    <span
                      class="line-clamp-2 min-w-0 text-[13px] leading-tight font-semibold md:text-[14px]"
                      >{entryTitle(entry)}</span
                    >
                  </a>
                </li>
              {/each}
            </ul>
          </nav>
        {/if}

        {#if pill === 'local'}
          {@const local = feed.pinned.find((p) => p.id === 'local')}
          {#if local}
            <section aria-labelledby="home-local" class="flex flex-col gap-1">
              {@render sectionHeader('Local Files', local.href, 'home-local')}
              <div class="px-0 md:px-5">
                <LibraryEntryV2 entry={{ type: 'pinned', pinned: local }} />
              </div>
            </section>
          {/if}
          {#if localAlbums.length > 0}
            <section aria-labelledby="home-local-albums">
              {@render sectionHeader('From your watched folders', null, 'home-local-albums')}
              {@render entryShelf(localAlbums)}
            </section>
          {/if}
        {/if}

        {#if show('recents') && (recentlyPlayed.length > 0 || totalPlays > 0)}
          <section aria-labelledby="home-recents">
            {@render sectionHeader('Recents', '/listening', 'home-recents')}
            {@render entryShelf(recentlyPlayed, listeningTile)}
          </section>
        {/if}

        {#if show('playlists') && playlistShelf.length > 0}
          <section aria-labelledby="home-playlists">
            {@render sectionHeader('Your playlists', '/playlists', 'home-playlists')}
            {@render entryShelf(playlistShelf)}
          </section>
        {/if}

        <!-- New to you: what album completion brought in and you haven't heard yet -->
        {#if show('discover') && newToYouAlbums.length > 0}
          <section aria-labelledby="overview-new">
            {@render sectionHeader('New to you', '/library', 'overview-new')}
            <LibraryAlbumsGridV2 albums={newToYouAlbums} hrefFor={albumHref} layout="shelf" menu />
          </section>
        {/if}

        {#if show('discover') && discoverAlbums.length > 0}
          <section aria-labelledby="overview-discover">
            {@render sectionHeader('Discover — never played', '/library', 'overview-discover')}
            <LibraryAlbumsGridV2 albums={discoverAlbums} hrefFor={albumHref} layout="shelf" menu />
          </section>
        {/if}

        {#if pill === 'all' && recentAlbums.length > 0}
          <section aria-labelledby="overview-recent">
            {@render sectionHeader('Recently added', '/library', 'overview-recent')}
            <LibraryAlbumsGridV2 albums={recentAlbums} hrefFor={albumHref} layout="shelf" menu />
          </section>
        {/if}

        {#if show('discover')}
          {#if randomArtists.length > 0}
            <section aria-labelledby="overview-artists">
              {@render sectionHeader('Artists to revisit', '/artists', 'overview-artists')}
              <ScrollArea
                orientation="horizontal"
                data-scroll-x=""
                class="[&>[data-slot=scroll-area-viewport]]:snap-x [&>[data-slot=scroll-area-viewport]]:scroll-px-4 md:[&>[data-slot=scroll-area-viewport]]:scroll-px-7"
              >
                <div class="flex gap-4 px-4 pt-2 pb-3 md:px-7">
                  {#each randomArtists as group (group.key)}
                    <a
                      href={artistHref(group)}
                      class="group focus-visible:ring-ring flex w-[120px] shrink-0 snap-start flex-col items-center gap-2 rounded-lg focus-visible:ring-2 focus-visible:outline-hidden md:w-[136px]"
                      aria-label={`Browse ${group.label}`}
                    >
                      <Cover
                        artist={group.coverArtist}
                        title={group.coverTitle}
                        coverUrl={group.coverUrl}
                        size={136}
                        caption={false}
                        interactive
                        class="aspect-square !h-auto !w-full !rounded-full shadow-[0_2px_10px_rgba(0,0,0,0.15)]"
                      />
                      <div class="w-full min-w-0 text-center">
                        <p
                          class="text-subheadline truncate font-semibold md:text-[12.5px] md:font-medium"
                        >
                          {group.label}
                        </p>
                        <p class="text-footnote text-muted-foreground truncate md:text-[11px]">
                          {group.albumCount} album{group.albumCount === 1 ? '' : 's'}
                        </p>
                      </div>
                    </a>
                  {/each}
                </div>
              </ScrollArea>
            </section>
          {/if}

          {#if randomAlbums.length > 0}
            <section aria-labelledby="overview-shelves">
              {@render sectionHeader('From the shelves', '/library', 'overview-shelves')}
              <LibraryAlbumsGridV2 albums={randomAlbums} hrefFor={albumHref} layout="shelf" menu />
            </section>
          {/if}
        {/if}

        {#if show('recents')}
          {#if favoriteTracks.length > 0}
            {@const paged = favoriteTracks.length > FAVOURITE_ROWS}
            <section aria-labelledby="overview-favourites">
              {@render sectionHeader(
                'Favourite tracks',
                '/tracks?f=mh-liked',
                'overview-favourites'
              )}
              <div
                use:verticalWheel
                data-scroll-x={paged ? '' : undefined}
                style:grid-template-rows="repeat({Math.min(FAVOURITE_ROWS, favoriteTracks.length)},
                auto)"
                class={cn(
                  'grid grid-flow-col gap-x-4 px-4 pt-1 md:px-7',
                  paged
                    ? 'no-scrollbar snap-x snap-mandatory scroll-px-4 auto-cols-[calc(100%-3rem)] overflow-x-auto overflow-y-hidden md:scroll-px-7 md:auto-cols-[minmax(18rem,1fr)]'
                    : 'auto-cols-[100%] md:auto-cols-[minmax(18rem,36rem)]'
                )}
              >
                {#each favoriteTracks as song, i (song.id)}
                  {@const isLoaded = playerStore.currentSong?.id === song.id}
                  <div
                    use:longpress={{ onlongpress: (p) => menus[song.id]?.openAt(p) }}
                    oncontextmenu={(e) => {
                      e.preventDefault();
                      menus[song.id]?.openAt({ x: e.clientX, y: e.clientY });
                    }}
                    role="group"
                    aria-label={titleOf(song)}
                    class={cn(
                      'group has-[[data-row-main]:active]:bg-accent md:hover:bg-accent relative flex min-h-14 snap-start items-center transition-colors duration-100 md:rounded-lg',
                      i % FAVOURITE_ROWS !== FAVOURITE_ROWS - 1 &&
                        i < favoriteTracks.length - 1 &&
                        "after:bg-separator after:absolute after:right-0 after:bottom-0 after:left-[60px] after:h-(--hairline) after:content-['']"
                    )}
                  >
                    <button
                      type="button"
                      data-row-main=""
                      onclick={() => tapFavorite(song)}
                      aria-current={isLoaded ? 'true' : undefined}
                      class="focus-visible:ring-ring flex min-h-14 min-w-0 flex-1 items-center gap-3 text-left focus-visible:ring-2 focus-visible:outline-hidden md:pl-1"
                    >
                      <Cover
                        artist={fallbackArtist(song)}
                        title={song.album ?? song.title ?? song.fileName}
                        coverUrl={rowCoverUrlForSong(song)}
                        fallbackUrl={rowCoverFallbackForSong(song)}
                        size={48}
                        corner={6}
                        caption={false}
                        dprCap={3}
                        class="shrink-0"
                      />
                      <!-- The Tracks row's text column, minus the heart: every row here is a
                         favourite, so a heart on each said nothing. -->
                      <TrackRowText
                        {song}
                        loaded={isLoaded}
                        heart={false}
                        opensPlayer={isLoaded && isMobile.current}
                        secondary={fallbackArtist(song)}
                      />
                    </button>
                    <TrackRowMenu
                      bind:this={() => menus[song.id], (m) => (menus[song.id] = m)}
                      {song}
                      onplay={() => playFavorite(song)}
                      class="md:opacity-0 md:group-hover:opacity-100 md:focus-visible:opacity-100 md:aria-expanded:opacity-100 pointer-coarse:opacity-100"
                    />
                  </div>
                {/each}
              </div>
            </section>
          {/if}
        {/if}
      {/if}
    </div>
  </ScrollArea>
</div>
