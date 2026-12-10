<script lang="ts">
  import { AudioLines, ChevronRight, Disc3, FolderOpen, Heart, ListVideo } from '@lucide/svelte';
  import { page } from '$app/state';
  import { toast } from 'svelte-sonner';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import LibraryAlbumsGridV2 from '#lib/components/v2/LibraryAlbumsGridV2.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import PlaylistCover from '#lib/components/v2/PlaylistCover.svelte';
  import TrackRowMenu from '#lib/components/v2/TrackRowMenu.svelte';
  import { activateTrack } from '#lib/components/v2/activate-track.ts';
  import TrackRowText from '#lib/components/v2/TrackRowText.svelte';
  import { longpress, type LongPressPoint } from '#lib/actions/long-press.ts';
  import { verticalWheel } from '#lib/actions/vertical-wheel.ts';
  import {
    isLocalFile,
    rowCoverFallbackForSong,
    rowCoverUrlForSong,
    seededOrder,
    sortAlbumsByRecency,
    sortSongsByRecentlyLiked,
    toPlayerSong,
    triggerEnrichmentScan,
    type AlbumSummary,
    type ApiSong,
    type GroupSummary,
    type LibraryPlaylist
  } from '#lib/api-client.ts';
  import { canRequestMusic, isAdmin } from '#lib/auth/capabilities.ts';
  import { formatCount } from '#lib/formatters.ts';
  import { compareLibraryItems } from '#lib/library-feed.ts';
  import { emptyLibraryState } from '#lib/library/empty-library-actions.ts';
  import { albumHref } from '#lib/library/last-played.ts';
  import { overviewDailySeed } from '#lib/library/overview-seed.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { playlistSubtitle } from '#lib/playlists.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { pipelineOverlay } from '#lib/stores/pipeline-overlay.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { libraryFeedStore } from '#lib/stores/library-feed.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { titleOf } from '#lib/track-list-view.svelte.ts';
  import { cn } from '#lib/utils.ts';

  // Home (`/overview`): Spotify-style quick-resume grid and filterable shelves styled with
  // MusicHoarder's OLED dark / iOS 26 visual tokens.

  type HomeFilter = 'all' | 'recents' | 'playlists' | 'discover' | 'local';

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);
  const user = $derived(page.data.user);
  const admin = $derived(isAdmin(user));
  const canAddFromLink = $derived(canRequestMusic(user));

  let activeFilter = $state<HomeFilter>('all');
  let scanning = $state(false);

  const homeFilters = $derived<readonly { id: HomeFilter; label: string }[]>([
    { id: 'all', label: 'All' },
    { id: 'recents', label: 'Recents' },
    { id: 'playlists', label: 'Playlists' },
    { id: 'discover', label: 'Discover' },
    ...(admin ? [{ id: 'local' as const, label: 'Local' }] : [])
  ]);

  const effectiveFilter = $derived<HomeFilter>(
    activeFilter === 'local' && !admin ? 'all' : activeFilter
  );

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

  // ── data (shared songs & playlists stores) ──────────────────────────────────
  const songCount = $derived(songsStore.songs.length);
  const isLoading = $derived(songsStore.isLoading);
  const isInitialLoading = $derived(!songsStore.error && isLoading && songCount === 0);

  $effect(() => {
    if (isInitialLoading) {
      liveAnnouncer.announce('Loading your library…', {
        politeness: 'polite',
        channel: 'library-overview-loading'
      });
    }
  });

  $effect(() => {
    songsStore.revalidate();
    playlistsStore.revalidate();
    songsStore.startLive();
    return () => songsStore.stopLive();
  });

  const builtSongs = $derived(songsStore.builtSongs);
  const allAlbums = $derived(songsStore.albums);
  const artistGroups = $derived(songsStore.leadArtistGroups);
  const trackListSongs = $derived(songsStore.trackListSongs);
  const playlists = $derived(playlistsStore.playlists);

  // Ambient live pipeline pill: admin only, visible ONLY while a pipeline job is running.
  const pipelineRunning = $derived(admin && pipelineOverlay.isAnyRunning);

  const libraryFeed = $derived(libraryFeedStore.feedFor(admin));

  // ── daily deterministic order that stays stable across navigation & refetches ──
  const seed = $derived(overviewDailySeed(user?.id));

  const SHELF_SIZE = 12;
  const FAVOURITE_ROWS = 4;
  const FAVOURITE_COLUMNS = 3;

  // ── quick-resume grid (6 tiles: 2×3 mobile, 3×2 desktop) ────────────────────
  type QuickResumeTile =
    | { kind: 'liked'; id: string; title: string; href: string }
    | { kind: 'local'; id: string; title: string; href: string; needsReview: number }
    | { kind: 'playlist'; id: string; title: string; href: string; playlist: LibraryPlaylist }
    | { kind: 'album'; id: string; title: string; href: string; album: AlbumSummary };

  const recentPlayables = $derived.by(() =>
    libraryFeed.items
      .filter(
        (item): item is Extract<typeof item, { kind: 'album' | 'playlist' }> =>
          item.kind === 'album' || item.kind === 'playlist'
      )
      .sort((a, b) => compareLibraryItems(a, b, 'recents'))
  );

  const quickResumeTiles = $derived.by(() => {
    const tiles: QuickResumeTile[] = [
      { kind: 'liked', id: 'qr:liked', title: 'Liked Songs', href: '/tracks?f=mh-liked' }
    ];
    if (admin && libraryFeed.localTrackCount > 0) {
      tiles.push({
        kind: 'local',
        id: 'qr:local',
        title: 'Local Files',
        href: '/tracks?f=local',
        needsReview: libraryFeed.localNeedsReviewCount
      });
    }
    const maxTiles = 6;
    for (const item of recentPlayables) {
      if (tiles.length >= maxTiles) break;
      if (item.kind === 'playlist') {
        tiles.push({
          kind: 'playlist',
          id: `qr:${item.id}`,
          title: item.title,
          href: item.href,
          playlist: item.playlist
        });
      } else {
        tiles.push({
          kind: 'album',
          id: `qr:${item.id}`,
          title: item.title,
          href: item.href,
          album: item.album
        });
      }
    }
    return tiles;
  });

  // ── shelves ─────────────────────────────────────────────────────────────────
  // Wait for playlists on the initial load so prepending recently-played playlists doesn't
  // scroll-anchor the horizontal Recents shelf past its first items.
  const recentsReady = $derived(!playlistsStore.isLoading || playlistsStore.hasLoaded);
  const recentsShelf = $derived(
    recentsReady
      ? recentPlayables.filter((item) => item.lastPlayedAtMs > 0).slice(0, SHELF_SIZE)
      : []
  );

  const localAlbums = $derived(
    admin
      ? sortAlbumsByRecency(allAlbums.filter((a) => a.songs.some(isLocalFile))).slice(0, SHELF_SIZE)
      : []
  );

  const favoriteTracks = $derived(
    sortSongsByRecentlyLiked(
      builtSongs.filter((s) => Boolean(songsStore.likedAtOf(s))),
      (s) => songsStore.likedAtOf(s)
    ).slice(0, FAVOURITE_ROWS * FAVOURITE_COLUMNS)
  );

  const recentAlbums = $derived(sortAlbumsByRecency(allAlbums).slice(0, SHELF_SIZE));

  function neverPlayed(a: AlbumSummary): boolean {
    return a.songs.every((s) => !songsStore.playStatsOf(s).playCount);
  }

  const discoverAlbums = $derived(
    seededOrder(allAlbums.filter(neverPlayed), (a) => a.key, `${seed}:discover`).slice(
      0,
      SHELF_SIZE
    )
  );

  const newToYouAlbums = $derived(
    seededOrder(
      allAlbums.filter(
        (a) =>
          a.songs.some((s) => s.acquisitionIntent === 'AlbumFill' && !songsStore.likedAtOf(s)) &&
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

  // Filter visibility helpers
  // Playlists and scanned files awaiting review exist without any built song, so the empty state is
  // only for a library with none of the three; each shelf below hides itself when it has nothing.
  const libraryIsEmpty = $derived(
    builtSongs.length === 0 && playlists.length === 0 && !(admin && libraryFeed.localTrackCount > 0)
  );
  const showQuickResume = $derived(
    effectiveFilter === 'all' && builtSongs.length > 0 && quickResumeTiles.length > 0
  );
  const showRecents = $derived(effectiveFilter === 'all' || effectiveFilter === 'recents');
  const showPlaylists = $derived(effectiveFilter === 'all' || effectiveFilter === 'playlists');
  const showDiscover = $derived(effectiveFilter === 'all' || effectiveFilter === 'discover');
  // Under All, the Local summary stands in for the shelves while nothing is built yet, so an admin
  // whose only files are awaiting review still sees them and the way to review them.
  const showLocal = $derived(
    admin &&
      (effectiveFilter === 'local' ||
        (effectiveFilter === 'all' && builtSongs.length === 0 && libraryFeed.localTrackCount > 0))
  );

  // ── playback ────────────────────────────────────────────────────────────────
  function fallbackArtist(s: ApiSong): string {
    return (s.albumArtist ?? s.artist ?? '').trim() || 'Unknown Artist';
  }
  const favouritesSource = {
    label: 'Favourite tracks',
    href: '/tracks?f=mh-liked',
    shuffleScope: shuffleScopes.library
  };

  function playFavorite(target: ApiSong) {
    void playerStore.startQueue(
      favoriteTracks.map((s) => toPlayerSong(s, fallbackArtist(s))),
      favoriteTracks.findIndex((s) => s.id === target.id),
      { source: favouritesSource }
    );
  }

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

{#snippet homeFilterPills()}
  {#each homeFilters as pill (pill.id)}
    {@const active = effectiveFilter === pill.id}
    <button
      type="button"
      aria-pressed={active}
      onclick={() => (activeFilter = pill.id)}
      class={cn(
        'text-nav-sm focus-visible:ring-ring relative flex h-8 shrink-0 items-center rounded-full px-3.5 font-medium whitespace-nowrap transition-colors duration-150 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97]',
        'after:absolute after:inset-x-0 after:-inset-y-1.5',
        active
          ? 'bg-primary text-primary-foreground font-semibold'
          : 'bg-secondary text-foreground hover:bg-secondary-hover'
      )}
    >
      {pill.label}
    </button>
  {/each}
{/snippet}

<div class="flex min-h-0 flex-1 flex-col">
  <ScrollArea class="min-h-0 flex-1">
    <PageToolbarV2
      title={greeting}
      meta={songsStore.loaded
        ? `${formatCount(trackListSongs.length, 'track')} · ${formatCount(allAlbums.length, 'album')} · ${formatCount(artistGroups.length, 'artist')}`
        : null}
      metaFrom="lg"
      filters={homeFilterPills}
    />

    <div class="mx-auto flex w-full max-w-[1400px] flex-col gap-7 pt-2 pb-6 md:gap-8 md:pt-4">
      {#if pipelineRunning}
        <div class="px-4 md:px-7">
          <a
            href="/pipeline"
            data-mh-live-pipeline-pill=""
            class="border-border bg-card hover:bg-accent focus-visible:ring-ring inline-flex max-w-full items-center gap-2.5 rounded-full border px-3.5 py-2 text-xs font-medium transition-colors focus-visible:ring-2 focus-visible:outline-hidden md:text-[13px]"
          >
            <span class="bg-primary mh-v2-pulse size-2 shrink-0 rounded-full" aria-hidden="true"
            ></span>
            <span class="truncate">Pipeline running</span>
            <ChevronRight class="text-muted-foreground size-3.5 shrink-0" aria-hidden="true" />
          </a>
        </div>
      {/if}

      {#if songsStore.error && songCount === 0}
        <LoadErrorState
          variant="empty"
          title="Couldn't load your library"
          detail="MusicHoarder couldn't reach the server. Your library is safe. Try again in a moment."
          retrying={isLoading}
          announceChannel="library-overview-error"
          onRetry={() => void songsStore.loadSongs()}
        />
      {:else if isLoading && songCount === 0}
        <div
          role="status"
          class="text-muted-foreground text-subheadline flex items-center justify-center py-24 md:text-sm"
        >
          Loading your library…
        </div>
      {:else if libraryIsEmpty}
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
        <!-- Compact Quick-Resume Grid (2 columns mobile, 3 columns desktop) -->
        {#if showQuickResume}
          <section aria-label="Quick resume" class="px-4 md:px-7">
            <div class="grid grid-cols-2 gap-2.5 md:grid-cols-3 md:gap-3">
              {#each quickResumeTiles as tile (tile.id)}
                <a
                  href={tile.href}
                  class="bg-card hover:bg-accent active:bg-accent focus-visible:ring-ring flex h-14 items-center gap-3 overflow-hidden rounded-lg pr-3 transition-colors focus-visible:ring-2 focus-visible:outline-hidden md:h-16"
                >
                  {#if tile.kind === 'liked'}
                    <div
                      aria-hidden="true"
                      class="grid size-14 shrink-0 place-items-center bg-gradient-to-br from-emerald-400 via-[#2fbd55] to-emerald-900 text-white md:size-16"
                    >
                      <Heart class="size-6" fill="currentColor" />
                    </div>
                  {:else if tile.kind === 'local'}
                    <div
                      aria-hidden="true"
                      class="relative grid size-14 shrink-0 place-items-center bg-gradient-to-br from-zinc-700 via-zinc-800 to-zinc-950 text-[#2fbd55] md:size-16"
                    >
                      <FolderOpen class="size-6" />
                      {#if tile.needsReview > 0}
                        <span
                          class="bg-warning absolute top-1.5 right-1.5 size-2 rounded-full"
                          aria-hidden="true"
                        ></span>
                      {/if}
                    </div>
                  {:else if tile.kind === 'playlist'}
                    <PlaylistCover
                      playlist={tile.playlist}
                      size={compact ? 56 : 64}
                      corner={0}
                      dprCap={3}
                      class="shrink-0"
                    />
                  {:else}
                    <Cover
                      artist={tile.album.artist}
                      title={tile.album.title}
                      coverUrl={tile.album.coverUrl}
                      size={compact ? 56 : 64}
                      corner={0}
                      caption={false}
                      dprCap={3}
                      class="shrink-0"
                    />
                  {/if}
                  <span class="text-footnote line-clamp-2 min-w-0 flex-1 font-semibold md:text-sm">
                    {tile.title}
                  </span>
                </a>
              {/each}
            </div>
          </section>
        {/if}

        <!-- Local filter view (admin only) -->
        {#if showLocal}
          <section aria-labelledby="overview-local-summary" class="px-4 md:px-7">
            <h2 id="overview-local-summary" class="text-title-2 mb-3 md:text-lg md:font-semibold">
              Local Files
            </h2>
            <div class="flex flex-col gap-3 sm:flex-row">
              <a
                href="/tracks?f=local"
                class="bg-card hover:bg-accent focus-visible:ring-ring flex flex-1 items-center gap-3.5 rounded-xl p-3.5 transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
              >
                <div
                  aria-hidden="true"
                  class="border-border grid size-12 shrink-0 place-items-center rounded-lg border bg-gradient-to-br from-zinc-700 via-zinc-800 to-zinc-950 text-[#2fbd55]"
                >
                  <FolderOpen class="size-6" />
                </div>
                <div class="min-w-0 flex-1">
                  <p class="text-body truncate font-semibold md:text-[15px]">
                    Watched folder files
                  </p>
                  <p class="text-footnote text-muted-foreground truncate md:text-[13px]">
                    {formatCount(libraryFeed.localTrackCount, 'scanned file')}
                  </p>
                </div>
                <ChevronRight
                  class="text-muted-foreground-dim size-4 shrink-0"
                  aria-hidden="true"
                />
              </a>

              {#if libraryFeed.localNeedsReviewCount > 0}
                <a
                  href="/inbox?tab=review"
                  class="bg-card hover:bg-accent focus-visible:ring-ring flex items-center gap-3 rounded-xl px-4 py-3.5 transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
                >
                  <span class="bg-warning size-2.5 shrink-0 rounded-full" aria-hidden="true"></span>
                  <div class="min-w-0 flex-1">
                    <p class="text-subheadline font-semibold md:text-sm">
                      {libraryFeed.localNeedsReviewCount.toLocaleString()}
                      {libraryFeed.localNeedsReviewCount === 1 ? ' file' : ' files'} need tag review
                    </p>
                    <p class="text-warning-text text-footnote font-medium md:text-xs">
                      Open Review Inbox
                    </p>
                  </div>
                  <ChevronRight class="text-warning-text size-4 shrink-0" aria-hidden="true" />
                </a>
              {/if}
            </div>
          </section>

          {#if localAlbums.length > 0}
            <section aria-labelledby="overview-local-albums">
              {@render sectionHeader(
                'Albums with local files',
                '/library?filter=local',
                'overview-local-albums'
              )}
              <LibraryAlbumsGridV2 albums={localAlbums} hrefFor={albumHref} layout="shelf" menu />
            </section>
          {/if}
        {/if}

        <!-- Recents: mixed recently played Albums & Playlists + compact Listening stats tile -->
        {#if showRecents && recentsReady && (recentsShelf.length > 0 || builtSongs.length > 0)}
          <section aria-labelledby="overview-recents">
            {@render sectionHeader('Recents', '/library', 'overview-recents')}
            <ScrollArea
              orientation="horizontal"
              data-scroll-x=""
              viewportClass="[overflow-anchor:none]"
              class="[&>[data-slot=scroll-area-viewport]]:snap-x [&>[data-slot=scroll-area-viewport]]:scroll-px-4 md:[&>[data-slot=scroll-area-viewport]]:scroll-px-7"
            >
              <div class="flex gap-3.5 px-4 pt-2 pb-3 md:gap-4 md:px-7">
                {#each recentsShelf as item (item.id)}
                  <a
                    href={item.href}
                    class="group focus-visible:ring-ring flex w-[138px] shrink-0 snap-start flex-col gap-2 rounded-lg p-0.5 transition-transform hover:-translate-y-0.5 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97] md:w-[164px]"
                  >
                    {#if item.kind === 'playlist'}
                      <PlaylistCover
                        playlist={item.playlist}
                        size={164}
                        corner={8}
                        class="aspect-square !h-auto !w-full shadow-[0_2px_10px_rgba(0,0,0,0.12)] dark:shadow-[0_4px_14px_rgba(0,0,0,0.5)]"
                      />
                    {:else}
                      <Cover
                        artist={item.album.artist}
                        title={item.album.title}
                        coverUrl={item.album.coverUrl}
                        size={164}
                        corner={8}
                        caption={false}
                        class="aspect-square !h-auto !w-full shadow-[0_2px_10px_rgba(0,0,0,0.12)] dark:shadow-[0_4px_14px_rgba(0,0,0,0.5)]"
                      />
                    {/if}
                    <div class="min-w-0 px-0.5">
                      <p class="text-subheadline truncate font-semibold md:text-[13px]">
                        {item.title}
                      </p>
                      <p class="text-footnote text-muted-foreground truncate md:text-[12px]">
                        {item.subtitle}
                      </p>
                    </div>
                  </a>
                {/each}

                <!-- Compact Listening stats tile linking to /listening -->
                <a
                  href="/listening"
                  class="group focus-visible:ring-ring flex w-[138px] shrink-0 snap-start flex-col gap-2 rounded-lg p-0.5 transition-transform hover:-translate-y-0.5 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97] md:w-[164px]"
                >
                  <div
                    aria-hidden="true"
                    class="border-border grid aspect-square w-full place-items-center rounded-[8px] border bg-gradient-to-br from-emerald-950 via-zinc-900 to-black text-[#2fbd55] shadow-[0_2px_10px_rgba(0,0,0,0.12)] dark:shadow-[0_4px_14px_rgba(0,0,0,0.5)]"
                  >
                    <AudioLines class="size-11" />
                  </div>
                  <div class="min-w-0 px-0.5">
                    <p class="text-subheadline truncate font-semibold md:text-[13px]">
                      Listening stats
                    </p>
                    <p class="text-footnote text-muted-foreground truncate md:text-[12px]">
                      Top tracks &amp; history
                    </p>
                  </div>
                </a>
              </div>
            </ScrollArea>
          </section>
        {/if}

        <!-- Your playlists -->
        {#if showPlaylists && playlists.length > 0}
          <section aria-labelledby="overview-playlists">
            {@render sectionHeader('Your playlists', '/playlists', 'overview-playlists')}
            <ScrollArea
              orientation="horizontal"
              data-scroll-x=""
              class="[&>[data-slot=scroll-area-viewport]]:snap-x [&>[data-slot=scroll-area-viewport]]:scroll-px-4 md:[&>[data-slot=scroll-area-viewport]]:scroll-px-7"
            >
              <div class="flex gap-3.5 px-4 pt-2 pb-3 md:gap-4 md:px-7">
                {#each playlists.slice(0, SHELF_SIZE) as playlist (playlist.id)}
                  <a
                    href="/playlists/{playlist.id}"
                    class="group focus-visible:ring-ring flex w-[138px] shrink-0 snap-start flex-col gap-2 rounded-lg p-0.5 transition-transform hover:-translate-y-0.5 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97] md:w-[164px]"
                  >
                    <PlaylistCover
                      {playlist}
                      size={164}
                      corner={8}
                      class="aspect-square !h-auto !w-full shadow-[0_2px_10px_rgba(0,0,0,0.12)] dark:shadow-[0_4px_14px_rgba(0,0,0,0.5)]"
                    />
                    <div class="min-w-0 px-0.5">
                      <p class="text-subheadline truncate font-semibold md:text-[13px]">
                        {playlist.name}
                      </p>
                      <p class="text-footnote text-muted-foreground truncate md:text-[12px]">
                        {playlistSubtitle(playlist)}
                      </p>
                    </div>
                  </a>
                {/each}
              </div>
            </ScrollArea>
          </section>
        {:else if effectiveFilter === 'playlists' && playlistsStore.hasLoaded}
          <EmptyState
            icon={ListVideo}
            title="No playlists yet"
            hint="Create a playlist from Your Library or sync one from Spotify, Deezer, or YouTube."
            action={{ label: 'Open Playlists', href: '/playlists' }}
            class="py-10"
          />
        {/if}

        <!-- New to you (album-completion shelf) -->
        {#if showDiscover && newToYouAlbums.length > 0}
          <section aria-labelledby="overview-new">
            {@render sectionHeader('New to you', '/library?filter=albums', 'overview-new')}
            <LibraryAlbumsGridV2 albums={newToYouAlbums} hrefFor={albumHref} layout="shelf" menu />
          </section>
        {/if}

        <!-- Discover — never played -->
        {#if showDiscover && discoverAlbums.length > 0}
          <section aria-labelledby="overview-discover">
            {@render sectionHeader(
              'Discover — never played',
              '/library?filter=albums',
              'overview-discover'
            )}
            <LibraryAlbumsGridV2 albums={discoverAlbums} hrefFor={albumHref} layout="shelf" menu />
          </section>
        {/if}

        <!-- Recently added -->
        {#if showRecents && recentAlbums.length > 0}
          <section aria-labelledby="overview-recent">
            {@render sectionHeader('Recently added', '/library?filter=albums', 'overview-recent')}
            <LibraryAlbumsGridV2 albums={recentAlbums} hrefFor={albumHref} layout="shelf" menu />
          </section>
        {/if}

        <!-- Artists to revisit -->
        {#if showDiscover && randomArtists.length > 0}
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

        <!-- Favourite tracks -->
        {#if showRecents && favoriteTracks.length > 0}
          {@const paged = favoriteTracks.length > FAVOURITE_ROWS}
          <section aria-labelledby="overview-favourites">
            {@render sectionHeader('Favourite tracks', '/tracks?f=mh-liked', 'overview-favourites')}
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

        <!-- From the shelves -->
        {#if showDiscover && randomAlbums.length > 0}
          <section aria-labelledby="overview-shelves">
            {@render sectionHeader(
              'From the shelves',
              '/library?filter=albums',
              'overview-shelves'
            )}
            <LibraryAlbumsGridV2 albums={randomAlbums} hrefFor={albumHref} layout="shelf" menu />
          </section>
        {/if}
      {/if}
    </div>
  </ScrollArea>
</div>
