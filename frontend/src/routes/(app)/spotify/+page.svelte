<script lang="ts">
  import { untrack } from 'svelte';
  import { page } from '$app/state';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import { mapSpotifyCallbackError } from '#lib/spotify-errors.ts';
  import { spotifyLoginNotice } from '#lib/spotify-login.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { createAsyncResource } from '#lib/async-resource.svelte.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import type { DropdownMenuModule } from '#lib/components/ui/dropdown-menu/lazy-dropdown-menu.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { tabpanelProps } from '#lib/components/ui/segmented-control/index.ts';
  import {
    fetchSpotifyStatus,
    fetchSpotifyConnectUrl,
    disconnectSpotify,
    fetchSpotifyLikedSongs,
    fetchSpotifyPlaylists,
    fetchSpotifyCredentials,
    fetchWishlistSources,
    addWishlistSource,
    setWishlistSourceAutoSync,
    removeWishlistSource,
    type SpotifyApiTrack,
    type SpotifyApiPlaylist,
    type WishlistSource
  } from '#lib/api-client.ts';
  import {
    Music2,
    Heart,
    ListMusic,
    Clock,
    AlertCircle,
    CircleCheck,
    LogOut,
    ExternalLink,
    Loader2,
    KeyRound,
    Gift,
    X
  } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import { captureBannerDismissHandoff } from '#lib/focus-handoff.ts';
  import { runMutation } from '#lib/ui-feedback.ts';
  import SpotifyTrackRow from '#lib/components/spotify/SpotifyTrackRow.svelte';
  import PlaylistTileCard from '#lib/components/PlaylistTileCard.svelte';
  import PaginationControls from '#lib/components/spotify/PaginationControls.svelte';
  import TrackListSkeleton from '#lib/components/spotify/TrackListSkeleton.svelte';
  import PlaylistGridSkeleton from '#lib/components/spotify/PlaylistGridSkeleton.svelte';
  import PlaylistDetailView from '#lib/components/spotify/PlaylistDetailView.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import FeatureSetupNotice from '#lib/components/settings/FeatureSetupNotice.svelte';
  import { sectionHref } from '#lib/components/settings/sections.ts';
  import { filterRowsBySearch, type SearchEntry } from '#lib/search/match.ts';
  import { useSearchStatusAnnouncer } from '#lib/hooks/search-status-announcer.svelte.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';

  const statusResource = createAsyncResource(
    async () => {
      const [statusResult, credsResult] = await Promise.all([
        fetchSpotifyStatus(),
        fetchSpotifyCredentials()
      ]);
      return { status: statusResult, credentials: credsResult };
    },
    { fallbackError: 'Could not check your Spotify connection.' }
  );
  const status = $derived(statusResource.data?.status ?? null);
  const loginNotice = $derived(spotifyLoginNotice(status));
  const credentials = $derived(statusResource.data?.credentials ?? null);
  const statusLoadFailed = $derived(statusResource.isError || statusResource.isRetrying);
  const isLoadingStatus = $derived(
    statusResource.isIdle || (statusResource.isLoading && !statusResource.isRetrying)
  );
  let isConnecting = $state(false);
  let isDisconnecting = $state(false);
  let confirmDisconnect = $state(false);

  // A phone scrolls one growing list of likes (more load as the end nears); a desktop keeps the
  // numbered pages, where a table of 50 with a pager is the familiar shape.
  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  // The two Spotify views: a segmented control in the nav bar. The view is in the URL (?tab=), so
  // Back from a playlist returns to the Playlists grid rather than to Liked songs. Switching
  // views replaces the URL — it is a filter of the page, not a page of its own.
  type SpotifyTab = 'liked' | 'playlists';
  const SPOTIFY_TABS = [
    { id: 'liked', label: 'Liked songs' },
    { id: 'playlists', label: 'Playlists' }
  ];
  const spotifyTab = $derived<SpotifyTab>(
    page.url.searchParams.get('tab') === 'playlists' ? 'playlists' : 'liked'
  );
  function selectTab(id: string) {
    void replaceUrl(id === 'playlists' ? '/spotify?tab=playlists' : '/spotify');
  }
  const PLAYLISTS_HREF = '/spotify?tab=playlists';

  let error = $state<string | null>(null);
  let oauthBanner = $state<{ type: 'success' | 'error'; message: string } | null>(null);

  let likedSongs = $state<SpotifyApiTrack[]>([]);
  let likedTotal = $state<number | null>(null);
  // `likedSongs` covers [likedOffset, likedEnd): one page on a desktop, every page loaded so far
  // on a phone.
  let likedOffset = $state(0);
  let likedEnd = $state(0);
  let isLoadingLiked = $state(false);
  let isLoadingMore = $state(false);
  let likedError = $state<string | null>(null);
  let loadMoreError = $state<string | null>(null);
  let likedSearchQuery = $state('');
  const hasMoreLiked = $derived(likedTotal != null && likedEnd < likedTotal);

  let playlists = $state<SpotifyApiPlaylist[]>([]);
  let playlistsLoaded = $state(false);
  let isLoadingPlaylists = $state(false);
  let playlistsError = $state<string | null>(null);
  let playlistSearchQuery = $state('');

  // An open playlist is a page pushed from the grid: /spotify?tab=playlists&playlist=<id>.
  const playlistParam = $derived(page.url.searchParams.get('playlist'));
  const selectedPlaylist = $derived(
    playlistParam ? (playlists.find((p) => p.spotifyId === playlistParam) ?? null) : null
  );
  // A link to a playlist this account doesn't have (or no longer has): back to the grid.
  $effect(() => {
    if (playlistParam && playlistsLoaded && !playlistsError && !selectedPlaylist) {
      untrack(() => void replaceUrl(PLAYLISTS_HREF, { reset: true }));
    }
  });

  let expandedLikedMatchIds = $state(new Set<string>());

  // The page's one scroller (the nav bar's): the playlist grid's scroll memory and the end-of-list
  // observer both use it.
  let scroller = $state<HTMLElement | null>(null);

  // ── Wishlist actions ──────────────────────────────────────────────────────
  // Off by default: collecting a source used to mean every future like was fetched too, which is how
  // a library fills with thousands of tracks nobody went looking for. Adding a source now takes a
  // one-time snapshot unless you ask for more. Existing sources keep whatever they were set to — flip
  // them on the Wishlist page.
  let wishlistAutoSync = $state(false);
  let addingLiked = $state(false);
  let addingPlaylistId = $state<string | null>(null);
  let wishlistSources = $state<WishlistSource[]>([]);

  const playlistSourcesBySpotifyId = $derived.by(() => {
    const map = new Map<string, WishlistSource>();
    for (const source of wishlistSources) {
      if (source.sourceType === 'Playlist' && source.spotifyPlaylistId) {
        map.set(source.spotifyPlaylistId, source);
      }
    }
    return map;
  });

  async function loadWishlistSources() {
    try {
      const result = await fetchWishlistSources();
      wishlistSources = result.sources;
    } catch {
      // Non-fatal: the Spotify views still work if wishlist sources fail to load.
    }
  }

  async function addLikedToWishlist() {
    addingLiked = true;
    try {
      await addWishlistSource('LikedSongs', { autoSync: wishlistAutoSync });
      toast.success('Adding your liked songs to the wishlist — tracks will appear shortly.', {
        description: wishlistAutoSync
          ? 'Songs you like from now on are fetched too.'
          : 'A one-time snapshot. To fetch songs you like later too, tick “Follow new likes” in More first.'
      });
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Failed to add to wishlist');
    } finally {
      addingLiked = false;
    }
  }

  async function addPlaylistToWishlist(playlist: SpotifyApiPlaylist) {
    addingPlaylistId = playlist.spotifyId;
    try {
      const res = await addWishlistSource('Playlist', {
        playlistId: playlist.spotifyId,
        autoSync: wishlistAutoSync
      });
      const created: WishlistSource = {
        id: res.sourceId,
        sourceType: 'Playlist',
        spotifyPlaylistId: playlist.spotifyId,
        provider: 'spotify',
        name: playlist.name,
        imageUrl: playlist.imageUrl ?? null,
        autoSync: wishlistAutoSync,
        createdAtUtc: new Date().toISOString(),
        itemCount: playlist.trackCount
      };
      wishlistSources = [
        ...wishlistSources.filter(
          (s) => !(s.sourceType === 'Playlist' && s.spotifyPlaylistId === playlist.spotifyId)
        ),
        created
      ];
      toast.success(`Adding “${playlist.name}” to your wishlist — tracks will appear shortly.`);
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Failed to add playlist to wishlist');
    } finally {
      addingPlaylistId = null;
    }
  }

  async function togglePlaylistAutoSync(source: WishlistSource, autoSync: boolean) {
    try {
      const res = await setWishlistSourceAutoSync(source.id, autoSync);
      wishlistSources = wishlistSources.map((s) =>
        s.id === source.id ? { ...s, autoSync: res.autoSync } : s
      );
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Failed to update auto-sync');
    }
  }

  async function removePlaylistFromWishlist(playlist: SpotifyApiPlaylist, source: WishlistSource) {
    try {
      await removeWishlistSource(source.id);
      wishlistSources = wishlistSources.filter((s) => s.id !== source.id);
      toast.success(`Removed “${playlist.name}” from your wishlist.`);
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Failed to remove playlist from wishlist');
    }
  }

  const likedLimit = 50;

  function loadStatus() {
    error = null;
    return statusResource.load();
  }

  $effect(() => {
    void loadStatus();
  });

  // Read OAuth callback query params, set banner, clean the URL, then reload status.
  $effect(() => {
    const connected = page.url.searchParams.get('spotify_connected');
    const oauthErr = page.url.searchParams.get('spotify_error');
    if (connected !== '1' && oauthErr == null) return;

    if (connected === '1') {
      oauthBanner = { type: 'success', message: 'Spotify connected successfully.' };
    } else if (oauthErr != null) {
      oauthBanner = { type: 'error', message: mapSpotifyCallbackError(oauthErr) };
    }
    void replaceUrl('/spotify', { reset: true });
    void loadStatus();
  });

  // Only the latest request may land: a phone's scroll and a width change can overlap them.
  let likedRequest = 0;

  /** Replace the list with the page at `offset` (a desktop page turn, a first load, a retry). */
  /** The page asked for last, which a failed one does not become. */
  let requestedLikedOffset = 0;

  async function loadLikedSongs(offset: number) {
    requestedLikedOffset = offset;
    const req = ++likedRequest;
    isLoadingLiked = true;
    isLoadingMore = false;
    likedError = null;
    loadMoreError = null;
    try {
      const result = await fetchSpotifyLikedSongs(offset, likedLimit);
      if (req !== likedRequest) return;
      likedSongs = result.items;
      likedTotal = result.total;
      likedOffset = result.offset;
      likedEnd = result.items.length > 0 ? result.offset + result.items.length : result.total;
    } catch (err) {
      if (req !== likedRequest) return;
      likedError = err instanceof Error ? err.message : 'Failed to load liked songs';
    } finally {
      if (req === likedRequest) isLoadingLiked = false;
    }
  }

  /** A phone's next page, appended to what is on screen. */
  async function loadMoreLiked() {
    if (isLoadingLiked || isLoadingMore || !hasMoreLiked) return;
    const req = ++likedRequest;
    isLoadingMore = true;
    loadMoreError = null;
    try {
      const result = await fetchSpotifyLikedSongs(likedEnd, likedLimit);
      if (req !== likedRequest) return;
      likedSongs = [...likedSongs, ...result.items];
      likedTotal = result.total;
      // An empty page ends the list rather than asking for the same offset forever.
      likedEnd = result.items.length > 0 ? result.offset + result.items.length : result.total;
    } catch (err) {
      if (req !== likedRequest) return;
      loadMoreError = err instanceof Error ? err.message : 'Failed to load more liked songs';
    } finally {
      if (req === likedRequest) isLoadingMore = false;
    }
  }

  // The end of a phone's list: when it comes within a screen of the viewport, the next page loads.
  // Not while searching — the search covers what is loaded, and paging through all of a large
  // library behind the user's back to feed it would hammer Spotify — and not after a failure,
  // which waits for Try again.
  let likedSentinel = $state<HTMLElement | null>(null);
  let sentinelNear = $state(false);
  $effect(() => {
    const el = likedSentinel;
    const root = scroller;
    if (!el || !root) return;
    const io = new IntersectionObserver(
      (entries) => (sentinelNear = entries.some((e) => e.isIntersecting)),
      { root, rootMargin: '0px 0px 600px 0px' }
    );
    io.observe(el);
    return () => {
      io.disconnect();
      sentinelNear = false;
    };
  });
  $effect(() => {
    if (
      compact &&
      sentinelNear &&
      hasMoreLiked &&
      !isLoadingLiked &&
      !isLoadingMore &&
      !loadMoreError &&
      !likedSearchQuery
    ) {
      untrack(() => void loadMoreLiked());
    }
  });

  async function loadPlaylists() {
    isLoadingPlaylists = true;
    playlistsError = null;
    try {
      const result = await fetchSpotifyPlaylists();
      // Spotify can return the same playlist twice (e.g. owned + followed).
      // Dedupe by spotifyId so the keyed each block doesn't crash.
      const seen = new Set<string>();
      playlists = result.items.filter((p) => {
        if (seen.has(p.spotifyId)) return false;
        seen.add(p.spotifyId);
        return true;
      });
      playlistsLoaded = true;
    } catch (err) {
      playlistsError = err instanceof Error ? err.message : 'Failed to load playlists';
    } finally {
      isLoadingPlaylists = false;
    }
  }

  // Load data when Spotify connects. The likes start over from the top when the width crosses
  // md: a phone's grown list and a desktop's one page are different shapes of the same data.
  $effect(() => {
    if (!status?.connected) return;
    void compact;
    untrack(() => void loadLikedSongs(0));
  });
  $effect(() => {
    if (status?.connected) {
      untrack(() => {
        void loadPlaylists();
        void loadWishlistSources();
      });
    }
  });

  async function handleConnect() {
    isConnecting = true;
    error = null;
    try {
      const result = await fetchSpotifyConnectUrl();
      window.location.href = result.authorizationUrl;
    } catch (err) {
      error = err instanceof Error ? err.message : 'Failed to start Spotify connection';
      isConnecting = false;
    }
  }

  async function handleDisconnect() {
    if (isDisconnecting) return;
    isDisconnecting = true;
    try {
      await runMutation(() => disconnectSpotify(), {
        fallbackError: 'Failed to disconnect Spotify.',
        onSuccess: () => {
          if (statusResource.data) {
            statusResource.setData({
              ...statusResource.data,
              status: {
                ...statusResource.data.status,
                connected: false,
                connectedAt: null,
                tokenExpired: false,
                canSaveLikes: false,
                reconnectNeeded: false,
                loginExpiresAt: null,
                loginExpiresSoon: false
              }
            });
          }
          likedSongs = [];
          playlists = [];
          playlistsLoaded = false;
          playlistsError = null;
          wishlistSources = [];
          expandedLikedMatchIds = new Set();
          if (playlistParam) void replaceUrl('/spotify');
        }
      });
    } finally {
      isDisconnecting = false;
    }
  }

  function toggleExpandedLiked(id: string) {
    const next = new Set(expandedLikedMatchIds);
    if (next.has(id)) next.delete(id);
    else next.add(id);
    expandedLikedMatchIds = next;
  }

  const likedSearchCache = new WeakMap<SpotifyApiTrack, SearchEntry<SpotifyApiTrack>>();
  const filteredLikedSongs = $derived(
    filterRowsBySearch(
      likedSongs,
      likedSearchQuery,
      (t) => [t.title, t.artist, t.album],
      likedSearchCache
    )
  );

  const playlistSearchCache = new WeakMap<SpotifyApiPlaylist, SearchEntry<SpotifyApiPlaylist>>();
  const filteredPlaylists = $derived(
    filterRowsBySearch(playlists, playlistSearchQuery, (p) => [p.name], playlistSearchCache)
  );

  useSearchStatusAnnouncer({
    channel: 'spotify-liked-search',
    query: () => likedSearchQuery,
    shown: () => filteredLikedSongs.length,
    total: () => likedSongs.length,
    singular: 'liked song',
    plural: 'liked songs',
    loading: () => isLoadingLiked,
    error: () => Boolean(likedError),
    enabled: () => spotifyTab === 'liked' && Boolean(status?.connected) && !selectedPlaylist
  });

  useSearchStatusAnnouncer({
    channel: 'spotify-playlists-search',
    query: () => playlistSearchQuery,
    shown: () => filteredPlaylists.length,
    total: () => playlists.length,
    singular: 'playlist',
    plural: 'playlists',
    loading: () => isLoadingPlaylists,
    error: () => Boolean(playlistsError),
    enabled: () => spotifyTab === 'playlists' && Boolean(status?.connected) && !selectedPlaylist
  });

  // A liked-songs search covers only the songs loaded so far, so its count says so.
  const searchMatches = $derived(
    spotifyTab === 'liked'
      ? {
          shown: filteredLikedSongs.length,
          total: likedSongs.length,
          detail:
            likedTotal != null && likedSongs.length < likedTotal
              ? compact
                ? 'loaded so far'
                : 'on this page'
              : undefined
        }
      : { shown: filteredPlaylists.length, total: playlists.length }
  );

  const hasCredentials = $derived(credentials?.hasClientSecret && credentials?.clientId);

  // The one subtitle: what this view holds. When the connection was made is Settings › Sources'
  // business, not this header's.
  const meta = $derived.by(() => {
    if (spotifyTab === 'liked') {
      if (likedTotal == null) return undefined;
      return `${likedTotal.toLocaleString()} liked songs`;
    }
    if (!playlistsLoaded) return undefined;
    return `${playlists.length} playlists`;
  });

  // The grid unmounts while a playlist is open; put it back where it was on return.
  let gridScrollTop = 0;
  /** Where each track is among the loaded ones, which a filter does not change. */
  const likedPosition = $derived(new Map(likedSongs.map((track, i) => [track, i])));
  $effect(() => {
    const el = scroller;
    if (!el || spotifyTab !== 'playlists' || gridScrollTop <= 0) return;
    const top = gridScrollTop;
    gridScrollTop = 0; // once: a later tab switch starts where the page is
    requestAnimationFrame(() => (el.scrollTop = top));
  });
  const tabIdPrefix = $props.id();
  let oauthBannerEl = $state<HTMLElement | null>(null);

  function dismissOauthBanner() {
    const scope = oauthBannerEl?.closest<HTMLElement>('[data-mh-content], main') ?? null;
    const handoff = captureBannerDismissHandoff({
      containers: oauthBannerEl,
      fallbacks: [
        () => scope?.querySelector<HTMLElement>('h1[tabindex="-1"], h2[tabindex="-1"]'),
        () => scope?.querySelector<HTMLElement>('button:not([disabled]), a[href]')
      ]
    });
    oauthBanner = null;
    void handoff.complete();
  }
</script>

{#snippet oauthNotice()}
  {#if oauthBanner}
    <div
      bind:this={oauthBannerEl}
      role={oauthBanner.type === 'error' ? 'alert' : 'status'}
      class="text-subheadline flex items-start gap-2 rounded-xl py-1 pr-1 pl-4 text-left md:text-sm {oauthBanner.type ===
      'success'
        ? 'bg-primary/10 text-foreground'
        : 'bg-destructive/10 text-destructive-text'}"
    >
      {#if oauthBanner.type === 'success'}
        <CircleCheck class="text-primary mt-2.5 size-4 shrink-0" aria-hidden="true" />
      {:else}
        <AlertCircle class="mt-2.5 size-4 shrink-0" aria-hidden="true" />
      {/if}
      <p class="flex-1 py-2">{oauthBanner.message}</p>
      <Button
        variant="ghost"
        size="icon"
        class="size-11 shrink-0 rounded-full md:size-8"
        aria-label="Dismiss"
        onclick={dismissOauthBanner}
      >
        <X />
      </Button>
    </div>
  {/if}
{/snippet}

<!-- The option that qualifies the add, then the account action. Adding (the liked songs, or a
     playlist from its card) takes a one-time snapshot unless this is ticked; then the source keeps
     being fetched — new likes, or songs added to the playlist later. The menu stays open on a
     toggle, so the change is seen to take. -->
{#snippet moreItems(DropdownMenu: DropdownMenuModule)}
  <DropdownMenu.CheckboxItem bind:checked={wishlistAutoSync} closeOnSelect={false}>
    {spotifyTab === 'liked' ? 'Follow new likes' : 'Follow new songs'}
  </DropdownMenu.CheckboxItem>
  <DropdownMenu.Separator />
  <DropdownMenu.Item
    variant="destructive"
    disabled={isDisconnecting}
    onSelect={() => (confirmDisconnect = true)}
  >
    <LogOut /> Disconnect Spotify…
  </DropdownMenu.Item>
{/snippet}

<!-- The Liked songs view's one prominent action. On a phone it is an icon in the bar's capsule
     (named in full for VoiceOver); a desktop bar has room for words. -->
{#snippet likedActions()}
  {#if spotifyTab === 'liked'}
    {#if compact}
      <Button
        size="icon"
        onclick={addLikedToWishlist}
        busy={addingLiked}
        aria-label="Add liked songs to the wishlist"
      >
        {#if addingLiked}<Loader2 class="animate-spin" />{:else}<Gift />{/if}
      </Button>
    {:else}
      <Button
        size="sm"
        class="h-8 gap-1.5 rounded-full px-3"
        onclick={addLikedToWishlist}
        busy={addingLiked}
        title="Add liked songs to the wishlist"
      >
        {#if addingLiked}<Loader2 class="animate-spin" />{:else}<Gift />{/if}
        Add to wishlist
      </Button>
    {/if}
  {/if}
{/snippet}

<!-- The end of a phone's liked list: the observer's target, then what is happening there — the
     next page loading, a failure with Try again, or (while searching, when nothing loads on its
     own) how much the search covered and a way to widen it. A button rather than scroll alone, so
     VoiceOver and Switch Control can ask for more too. -->
{#snippet likedListEnd()}
  <div bind:this={likedSentinel} aria-hidden="true" class="h-px"></div>
  {#if isLoadingMore}
    <div role="status" class="flex justify-center py-5">
      <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
      <span class="sr-only">Loading more liked songs…</span>
    </div>
  {:else if loadMoreError}
    <div class="flex flex-col items-center gap-2 px-6 py-5 text-center">
      <p role="alert" class="text-subheadline text-muted-foreground">{loadMoreError}</p>
      <Button variant="gray" class="h-11 rounded-full px-5" onclick={loadMoreLiked}>
        Try again
      </Button>
    </div>
  {:else if hasMoreLiked}
    <div class="flex flex-col items-center gap-2 px-6 pt-3 pb-5 text-center">
      {#if likedSearchQuery}
        <p class="text-footnote text-muted-foreground">
          Searched the first {likedSongs.length.toLocaleString()} of {(
            likedTotal ?? 0
          ).toLocaleString()} liked songs.
        </p>
      {/if}
      <Button variant="gray" class="h-11 rounded-full px-5" onclick={loadMoreLiked}>
        Load more
      </Button>
    </div>
  {/if}
{/snippet}

<!-- The Spotify page belongs to the Add group. The Liked songs / Playlists views are a
     segmented control in its own nav bar. -->
{#if isLoadingStatus || statusLoadFailed || !status?.connected}
  <div class="flex min-h-0 flex-1 flex-col">
    <ScrollArea class="min-h-0 flex-1" viewportClass="overscroll-contain">
      <PageToolbarV2
        title="Spotify"
        meta={isLoadingStatus || statusLoadFailed
          ? null
          : status?.reconnectNeeded
            ? 'Reconnect needed'
            : 'Not connected'}
      />
      {#if statusLoadFailed}
        <LoadErrorState
          variant="empty"
          title="Couldn't check Spotify status"
          detail="MusicHoarder couldn't reach the server to verify your Spotify connection."
          retrying={statusResource.isRetrying}
          onRetry={() => void statusResource.retry()}
        />
      {:else if isLoadingStatus}
        <div role="status" class="flex justify-center py-20">
          <Loader2 class="text-muted-foreground size-8 animate-spin" aria-hidden="true" />
          <span class="sr-only">Checking the Spotify connection…</span>
        </div>
      {:else}
        <div class="mx-auto flex max-w-md flex-col items-center px-6 pt-8 pb-10 text-center">
          <!-- Spotify's green as a FILL with a black glyph (8.1:1) — never as text on a tint. -->
          <div class="mb-6 grid size-20 place-items-center rounded-full bg-[#1DB954] text-black">
            <Music2 class="size-10" aria-hidden="true" />
          </div>
          <h2
            tabindex="-1"
            class="text-title-2 focus-visible:ring-ring mb-2 rounded-sm focus-visible:ring-2 focus-visible:outline-hidden md:text-2xl md:font-bold"
          >
            {status?.reconnectNeeded ? 'Reconnect Spotify' : 'Connect Spotify'}
          </h2>
          <p class="text-body text-muted-foreground mb-8 md:text-sm">
            {loginNotice ?? 'Link your Spotify account to browse your playlists and liked songs.'}
          </p>

          {#if oauthBanner}
            <div class="mb-6 w-full">{@render oauthNotice()}</div>
          {/if}

          {#if error}
            <div
              role="alert"
              class="bg-destructive/10 text-destructive-text text-subheadline mb-6 w-full rounded-xl px-4 py-3 md:text-sm"
            >
              {error}
            </div>
          {/if}

          {#if !hasCredentials}
            <div class="w-full text-left">
              <FeatureSetupNotice
                class="mx-0"
                contentClass="bg-muted"
                icon={KeyRound}
                iconClass=""
                title="Spotify API credentials required"
                description="Add your Spotify Client ID and Client Secret in Sources before connecting."
                nonAdminDescription="Spotify API credentials are not configured on this server. Ask your server administrator to add them in Settings."
                actionLabel="Go to Settings"
                settingsHref={sectionHref('sources')}
                settingsLocation="Sources"
              />
            </div>
          {:else}
            <Button
              size="pill"
              class="bg-[#1DB954] px-8 text-black hover:bg-[#1DB954]/90 md:h-10 md:text-sm"
              onclick={handleConnect}
              busy={isConnecting}
            >
              {#if isConnecting}
                <Loader2 class="animate-spin" />
              {:else}
                <ExternalLink />
              {/if}
              {status?.reconnectNeeded ? 'Reconnect with Spotify' : 'Connect with Spotify'}
            </Button>
          {/if}
        </div>
      {/if}
    </ScrollArea>
  </div>
{:else if playlistParam}
  {#if selectedPlaylist}
    {@const selectedWishlistSource =
      playlistSourcesBySpotifyId.get(selectedPlaylist.spotifyId) ?? null}
    <PlaylistDetailView
      playlist={selectedPlaylist}
      backHref={PLAYLISTS_HREF}
      wishlistSource={selectedWishlistSource}
      isAdding={addingPlaylistId === selectedPlaylist.spotifyId}
      onAddToWishlist={() => addPlaylistToWishlist(selectedPlaylist)}
      onToggleAutoSync={selectedWishlistSource
        ? (autoSync) => togglePlaylistAutoSync(selectedWishlistSource, autoSync)
        : undefined}
      onRemoveFromWishlist={selectedWishlistSource
        ? () => removePlaylistFromWishlist(selectedPlaylist, selectedWishlistSource)
        : undefined}
    />
  {:else}
    <!-- A pushed playlist whose list is still loading or failed to load (a deep link or a reload). -->
    <div class="flex min-h-0 flex-1 flex-col">
      <ScrollArea class="min-h-0 flex-1" viewportClass="overscroll-contain">
        <PageToolbarV2
          title="Playlist"
          largeTitle={false}
          back={{ label: 'Spotify', href: PLAYLISTS_HREF }}
        />
        {#if playlistsError}
          <LoadErrorState
            variant="empty"
            title="Couldn't load playlist"
            detail={playlistsError}
            retrying={isLoadingPlaylists}
            announceChannel="spotify-playlists-error"
            onRetry={loadPlaylists}
          />
        {:else}
          <TrackListSkeleton />
        {/if}
      </ScrollArea>
    </div>
  {/if}
{:else}
  <div class="flex min-h-0 flex-1 flex-col">
    <ScrollArea
      bind:viewportRef={scroller}
      class="min-h-0 flex-1"
      viewportClass="overscroll-contain"
    >
      <PageToolbarV2
        title="Spotify"
        {meta}
        metaFrom="lg"
        matches={searchMatches}
        tabs={SPOTIFY_TABS}
        activeTab={spotifyTab}
        onselectTab={selectTab}
        {tabIdPrefix}
        actions={spotifyTab === 'liked' ? likedActions : undefined}
        more={moreItems}
      >
        {#snippet search()}
          {#if spotifyTab === 'liked'}
            <!-- Spotify has no search over saved tracks, so this searches what is loaded: a
                 phone's growing list (the list's end says how much that is), or a desktop's page. -->
            <SearchField
              bind:value={likedSearchQuery}
              label={compact ? 'Search liked songs' : 'Filter this page'}
            />
          {:else}
            <SearchField bind:value={playlistSearchQuery} label="Search playlists" />
          {/if}
        {/snippet}
      </PageToolbarV2>

      {#if oauthBanner}
        <div class="px-4 pt-2 pb-2 md:px-7">{@render oauthNotice()}</div>
      {/if}

      {#if loginNotice}
        <div class="px-4 pt-2 pb-2 md:px-7">
          <div
            role="status"
            class="bg-muted text-subheadline flex flex-wrap items-center gap-x-3 gap-y-1 rounded-xl px-4 py-2 md:text-sm"
          >
            <AlertCircle class="size-4 shrink-0" aria-hidden="true" />
            <p class="min-w-0 flex-1 basis-48 py-1">{loginNotice}</p>
            <Button
              variant="gray"
              class="h-11 shrink-0 rounded-full px-4 md:h-8 md:px-3"
              onclick={handleConnect}
              busy={isConnecting}
            >
              {#if isConnecting}<Loader2 class="animate-spin" />{/if}
              Reconnect Spotify
            </Button>
          </div>
          {#if error}
            <p role="alert" class="text-destructive-text text-footnote px-4 pt-1">{error}</p>
          {/if}
        </div>
      {/if}

      <div {...tabpanelProps(tabIdPrefix, spotifyTab)}>
        {#if spotifyTab === 'liked'}
          {#if likedError}
            <LoadErrorState
              variant="empty"
              title="Couldn't load liked songs"
              detail={likedError}
              retrying={isLoadingLiked}
              announceChannel="spotify-liked-error"
              onRetry={() => loadLikedSongs(requestedLikedOffset)}
            />
          {:else if isLoadingLiked}
            <TrackListSkeleton />
          {:else}
            <div
              class="text-muted-foreground border-separator hidden items-center gap-3 border-b px-3 py-2 text-xs md:mx-4 md:flex"
            >
              <span class="w-8 text-right">#</span>
              <span class="size-10"></span>
              <span class="flex-1">Title</span>
              <span class="hidden max-w-[200px] md:block">Album</span>
              <span class="hidden w-24 text-right lg:block">Date added</span>
              <span class="w-12 text-right">
                <Clock class="inline size-3.5" aria-hidden="true" /><span class="sr-only">
                  Duration
                </span>
              </span>
              <span class="w-[120px] shrink-0 text-right">Library</span>
            </div>
            <div class="py-1 md:px-4 md:py-2">
              {#each filteredLikedSongs as track, i (`${track.spotifyId}-${i}`)}
                <SpotifyTrackRow
                  {track}
                  index={likedOffset + (likedPosition.get(track) ?? i)}
                  showDateAdded
                  expanded={expandedLikedMatchIds.has(track.spotifyId)}
                  onToggleExpand={() => toggleExpandedLiked(track.spotifyId)}
                />
              {/each}
            </div>
            {#if filteredLikedSongs.length === 0}
              <!-- On a phone the list's end follows, saying how far the search reached. -->
              {#if !likedSearchQuery}
                <EmptyState
                  icon={Heart}
                  title="No liked songs yet"
                  hint="Songs you like on Spotify show up here."
                />
              {:else}
                <EmptyState
                  role={null}
                  icon={Heart}
                  title={compact ? 'No matches' : 'No matches on this page'}
                  hint={compact
                    ? `No loaded song matches “${likedSearchQuery}”.`
                    : `The search covers this page only — try another page for “${likedSearchQuery}”.`}
                  action={{ label: 'Clear search', onclick: () => (likedSearchQuery = '') }}
                />
              {/if}
            {/if}
            {#if compact}
              {@render likedListEnd()}
            {:else}
              <!-- The pager hides itself when everything fits on one page (or there is nothing at
                 all). It stays under a search miss: the search covers this page only, so the
                 other pages are exactly where to look next. -->
              <PaginationControls
                offset={likedOffset}
                limit={likedLimit}
                total={likedTotal ?? 0}
                onPageChange={loadLikedSongs}
                isLoading={isLoadingLiked}
              />
            {/if}
          {/if}
        {:else if playlistsError}
          <LoadErrorState
            variant="empty"
            title="Couldn't load playlists"
            detail={playlistsError}
            retrying={isLoadingPlaylists}
            announceChannel="spotify-playlists-error"
            onRetry={loadPlaylists}
          />
        {:else if isLoadingPlaylists}
          <PlaylistGridSkeleton />
        {:else if filteredPlaylists.length === 0}
          {#if playlistSearchQuery}
            <EmptyState
              role={null}
              icon={ListMusic}
              title="No matching playlists"
              hint={`Nothing matches “${playlistSearchQuery}”.`}
              action={{ label: 'Clear search', onclick: () => (playlistSearchQuery = '') }}
            />
          {:else}
            <EmptyState
              icon={ListMusic}
              title="No playlists yet"
              hint="Playlists you make or follow on Spotify show up here."
            />
          {/if}
        {:else}
          <div
            class="grid grid-cols-2 gap-x-4 gap-y-5 px-4 pt-2 pb-4 sm:grid-cols-3 md:grid-cols-4 md:px-7 md:pt-4 lg:grid-cols-5"
          >
            {#each filteredPlaylists as playlist (playlist.spotifyId)}
              <PlaylistTileCard
                title={playlist.name}
                subtitle="{playlist.trackCount} tracks{playlist.ownerName
                  ? ` · ${playlist.ownerName}`
                  : ''}"
                coverUrl={playlist.imageUrl}
                href="{PLAYLISTS_HREF}&playlist={encodeURIComponent(playlist.spotifyId)}"
                onOpen={() => (gridScrollTop = scroller?.scrollTop ?? 0)}
                completed={playlistSourcesBySpotifyId.has(playlist.spotifyId)}
                completedLabel="In wishlist"
                onAction={() => addPlaylistToWishlist(playlist)}
                actionAriaLabel="Add “{playlist.name}” to the wishlist"
                actionTitle="Add to wishlist"
                isBusy={addingPlaylistId === playlist.spotifyId}
              />
            {/each}
          </div>
        {/if}
      </div>
    </ScrollArea>
  </div>
{/if}

<!-- Disconnecting drops the saved Spotify session; it is not undone by a tap, so it asks. -->
<AlertDialog.Root bind:open={confirmDisconnect}>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>Disconnect Spotify?</AlertDialog.Title>
      <AlertDialog.Description>
        The saved Spotify sign-in and its library matches are cleared, so liked songs and playlists
        stop showing here until you connect again. Nothing in your library is removed.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action
        variant="destructive"
        onclick={() => {
          confirmDisconnect = false;
          void handleDisconnect();
        }}
      >
        Disconnect
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>
