<script lang="ts">
  import {
    AudioLines,
    ChevronRight,
    Disc3,
    Heart,
    ListMusic,
    ListVideo,
    Mic2,
    Music2
  } from '@lucide/svelte';
  import { page } from '$app/state';
  import { toast } from 'svelte-sonner';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import LibraryAlbumsGridV2 from '#lib/components/v2/LibraryAlbumsGridV2.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import TrackRowMenu from '#lib/components/v2/TrackRowMenu.svelte';
  import { activateTrack } from '#lib/components/v2/activate-track.ts';
  import TrackRowText from '#lib/components/v2/TrackRowText.svelte';
  import { longpress, type LongPressPoint } from '#lib/actions/long-press.ts';
  import { verticalWheel } from '#lib/actions/vertical-wheel.ts';
  import {
    isSpotifyLiked,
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
  import { canRequestMusic, isAdmin } from '#lib/auth/capabilities.ts';
  import { formatCount } from '#lib/formatters.ts';
  import { emptyLibraryState } from '#lib/library/empty-library-actions.ts';
  import { albumHref, lastPlayedAlbums } from '#lib/library/last-played.ts';
  import { overviewDailySeed } from '#lib/library/overview-seed.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { usesGroupTabs } from '#lib/nav.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { pipelineOverlay } from '#lib/stores/pipeline-overlay.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { titleOf } from '#lib/track-list-view.svelte.ts';
  import { cn } from '#lib/utils.ts';

  // The Listen tab's root on a phone, and a member's Overview tab — Apple Music's Library page:
  // the greeting as the large title, a short list into Albums / Artists / Tracks / Favourites,
  // then the shelves.

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);
  const user = $derived(page.data.user);
  const admin = $derived(isAdmin(user));
  const canAddFromLink = $derived(canRequestMusic(user));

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
    songsStore.revalidate();
    songsStore.startLive();
    return () => songsStore.stopLive();
  });

  const builtSongs = $derived(songsStore.builtSongs);
  // The library grid's own cards, so a folder-split album isn't two near-identical shelf tiles.
  // Their `songs` are the store's rows, which is what lets the shelves below read per-track likes
  // and still see an optimistic heart tap. Play counts and last plays are read through
  // `songsStore.playStatsOf`, which knows the plays counted since those rows were fetched.
  const allAlbums = $derived(songsStore.albums);
  const artistGroups = $derived(songsStore.leadArtistGroups);
  // The Tracks list's own base, so the Library rows count exactly what they open.
  const trackListSongs = $derived(songsStore.trackListSongs);

  // ── daily deterministic order that stays stable across navigation & refetches ──
  // Seeded from the account and local calendar day so the shelves stay put when you open an album
  // and come back (and match across tabs/devices for the day), then rotate tomorrow. Each shelf
  // adds its own salt so overlapping pools (e.g. New to you vs Discover) don't open on the same
  // leading albums.
  const seed = $derived(overviewDailySeed(user?.id));

  const SHELF_SIZE = 12;
  /** Rows per column in the Favourite tracks list. */
  const FAVOURITE_ROWS = 4;
  /** Columns in the Favourite tracks list; the cap is whole columns, so none ends short. */
  const FAVOURITE_COLUMNS = 3;

  // ── sections ────────────────────────────────────────────────────────────────
  /** Every favourite, most recently liked first: what a tap on the shelf plays (or shuffles). */
  const allFavorites = $derived(
    sortSongsByRecentlyLiked(builtSongs.filter((s) => Boolean(s.likedAtUtc)))
  );
  const favoriteTracks = $derived(allFavorites.slice(0, FAVOURITE_ROWS * FAVOURITE_COLUMNS));

  const recentAlbums = $derived(sortAlbumsByRecency(allAlbums).slice(0, SHELF_SIZE));

  function neverPlayed(a: AlbumSummary): boolean {
    return a.songs.every((s) => !songsStore.playStatsOf(s).playCount);
  }
  // Through the store's play stats, so a play counted since the last fetch moves its album up.
  const lastPlayedShelf = $derived(
    lastPlayedAlbums(allAlbums, (s) => songsStore.playStatsOf(s).lastPlayedAtUtc, SHELF_SIZE)
  );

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

  // ── Library rows ────────────────────────────────────────────────────────────
  // The Listen pages the tab bar does not carry. An admin's and the demo's tab bar has one tab per
  // group, so every page is a row here; a member's tab bar already IS Overview / Albums / Artists /
  // Tracks (and Chats), so only Playlists and Listening are. Phones only — the desktop sidebar lists them all.
  const groupTabs = $derived(usesGroupTabs(user));
  // The Playlists row's count; the list is small, and opening Playlists next reuses it.
  $effect(() => {
    if (compact) playlistsStore.revalidate();
  });
  const playlistsRow = $derived({
    href: '/playlists',
    label: 'Playlists',
    icon: ListVideo,
    count: playlistsStore.playlists.length as number | undefined
  });
  const listeningRow = {
    href: '/listening',
    label: 'Listening',
    icon: AudioLines,
    count: undefined as number | undefined
  };
  const allLibraryRows = $derived([
    { href: '/library', label: 'Albums', icon: Disc3, count: allAlbums.length },
    { href: '/artists', label: 'Artists', icon: Mic2, count: artistGroups.length },
    { href: '/tracks', label: 'My tracks', icon: ListMusic, count: trackListSongs.length },
    {
      href: '/tracks?f=mh-liked',
      label: 'Favourites',
      icon: Heart,
      count: songsStore.libraryCounts?.favourites ?? 0
    },
    ...(admin
      ? [
          {
            href: '/tracks?f=spotify-liked',
            label: 'Spotify liked',
            icon: Music2,
            count: trackListSongs.filter(isSpotifyLiked).length
          }
        ]
      : []),
    // After My tracks' own slices (Favourites, Spotify liked), which read as part of it.
    playlistsRow,
    listeningRow
  ]);
  const libraryRows = $derived(groupTabs ? allLibraryRows : [playlistsRow, listeningRow]);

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
      allFavorites.map((s) => toPlayerSong(s, fallbackArtist(s))),
      allFavorites.findIndex((s) => s.id === target.id),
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
    const queue = allFavorites.map((s) => toPlayerSong(s, fallbackArtist(s)));
    const index = allFavorites.findIndex((s) => s.id === song.id);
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

<div class="flex min-h-0 flex-1 flex-col">
  <!-- The nav bar is the viewport's first child so the greeting scrolls away and the bar collapses.
       The viewport already reserves the tab-bar / mini-player clearance (app.css), so there is no
       bottom padding here. -->
  <ScrollArea class="min-h-0 flex-1">
    <!-- The tracks figure is the Tracks list's own count, so it agrees with the Tracks row below.
         metaFrom lg: at md the meta starved the greeting down to "Good ev…". -->
    <PageToolbarV2
      title={greeting}
      meta={songsStore.loaded
        ? `${formatCount(trackListSongs.length, 'track')} · ${formatCount(allAlbums.length, 'album')} · ${formatCount(artistGroups.length, 'artist')}`
        : null}
      metaFrom="lg"
    />

    <div class="mx-auto flex w-full max-w-[1400px] flex-col gap-7 pt-2 pb-6 md:gap-8 md:pt-4">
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
      {:else}
        {#if compact && libraryRows.length > 0}
          <!-- Library: a plain list with inset separators (Apple Music's Library rows). Kept visible
               even when the library is empty so mobile users never lose access to Playlists or Listening. -->
          <nav aria-label="Library">
            <ul data-mh-tray-list="">
              {#each libraryRows as row, i (row.href)}
                <li>
                  <a
                    href={row.href}
                    class={cn(
                      'focus-visible:ring-ring active:bg-accent relative flex min-h-11 items-center gap-4 px-4 transition-colors duration-100 focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset',
                      i < libraryRows.length - 1 &&
                        "after:bg-separator after:absolute after:right-0 after:bottom-0 after:left-[54px] after:h-(--hairline) after:content-['']"
                    )}
                  >
                    <row.icon class="text-primary size-[22px] shrink-0" aria-hidden="true" />
                    <span class="text-body min-w-0 flex-1 truncate">{row.label}</span>
                    {#if row.count !== undefined}
                      <span class="text-body text-muted-foreground tabular-nums"
                        >{row.count.toLocaleString()}</span
                      >
                    {/if}
                    <ChevronRight
                      class="text-muted-foreground-dim -mr-1 size-4 shrink-0"
                      strokeWidth={2.5}
                      aria-hidden="true"
                    />
                  </a>
                </li>
              {/each}
            </ul>
          </nav>
        {/if}

        {#if builtSongs.length === 0}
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
          <!-- Favourite tracks: ONE list, laid out as Apple Music's "Top songs" — columns of four rows
             that page sideways on a phone (all twelve stay one swipe away without pushing the shelves
             off the screen) and sit side by side on a desktop. Sized from the data: four or fewer
             favourites are one full-width column of exactly that many rows, with nothing to page
             to and no blank rows reserved under it. -->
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

          {#if recentAlbums.length > 0}
            <section aria-labelledby="overview-recent">
              {@render sectionHeader('Recently added', '/library', 'overview-recent')}
              <LibraryAlbumsGridV2 albums={recentAlbums} hrefFor={albumHref} layout="shelf" menu />
            </section>
          {/if}

          {#if lastPlayedShelf.length > 0}
            <section aria-labelledby="overview-played">
              {@render sectionHeader('Last played', '/library', 'overview-played')}
              <LibraryAlbumsGridV2
                albums={lastPlayedShelf}
                hrefFor={albumHref}
                layout="shelf"
                menu
              />
            </section>
          {/if}

          <!-- New to you: what album completion brought in and you haven't heard yet -->
          {#if newToYouAlbums.length > 0}
            <section aria-labelledby="overview-new">
              {@render sectionHeader('New to you', '/library', 'overview-new')}
              <LibraryAlbumsGridV2
                albums={newToYouAlbums}
                hrefFor={albumHref}
                layout="shelf"
                menu
              />
            </section>
          {/if}

          {#if discoverAlbums.length > 0}
            <section aria-labelledby="overview-discover">
              {@render sectionHeader('Discover — never played', '/library', 'overview-discover')}
              <LibraryAlbumsGridV2
                albums={discoverAlbums}
                hrefFor={albumHref}
                layout="shelf"
                menu
              />
            </section>
          {/if}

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
      {/if}
    </div>
  </ScrollArea>
</div>
