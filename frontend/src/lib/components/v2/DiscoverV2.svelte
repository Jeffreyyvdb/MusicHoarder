<script lang="ts" module>
  import type { DiscoverPlaylistSummary as BrowsedPlaylist } from '#lib/api-client.ts';

  // The unsearched grid as last shown, so coming back to the tab opens on it instead of a skeleton.
  // An account switch reloads the document, so it never outlives its account.
  let lastBrowse: BrowsedPlaylist[] | null = null;
</script>

<script lang="ts">
  import { untrack } from 'svelte';
  import { page } from '$app/state';
  import { isDemo } from '#lib/auth/capabilities.ts';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import { Skeleton } from '#lib/components/ui/skeleton/index.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import {
    Compass,
    Link2,
    Loader2,
    ListMusic,
    Plus,
    CircleCheck,
    Gift,
    RefreshCw,
    Search
  } from '@lucide/svelte';
  import {
    fetchDiscoverPlaylists,
    fetchDiscoverPlaylist,
    addWishlistSource,
    removeWishlistSource,
    setWishlistSourceAutoSync,
    fetchSettings,
    type DiscoverPlaylistSummary,
    type DiscoverPlaylistDetail
  } from '#lib/api-client.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { useSearchStatusAnnouncer } from '#lib/hooks/search-status-announcer.svelte.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';
  import { albumTint } from '#lib/album-tint.ts';
  import { computeInitials, formatCompactCount } from '#lib/formatters.ts';
  import { toast } from 'svelte-sonner';
  import PlaylistTileCard from '#lib/components/PlaylistTileCard.svelte';
  import { heroTitle } from '#lib/components/discover/hero-title.ts';
  import PlaylistGridSkeleton from '#lib/components/spotify/PlaylistGridSkeleton.svelte';
  import TrackListSkeleton from '#lib/components/spotify/TrackListSkeleton.svelte';

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  // ── Browse state ────────────────────────────────────────────────────────────
  let playlists = $state<DiscoverPlaylistSummary[]>(lastBrowse ?? []);
  let loadingPlaylists = $state(lastBrowse === null);
  let playlistsError = $state<string | null>(null);

  let searchQuery = $state('');
  let debouncedSearch = $state('');

  // ── Detail state ──────────────────────────────────────────────────────────
  // The open playlist is a page of its own: /discover?playlist=spotify:<id>, a push from the grid,
  // so Back returns to the grid (with its search and scroll intact — this component stays mounted)
  // and a playlist can be linked. A bare id is accepted too.
  const SPOTIFY = 'spotify:';
  const playlistParam = $derived.by(() => {
    const raw = page.url.searchParams.get('playlist');
    if (!raw) return null;
    return raw.startsWith(SPOTIFY) ? raw.slice(SPOTIFY.length) || null : raw;
  });
  function playlistHref(id: string): string {
    return `/discover?playlist=${encodeURIComponent(SPOTIFY + id)}`;
  }
  function playlistSubtitle(playlist: DiscoverPlaylistSummary): string {
    const followers = `${formatCompactCount(playlist.followers)} follower${playlist.followers === 1 ? '' : 's'}`;
    if (playlist.trackCount === null || playlist.trackCount === undefined) return followers;
    return `${followers} · ${playlist.trackCount.toLocaleString()} track${playlist.trackCount === 1 ? '' : 's'}`;
  }
  let detail = $state<DiscoverPlaylistDetail | null>(null);
  let loadingDetail = $state(false);
  let detailError = $state<string | null>(null);

  // An open playlist names its page, so the Back label of anything pushed from it and the
  // browser-tab title (which the route announcer reads) say the playlist rather than "Discover".
  // Only once the detail is the one the URL names: a previous playlist lingers while the next
  // loads. titleOf is read first so the effect runs again once the navigation is recorded — until
  // then the entry does not exist and setTitle has nothing to patch.
  $effect(() => {
    const title =
      playlistParam && detail?.playlist.id === playlistParam ? detail.playlist.title : null;
    if (title && tabMemory.titleOf(page.url) !== title) tabMemory.setTitle(page.url, title);
  });

  // ── Shared feedback ───────────────────────────────────────────────────────
  let busyKeys = $state(new Set<string>());
  // Only a requester and the demo reach this page.
  const canRequest = $derived(!isDemo(page.data.user));

  // Deploy-time switch: whether subscribing also auto-downloads. null until settings load.
  let downloadsEnabled = $state<boolean | null>(null);

  function setBusy(key: string, on: boolean) {
    const next = new Set(busyKeys);
    if (on) next.add(key);
    else next.delete(key);
    busyKeys = next;
  }

  // Keep a playlist's subscription state consistent across the grid and the open detail view.
  function syncSubState(id: string, patch: Partial<DiscoverPlaylistSummary>) {
    for (const p of playlists) if (p.id === id) Object.assign(p, patch);
    if (detail && detail.playlist.id === id) Object.assign(detail.playlist, patch);
  }

  // Monotonic request tokens: a slower earlier response must not overwrite a newer one when the
  // search changes (grid) or another playlist is opened (detail) mid-flight.
  let playlistsReq = 0;
  let detailReq = 0;

  // ── Loading ───────────────────────────────────────────────────────────────
  async function loadPlaylists(quiet = false) {
    const token = ++playlistsReq;
    if (!quiet) {
      loadingPlaylists = true;
      playlistsError = null;
    }
    try {
      const res = await fetchDiscoverPlaylists(debouncedSearch ? { search: debouncedSearch } : {});
      if (token !== playlistsReq) return; // superseded by a newer load
      playlists = res.playlists;
      if (!debouncedSearch) lastBrowse = playlists;
      if (!quiet && playlists.some((p) => p.coverUrl === null)) void fillLateCovers(token);
    } catch (err) {
      if (token !== playlistsReq) return;
      if (!quiet) {
        playlistsError = err instanceof Error ? err.message : 'Failed to load playlists';
      }
    } finally {
      // Also after a quiet load: it may have superseded the one that showed the skeleton.
      if (token === playlistsReq) loadingPlaylists = false;
    }
  }

  // The API answers with the covers it holds and looks the others up after that, so the first visit
  // gets them from a second look. A cover still missing then comes with the next visit.
  async function fillLateCovers(token: number) {
    await new Promise((resolve) => setTimeout(resolve, 2000));
    if (token !== playlistsReq) return;
    try {
      const res = await fetchDiscoverPlaylists(debouncedSearch ? { search: debouncedSearch } : {});
      if (token !== playlistsReq) return;
      const covers = new Map(res.playlists.map((p) => [p.id, p.coverUrl]));
      for (const p of playlists) p.coverUrl ??= covers.get(p.id) ?? null;
    } catch {
      // The grid stays as it is, with a tint where the cover would be.
    }
  }

  // Settings load once on mount (no reactive reads).
  $effect(() => {
    void (async () => {
      try {
        const { downloads } = await fetchSettings();
        downloadsEnabled = downloads.enabled && downloads.autoDownload;
      } catch {
        // Non-fatal — we just omit the auto-download note.
      }
    })();
  });

  // Debounce the search box (~300ms).
  $effect(() => {
    const q = searchQuery;
    const id = setTimeout(() => {
      debouncedSearch = q.trim();
    }, 300);
    return () => clearTimeout(id);
  });

  // Reload the grid whenever the debounced search changes.
  $effect(() => {
    const search = debouncedSearch;
    untrack(() => {
      if (search || !lastBrowse) {
        void loadPlaylists();
        return;
      }
      playlists = lastBrowse;
      playlistsError = null;
      loadingPlaylists = false;
      void loadPlaylists(true);
    });
  });

  async function loadDetail(id: string, quiet = false) {
    const token = ++detailReq;
    if (!quiet) {
      loadingDetail = true;
      detailError = null;
    }
    try {
      const res = await fetchDiscoverPlaylist(id);
      if (token !== detailReq) return; // superseded by opening another playlist
      detail = res;
    } catch (err) {
      if (token !== detailReq) return;
      if (!quiet) {
        detailError = err instanceof Error ? err.message : 'Failed to load playlist';
      }
    } finally {
      if (token === detailReq) loadingDetail = false;
    }
  }

  // The URL opens (and closes) the detail. Opening from the grid seeds the header from the grid's
  // summary so it shows at once; loadDetail then fills in the tracks.
  $effect(() => {
    const id = playlistParam;
    untrack(() => {
      if (!id) {
        detailReq++; // drop any response still in flight
        detail = null;
        detailError = null;
        loadingDetail = false;
        return;
      }
      if (detail?.playlist.id === id) return;
      const seed = playlists.find((p) => p.id === id);
      detail = seed ? { playlist: seed, tracks: [] } : null;
      detailError = null;
      void loadDetail(id);
    });
  });

  // ── Subscribe actions (grid + detail) ──────────────────────────────────────
  function subscribedMessage(title: string): string {
    return `Subscribed to “${title}” — new tracks will be synced${
      downloadsEnabled ? ' and downloaded' : ''
    } automatically.`;
  }

  async function subscribe(p: DiscoverPlaylistSummary) {
    setBusy(p.id, true);
    try {
      const res = await addWishlistSource('SpotifyArchivePlaylist', {
        playlistId: p.id,
        autoSync: true
      });
      syncSubState(p.id, { subscribed: true, sourceId: res.sourceId, autoSync: true });
      toast.success(subscribedMessage(p.title));
      // The wishlist source snapshot runs in the background; refresh once so track
      // in-library / in-wishlist badges catch up.
      setTimeout(() => {
        if (playlistParam === p.id) void loadDetail(p.id, true);
        else void loadPlaylists(true);
      }, 4000);
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Failed to subscribe');
    } finally {
      setBusy(p.id, false);
    }
  }

  async function unsubscribe(p: DiscoverPlaylistSummary) {
    if (p.sourceId == null) return;
    setBusy(p.id, true);
    try {
      await removeWishlistSource(p.sourceId);
      syncSubState(p.id, { subscribed: false, sourceId: null, autoSync: null });
      toast.success(`Unsubscribed from “${p.title}”`);
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Failed to unsubscribe');
    } finally {
      setBusy(p.id, false);
    }
  }

  // Unsubscribing drops the source's sync history (adding it again starts over), so it asks first.
  let confirmUnsubscribe = $state(false);

  // The switch is bound through a getter/setter: it shows the request's intent while it runs and
  // the source's real state after, so a failed request puts it back instead of leaving the thumb
  // flipped over a setting that did not change.
  let autoSyncPending = $state<boolean | null>(null);
  async function toggleAutoSync(p: DiscoverPlaylistSummary, on: boolean) {
    if (p.sourceId == null) return;
    setBusy(p.id, true);
    autoSyncPending = on;
    try {
      const res = await setWishlistSourceAutoSync(p.sourceId, on);
      syncSubState(p.id, { autoSync: res.autoSync });
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Failed to update auto-sync');
    } finally {
      autoSyncPending = null;
      setBusy(p.id, false);
    }
  }

  function clearSearch() {
    searchQuery = '';
    debouncedSearch = '';
  }

  function openAddLinkDialog() {
    addLinkDialog.open({
      onPlaylistSubscribed: (p, res) => {
        syncSubState(p.playlistId, { subscribed: true, sourceId: res.sourceId, autoSync: true });
      }
    });
  }

  // What the header says about a playlist: who made it, how many follow it, and its length once known.
  function playlistStats(p: DiscoverPlaylistSummary): string {
    const parts = [
      p.creatorName ?? 'Spotify',
      `${formatCompactCount(p.followers)} follower${p.followers === 1 ? '' : 's'}`
    ];
    if (p.trackCount != null)
      parts.push(`${p.trackCount.toLocaleString()} song${p.trackCount === 1 ? '' : 's'}`);
    return parts.join(' · ');
  }

  function fmtDuration(ms: number | null): string {
    if (ms == null) return '--:--';
    const total = Math.round(ms / 1000);
    const m = Math.floor(total / 60);
    const s = total % 60;
    return `${m}:${s.toString().padStart(2, '0')}`;
  }

  const gridMeta = $derived.by(() => {
    // A status, not nothing: the subtitle's line was held while loading, and dropping it on an
    // error would pull the page up by a line.
    if (playlistsError) return 'Unavailable';
    if (loadingPlaylists) return null;
    const n = `${playlists.length} playlist${playlists.length === 1 ? '' : 's'}`;
    return debouncedSearch ? `${n} matching “${debouncedSearch}”` : `Most followed · ${n}`;
  });

  useSearchStatusAnnouncer({
    channel: 'discover-search',
    query: () => debouncedSearch,
    shown: () => playlists.length,
    total: () => playlists.length,
    singular: 'playlist',
    plural: 'playlists',
    loading: () => loadingPlaylists,
    error: () => Boolean(playlistsError),
    enabled: () => !playlistParam
  });

  // The cover's tint fills an empty cover (no artwork) — identity lives in the art.
  const tint = $derived(
    detail ? albumTint(detail.playlist.creatorName ?? 'Spotify', detail.playlist.title) : null
  );
  const detailBusy = $derived(detail ? busyKeys.has(detail.playlist.id) : false);

  // The grid unmounts while a playlist is open; put it back where it was on return.
  let gridScroller = $state<HTMLElement | null>(null);
  let gridScrollTop = 0;
  $effect(() => {
    const el = gridScroller;
    if (el && gridScrollTop > 0) requestAnimationFrame(() => (el.scrollTop = gridScrollTop));
  });
  function rememberGridScroll() {
    if (gridScroller) gridScrollTop = gridScroller.scrollTop;
  }

  // On a phone the bar's inline title waits until the hero's title has scrolled under it (see
  // heroTitle); md+ keeps the desktop toolbar's title, beside a hero that is not centred.
  let heroVisible = $state(true);
</script>

<!-- ── Detail: a pushed page ─────────────────────────────────────────────────────────── -->
{#if playlistParam}
  <div
    class="hero-scroller flex min-h-0 flex-1 flex-col"
    data-hero-visible={compact && detail && heroVisible ? '' : undefined}
  >
    <ScrollArea class="min-h-0 flex-1" viewportClass="overscroll-contain">
      <PageToolbarV2
        title={detail?.playlist.title ?? 'Playlist'}
        largeTitle={false}
        back={{ label: 'Discover', href: '/discover' }}
      />

      {#if detail}
        {@const p = detail.playlist}
        <!-- Hero: the cover centred on a phone (Apple Music's playlist page), beside the title on
             desktop. -->
        <div
          class="flex flex-col items-center px-4 pt-3 pb-6 text-center md:flex-row md:items-end md:gap-7 md:px-7 md:pt-7 md:text-left"
        >
          <div
            class="relative grid size-44 shrink-0 place-items-center overflow-hidden rounded-md shadow-[0_12px_32px_rgb(0_0_0/0.22)] md:size-40"
            style="background: linear-gradient(135deg, {tint?.from} 0%, {tint?.to} 100%);"
          >
            {#if p.coverUrl}
              <img
                src={p.coverUrl}
                alt=""
                crossorigin="anonymous"
                draggable="false"
                class="absolute inset-0 size-full object-cover"
              />
            {:else}
              <span class="text-4xl font-bold tracking-[-0.04em] text-white">
                {computeInitials(p.title)}
              </span>
            {/if}
          </div>
          <div class="mt-4 min-w-0 md:mt-0 md:pb-1">
            <h2
              use:heroTitle={(v) => (heroVisible = v)}
              class="text-title-2 text-balance break-words md:text-[1.625rem] md:leading-8"
            >
              {p.title}
            </h2>
            <p class="text-subheadline text-muted-foreground mt-1 md:text-sm">
              {playlistStats(p)}
            </p>
            {#if p.description}
              <p
                class="text-footnote text-muted-foreground md:text-nav mx-auto mt-2 max-w-md text-pretty md:mx-0 md:max-w-2xl"
              >
                {p.description}
              </p>
            {/if}
            {#if canRequest && !p.subscribed}
              <!-- The page's one prominent action. -->
              <Button
                size="pill"
                class="mt-5 min-w-44 md:h-9 md:min-w-0 md:px-4 md:text-sm"
                busy={detailBusy}
                onclick={() => subscribe(p)}
              >
                {#if detailBusy}<Loader2 class="animate-spin" />{:else}<Plus />{/if}
                Subscribe
              </Button>
              {#if downloadsEnabled}
                <p class="text-footnote text-muted-foreground mt-2 md:text-xs">
                  New tracks added to a subscribed playlist are downloaded into your library
                  automatically.
                </p>
              {/if}
            {/if}
          </div>
        </div>

        {#if canRequest && p.subscribed}
          <div class="pb-6 md:max-w-xl md:px-7">
            <GroupedList.Section
              header="Subscription"
              contentClass="bg-muted"
              footer={
                downloadsEnabled
                  ? 'New tracks added to this playlist are downloaded into your library automatically.'
                  : 'New tracks added to this playlist are added to your wishlist.'
              }
            >
              <GroupedList.Row label="Auto-sync new tracks">
                {#snippet trailing()}
                  <Switch
                    bind:checked={
                      () => autoSyncPending ?? p.autoSync ?? false,
                      (on) => void toggleAutoSync(p, on)
                    }
                    disabled={detailBusy}
                    aria-label="Auto-sync new tracks"
                  />
                {/snippet}
              </GroupedList.Row>
              <GroupedList.Row
                label="Unsubscribe"
                destructive
                busy={detailBusy}
                onclick={() => (confirmUnsubscribe = true)}
              />
            </GroupedList.Section>
          </div>
        {/if}

        <!-- Tracks -->
        {#if detailError}
          <LoadErrorState
            variant="empty"
            title="Couldn't load tracks"
            detail={detailError}
            onRetry={() => loadDetail(p.id)}
            retrying={loadingDetail}
          />
        {:else if loadingDetail && detail.tracks.length === 0}
          <TrackListSkeleton />
        {:else if detail.tracks.length === 0}
          <EmptyState
            icon={ListMusic}
            title="No tracks found"
            hint="This playlist has no archived tracks listed yet."
            action={{
              label: loadingDetail ? 'Retrying…' : 'Retry',
              icon: RefreshCw,
              disabled: loadingDetail,
              onclick: () => void loadDetail(p.id)
            }}
            secondaryActions={[{ label: 'Back to Discover', icon: Compass, href: '/discover' }]}
          />
        {:else}
          <ul class="md:px-3" aria-label="Songs">
            {#each detail.tracks as track, i (`${i}:${track.spotifyTrackId}`)}
              <li class="md:hover:bg-accent flex items-center gap-3 pl-4 md:rounded-md">
                <span
                  class="text-subheadline text-muted-foreground w-7 shrink-0 text-right tabular-nums md:text-xs"
                >
                  {i + 1}
                </span>
                <!-- The hairline starts at the text, like a UITableView inset separator. -->
                <div
                  class="after:bg-separator relative flex min-h-14 min-w-0 flex-1 items-center gap-3 self-stretch py-2 pr-4 after:absolute after:inset-x-0 after:bottom-0 after:h-(--hairline) md:after:hidden"
                >
                  <div class="min-w-0 flex-1">
                    <div class="text-body truncate md:text-sm">{track.title}</div>
                    <div class="text-subheadline text-muted-foreground truncate md:text-xs">
                      {track.artist}{track.album ? ` · ${track.album}` : ''}
                    </div>
                  </div>
                  <!-- One trailing status glyph at every width, with its word for VoiceOver (and
                       beside it on desktop). On a phone it is the row's last item, after the
                       duration, as on the Spotify playlist page; its slot keeps its width when
                       empty so the durations still line up. -->
                  <span
                    class="flex shrink-0 items-center gap-1.5 max-md:order-last max-md:w-5 max-md:justify-center md:text-xs md:empty:hidden {track.inLibrary
                      ? 'text-primary'
                      : 'text-muted-foreground'}"
                  >
                    {#if track.inLibrary}
                      <CircleCheck class="size-5 md:size-4" aria-hidden="true" />
                      <span class="sr-only md:not-sr-only">In library</span>
                    {:else if track.inWishlist}
                      <Gift class="size-5 md:size-4" aria-hidden="true" />
                      <span class="sr-only md:not-sr-only">Wishlisted</span>
                    {/if}
                  </span>
                  <span
                    class="text-footnote text-muted-foreground w-10 shrink-0 text-right tabular-nums md:w-12 md:text-xs"
                  >
                    {fmtDuration(track.durationMs)}
                  </span>
                </div>
              </li>
            {/each}
          </ul>
        {/if}
      {:else if detailError}
        <LoadErrorState
          variant="empty"
          title="Couldn't load playlist"
          detail={detailError}
          onRetry={() => (playlistParam ? loadDetail(playlistParam) : undefined)}
          retrying={loadingDetail}
          class="py-16"
        />
      {:else}
        <!-- A deep link: nothing to seed the header from until the playlist arrives. -->
        <div
          role="status"
          class="flex flex-col items-center px-4 pt-3 pb-6 md:flex-row md:items-end md:gap-7 md:px-7 md:pt-7"
        >
          <span class="sr-only">Loading playlist…</span>
          <Skeleton class="size-44 rounded-md md:size-40" />
          <div class="mt-4 flex flex-col items-center gap-2 md:items-start">
            <Skeleton class="h-6 w-48" />
            <Skeleton class="h-4 w-32" />
          </div>
        </div>
        <TrackListSkeleton />
      {/if}
    </ScrollArea>
  </div>
{:else}
  <!-- ── Browse ─────────────────────────────────────────────────────────────────────── -->
  <div class="flex min-h-0 flex-1 flex-col">
    <ScrollArea
      bind:viewportRef={gridScroller}
      class="min-h-0 flex-1"
      viewportClass="overscroll-contain"
    >
      <!-- The search asks the server for matching playlists, so the list is whatever it returned. -->
      <PageToolbarV2
        title="Discover"
        meta={gridMeta}
        metaFrom="lg"
        matches={{ shown: playlists.length, total: playlists.length }}
      >
        {#snippet search()}
          <SearchField bind:value={searchQuery} label="Search playlists" />
        {/snippet}
        {#snippet actions()}
          <!-- The layout mounts the add-link dialog for requesters only, so not for the demo. -->
          {#if canRequest && compact}
            <Button
              variant="ghost"
              size="icon"
              aria-label="Add from link"
              onclick={openAddLinkDialog}
            >
              <Link2 />
            </Button>
          {:else if canRequest}
            <Button
              variant="outline"
              size="sm"
              class="h-8 gap-1.5 px-2.5"
              onclick={openAddLinkDialog}
            >
              <Link2 class="size-4" />
              <span class="text-nav-sm">Add from link</span>
            </Button>
          {/if}
        {/snippet}
      </PageToolbarV2>

      {#if playlistsError}
        <LoadErrorState
          variant="empty"
          title="Couldn't load playlists"
          detail={playlistsError}
          onRetry={() => loadPlaylists()}
          retrying={loadingPlaylists}
        />
      {:else if loadingPlaylists}
        <PlaylistGridSkeleton />
      {:else if playlists.length === 0}
        {#if debouncedSearch}
          <EmptyState
            role={null}
            icon={Search}
            title="No playlists match your search"
            hint={
              canRequest
                ? 'Check the spelling, clear the search, or add a playlist from a link.'
                : 'Check the spelling or clear the search.'
            }
            action={{ label: 'Clear search', onclick: clearSearch }}
            secondaryActions={
              canRequest
                ? [{ label: 'Add from link', icon: Link2, onclick: openAddLinkDialog }]
                : []
            }
          />
        {:else}
          <EmptyState
            role={null}
            icon={Compass}
            title="No playlists found"
            hint={
              canRequest
                ? 'Add a playlist from a Spotify or YouTube link, or try loading again.'
                : 'Try loading again.'
            }
            action={
              canRequest
                ? { label: 'Add from link', icon: Link2, onclick: openAddLinkDialog }
                : { label: 'Retry', icon: RefreshCw, onclick: () => void loadPlaylists() }
            }
            secondaryActions={
              canRequest
                ? [{ label: 'Retry', icon: RefreshCw, onclick: () => void loadPlaylists() }]
                : []
            }
          />
        {/if}
      {:else}
        <div
          class="grid grid-cols-2 gap-x-4 gap-y-5 px-4 pt-2 pb-4 sm:grid-cols-3 md:grid-cols-4 md:px-7 md:pt-4 lg:grid-cols-5"
        >
          {#each playlists as playlist (playlist.id)}
            <PlaylistTileCard
              title={playlist.title}
              subtitle={playlistSubtitle(playlist)}
              coverUrl={playlist.coverUrl}
              href={playlistHref(playlist.id)}
              onOpen={rememberGridScroll}
              completed={playlist.subscribed}
              completedLabel="Subscribed"
              onAction={canRequest ? () => subscribe(playlist) : undefined}
              actionAriaLabel="Subscribe to {playlist.title}"
              actionTitle="Subscribe"
              isBusy={busyKeys.has(playlist.id)}
            />
          {/each}
        </div>
        <p class="text-footnote text-muted-foreground px-4 pb-4 md:px-7">
          Spotify's own playlists, snapshotted daily by mackorone's
          <a
            href="https://spotifyplaylistarchive.com/"
            target="_blank"
            rel="noopener noreferrer"
            class="mh-inline-link mh-inline-link-touch"
          >
            Spotify Playlist Archive
          </a>.
        </p>
      {/if}
    </ScrollArea>
  </div>
{/if}

<AlertDialog.Root bind:open={confirmUnsubscribe}>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>
        Unsubscribe from “{detail?.playlist.title ?? 'this playlist'}”?
      </AlertDialog.Title>
      <AlertDialog.Description>
        New tracks stop syncing into your wishlist and its sync history is dropped — subscribing
        again starts over. Tracks it already added stay on the wishlist and in your library.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action
        variant="destructive"
        onclick={() => {
          confirmUnsubscribe = false;
          if (detail) void unsubscribe(detail.playlist);
        }}
      >
        Unsubscribe
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

<style>
  /* The bar's inline title fades in once the hero title has gone under it (Apple Music). */
  .hero-scroller :global([data-mh-navbar] h1) {
    transition: opacity 150ms cubic-bezier(0.23, 1, 0.32, 1);
  }
  .hero-scroller[data-hero-visible] :global([data-mh-navbar] h1) {
    opacity: 0;
  }
</style>
