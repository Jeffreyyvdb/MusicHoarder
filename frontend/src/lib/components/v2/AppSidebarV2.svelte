<script lang="ts">
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import {
    AudioLines,
    ChevronDown,
    Compass,
    Download,
    FolderOpen,
    Heart,
    House,
    Inbox,
    Library,
    Link,
    ListPlus,
    MessageCircle,
    Music2,
    Pin,
    Plus,
    Server,
    SlidersHorizontal,
    Workflow
  } from '@lucide/svelte';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import * as Sidebar from '#lib/components/ui/sidebar/index.ts';
  import BrandMark from '#lib/components/BrandMark.svelte';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import PlaylistCover from '#lib/components/v2/PlaylistCover.svelte';
  import PlaylistNameSheet from '#lib/components/v2/PlaylistNameSheet.svelte';
  import { fetchArtistImages, getArtistImageUrl, type ArtistPortrait } from '#lib/api-client.ts';
  import { isLibraryRoot, navGroupsFor, resolveNav } from '#lib/nav.ts';
  import { APP_HOME } from '#lib/app-home.ts';
  import { canRequestMusic, isAdmin, isDemo } from '#lib/auth/capabilities.ts';
  import {
    queryLibraryItems,
    queryLibraryPinned,
    toggleLibraryFilter,
    type LibraryFilter
  } from '#lib/library-feed.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { appVersionStore } from '#lib/stores/app-version.svelte.ts';
  import { chatStore } from '#lib/stores/chat.svelte.ts';
  import { inboxCounts } from '#lib/stores/nav-badges.svelte.ts';
  import { pipelineOverlay } from '#lib/stores/pipeline-overlay.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { libraryFeedStore } from '#lib/stores/library-feed.svelte.ts';
  import { storageUsage } from '#lib/stores/storage-usage.svelte.ts';
  import { storageSummary } from '#lib/storage-usage-meta.ts';
  import { disclosureProps } from '#lib/disclosure.ts';
  import { cn } from '#lib/utils.ts';

  // Desktop sidebar: consumer-first top navigation, scrollable "Your Library" with mini filters
  // and interleaved recents, and a quiet collapsed-by-default "Server & Pipeline" footer for
  // admins and the demo account.

  const sidebar = Sidebar.useSidebar();

  const user = $derived(page.data.user);
  const admin = $derived(isAdmin(user));
  const demo = $derived(isDemo(user));
  const canAddFromLink = $derived(canRequestMusic(user));
  const navGroups = $derived(navGroupsFor(user));
  const version = $derived(
    appVersionStore.current ?? (page.data.appVersion as string | null | undefined) ?? null
  );

  const canDiscover = $derived(navGroups.some((g) => g.id === 'add'));
  const canChats = $derived(navGroups.some((g) => g.id === 'chats'));
  const showServerFooter = $derived(admin || demo);
  const showRequestsLink = $derived(!showServerFooter && canAddFromLink);

  const settingsItem = $derived(
    navGroups.flatMap((g) => g.items).find((item) => item.id === 'settings') ?? null
  );

  // Warm playlists on desktop so the sidebar's Your Library list has playlists immediately.
  $effect(() => {
    if (sidebar.isMobile) return;
    playlistsStore.revalidate();
  });

  // ── Library inside sidebar ─────────────────────────────────────────────────
  const SIDEBAR_FILTERS: readonly {
    id: Extract<LibraryFilter, 'playlists' | 'albums' | 'artists'>;
    label: string;
  }[] = [
    { id: 'playlists', label: 'Playlists' },
    { id: 'albums', label: 'Albums' },
    { id: 'artists', label: 'Artists' }
  ];

  let libraryFilter = $state<LibraryFilter | null>(null);
  let newPlaylistOpen = $state(false);

  const libraryFeed = $derived(sidebar.isMobile ? null : libraryFeedStore.feedFor(admin));

  const sidebarPinned = $derived(
    libraryFeed ? queryLibraryPinned(libraryFeed.pinned, { filter: libraryFilter, query: '' }) : []
  );
  const sidebarItems = $derived(
    libraryFeed
      ? queryLibraryItems(libraryFeed.items, {
          filter: libraryFilter,
          sort: 'recents',
          query: ''
        })
      : []
  );
  const sidebarTotalCount = $derived(sidebarPinned.length + sidebarItems.length);
  const SIDEBAR_ROW_CAP = 40;
  const visibleRows = $derived(sidebarItems.slice(0, SIDEBAR_ROW_CAP));

  // Bulk-fetch portraits for the artist rows the sidebar shows, not every artist in the library.
  let artistPortraits = $state<ReadonlyMap<string, ArtistPortrait>>(new Map());
  const artistLabelsKey = $derived(
    sidebar.isMobile
      ? ''
      : visibleRows
          .flatMap((item) => (item.kind === 'artist' ? [item.artist.label] : []))
          .join('\u0001')
  );
  $effect(() => {
    const key = artistLabelsKey;
    if (key === '') {
      artistPortraits = new Map();
      return;
    }
    let cancelled = false;
    // eslint-disable-next-line local/no-silent-fetch-catch -- sidebar artist portraits fall back to album art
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

  async function createPlaylist(name: string) {
    const playlist = await playlistsStore.create(name);
    void goto(`/playlists/${playlist.id}`);
  }

  // ── Top nav & route matching ───────────────────────────────────────────────
  const match = $derived(resolveNav(page.url));
  const homeActive = $derived(match?.item?.id === 'overview');
  const discoverActive = $derived(match?.item?.id === 'discover');
  const chatsActive = $derived(match?.group.id === 'chats');
  const listeningActive = $derived(match?.item?.id === 'listening');
  const inboxActive = $derived(match?.group.id === 'inbox');
  const pipelineActive = $derived(match?.item?.id === 'pipeline');
  const addActive = $derived(match?.group.id === 'add' && match?.item?.id !== 'discover');
  const manageActive = $derived(
    match?.group.id === 'manage' && match?.item?.id !== 'pipeline' && match?.item?.id !== 'settings'
  );
  const currentUrlKey = $derived(`${page.url.pathname}${page.url.search}`);
  const isLibraryRootActive = $derived(isLibraryRoot(page.url));

  function isHrefActive(href: string): boolean {
    if (href.includes('?')) return currentUrlKey === href;
    return page.url.pathname === href || page.url.pathname.startsWith(`${href}/`);
  }

  // ── Server & Pipeline footer (collapsed by default) ────────────────────────
  let { serverOpen = $bindable(false) }: { serverOpen?: boolean } = $props();

  const storage = $derived(storageSummary(storageUsage.snapshot, storageUsage.computing));
  const indexing = $derived(admin && pipelineOverlay.isAnyRunning);
  const inbox = $derived(inboxCounts());
  const inboxPending = $derived(showServerFooter ? (inbox.total ?? 0) : 0);

  const isServerRouteActive = $derived(
    match !== null &&
      (match.group.id === 'inbox' ||
        match.group.id === 'manage' ||
        (match.group.id === 'add' && match.item?.id !== 'discover')) &&
      match.item?.id !== 'settings'
  );

  const unreadChats = $derived(chatStore.unreadTotal > 0 ? chatStore.unreadTotal : null);

  // ── scroll edge fade ───────────────────────────────────────────────────────
  let contentEl = $state<HTMLElement | null>(null);
  let moreBelow = $state(false);
  function measureEdge() {
    const el = contentEl;
    moreBelow = el ? el.scrollTop + el.clientHeight < el.scrollHeight - 1 : false;
  }
  $effect(() => {
    const el = contentEl;
    if (!el) return;
    const ro = new ResizeObserver(measureEdge);
    ro.observe(el);
    for (const child of el.children) ro.observe(child);
    el.addEventListener('scroll', measureEdge, { passive: true });
    return () => {
      ro.disconnect();
      el.removeEventListener('scroll', measureEdge);
    };
  });
  $effect(() => {
    if (sidebar.isMobile) return;
    void libraryFilter;
    void sidebarTotalCount;
    requestAnimationFrame(measureEdge);
  });
</script>

{#if !sidebar.isMobile}
  <Sidebar.Root collapsible="offcanvas" variant="floating">
    <!-- Brand mark -> APP_HOME (/overview) for everyone -->
    <Sidebar.Header class="gap-1 px-2 pt-2 pb-1">
      <Sidebar.Menu>
        <Sidebar.MenuItem>
          <Sidebar.MenuButton size="lg" tooltipContent="MusicHoarder">
            {#snippet child({ props })}
              <a {...props} href={APP_HOME}>
                <BrandMark class="size-[30px]" aria-hidden="true" data-mh-decor="brand" />
                <div data-mh-brand="" class="grid min-w-0 flex-1 text-left leading-tight">
                  <span class="truncate text-sm font-semibold">MusicHoarder</span>
                  <span class="text-muted-foreground text-nav-xs truncate">
                    {version ? `v${version} · ` : ''}self-hosted
                  </span>
                </div>
              </a>
            {/snippet}
          </Sidebar.MenuButton>
        </Sidebar.MenuItem>
      </Sidebar.Menu>

      <!-- Top navigation: Home, Discover, Chats, Listening -->
      <nav aria-label="Primary" class="flex flex-col gap-0.5 pt-1">
        <a
          href={APP_HOME}
          data-mh-nav-item=""
          data-active={homeActive || undefined}
          aria-current={homeActive ? 'page' : undefined}
          class={cn(
            'flex min-h-8 w-full items-center gap-2.5 rounded-md px-2 py-1 transition-colors',
            'text-sidebar-foreground hover:bg-sidebar-accent',
            'data-[active=true]:bg-sidebar-accent data-[active=true]:text-primary data-[active=true]:font-medium',
            'focus-visible:ring-sidebar-ring focus-visible:ring-2 focus-visible:outline-hidden'
          )}
        >
          <House
            class={cn('size-4 shrink-0', homeActive ? 'text-primary' : 'text-muted-foreground')}
            aria-hidden="true"
          />
          <span class="text-nav flex-1 truncate">Home</span>
        </a>

        {#if canDiscover}
          <a
            href="/discover"
            data-mh-nav-item=""
            data-active={discoverActive || undefined}
            aria-current={discoverActive ? 'page' : undefined}
            class={cn(
              'flex min-h-8 w-full items-center gap-2.5 rounded-md px-2 py-1 transition-colors',
              'text-sidebar-foreground hover:bg-sidebar-accent',
              'data-[active=true]:bg-sidebar-accent data-[active=true]:text-primary data-[active=true]:font-medium',
              'focus-visible:ring-sidebar-ring focus-visible:ring-2 focus-visible:outline-hidden'
            )}
          >
            <Compass
              class={cn(
                'size-4 shrink-0',
                discoverActive ? 'text-primary' : 'text-muted-foreground'
              )}
              aria-hidden="true"
            />
            <span class="text-nav flex-1 truncate">Discover</span>
          </a>
        {/if}

        {#if canChats}
          <a
            href="/chats"
            data-mh-nav-item=""
            data-active={chatsActive || undefined}
            aria-current={chatsActive ? 'page' : undefined}
            class={cn(
              'flex min-h-8 w-full items-center gap-2.5 rounded-md px-2 py-1 transition-colors',
              'text-sidebar-foreground hover:bg-sidebar-accent',
              'data-[active=true]:bg-sidebar-accent data-[active=true]:text-primary data-[active=true]:font-medium',
              'focus-visible:ring-sidebar-ring focus-visible:ring-2 focus-visible:outline-hidden'
            )}
          >
            <MessageCircle
              class={cn('size-4 shrink-0', chatsActive ? 'text-primary' : 'text-muted-foreground')}
              aria-hidden="true"
            />
            <span class="text-nav flex-1 truncate">Chats</span>
            {#if unreadChats != null}
              <span
                class="bg-primary text-primary-foreground text-nav-badge rounded-full px-1.5 py-px font-semibold tabular-nums"
              >
                {unreadChats > 99 ? '99+' : unreadChats}
              </span>
            {/if}
          </a>
        {/if}

        <a
          href="/listening"
          data-mh-nav-item=""
          data-active={listeningActive || undefined}
          aria-current={listeningActive ? 'page' : undefined}
          class={cn(
            'flex min-h-8 w-full items-center gap-2.5 rounded-md px-2 py-1 transition-colors',
            'text-sidebar-foreground hover:bg-sidebar-accent',
            'data-[active=true]:bg-sidebar-accent data-[active=true]:text-primary data-[active=true]:font-medium',
            'focus-visible:ring-sidebar-ring focus-visible:ring-2 focus-visible:outline-hidden'
          )}
        >
          <AudioLines
            class={cn(
              'size-4 shrink-0',
              listeningActive ? 'text-primary' : 'text-muted-foreground'
            )}
            aria-hidden="true"
          />
          <span class="text-nav flex-1 truncate">Listening</span>
        </a>
      </nav>

      <!-- Your Library header + mini filter pills -->
      <div class="border-sidebar-border mt-1.5 flex flex-col gap-1.5 border-t pt-2">
        <div class="flex items-center justify-between gap-1 px-1">
          <a
            href="/library"
            data-active={isLibraryRootActive || undefined}
            aria-current={isLibraryRootActive ? 'page' : undefined}
            class={cn(
              'text-muted-foreground hover:text-foreground focus-visible:ring-sidebar-ring flex min-h-6 min-w-0 flex-1 items-center gap-2 rounded-md px-1 py-1 text-xs font-semibold transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
              isLibraryRootActive && 'text-primary'
            )}
          >
            <Library class="size-4 shrink-0" aria-hidden="true" />
            <span class="truncate">Your Library</span>
          </a>

          {#if canAddFromLink}
            <DropdownMenu.Root>
              <DropdownMenu.Trigger>
                {#snippet child({ props })}
                  <button
                    {...props}
                    type="button"
                    aria-label="Create playlist or add music"
                    title="Create playlist or add music"
                    class="text-muted-foreground hover:bg-sidebar-accent hover:text-foreground focus-visible:ring-sidebar-ring grid size-6 shrink-0 place-items-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
                  >
                    <Plus class="size-4" aria-hidden="true" />
                  </button>
                {/snippet}
              </DropdownMenu.Trigger>
              <DropdownMenu.Content align="end" class="w-48">
                <DropdownMenu.Item onSelect={() => (newPlaylistOpen = true)}>
                  <ListPlus /> New playlist
                </DropdownMenu.Item>
                <DropdownMenu.Item onSelect={() => addLinkDialog.open()}>
                  <Link /> Add from link
                </DropdownMenu.Item>
              </DropdownMenu.Content>
            </DropdownMenu.Root>
          {:else if !demo}
            <button
              type="button"
              aria-label="New playlist"
              title="New playlist"
              onclick={() => (newPlaylistOpen = true)}
              class="text-muted-foreground hover:bg-sidebar-accent hover:text-foreground focus-visible:ring-sidebar-ring grid size-6 shrink-0 place-items-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
            >
              <Plus class="size-4" aria-hidden="true" />
            </button>
          {/if}
        </div>

        <div class="flex items-center gap-1 px-1">
          {#each SIDEBAR_FILTERS as pill (pill.id)}
            {@const active = libraryFilter === pill.id}
            <button
              type="button"
              aria-pressed={active}
              onclick={() => (libraryFilter = toggleLibraryFilter(libraryFilter, pill.id))}
              class={cn(
                'focus-visible:ring-sidebar-ring text-nav-xs inline-flex min-h-6 min-w-6 items-center justify-center rounded-full px-2.5 py-0.5 font-medium transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
                active
                  ? 'bg-primary text-primary-foreground font-semibold'
                  : 'bg-secondary text-foreground hover:bg-secondary-hover'
              )}
            >
              {pill.label}
            </button>
          {/each}
        </div>
      </div>
    </Sidebar.Header>

    <!-- Main scrollable body: Your Library (pinned Liked Songs & Local Files + interleaved recents) -->
    <Sidebar.Content
      bind:ref={contentEl}
      data-more-below={moreBelow || undefined}
      class="px-2 py-1 data-[more-below]:[mask-image:linear-gradient(to_bottom,#000_calc(100%-28px),transparent)]"
    >
      <nav aria-label="Your Library" class="flex flex-col gap-0.5">
        {#each sidebarPinned as item (item.id)}
          {@const active = isHrefActive(item.href)}
          <a
            href={item.href}
            data-active={active || undefined}
            aria-current={active ? 'page' : undefined}
            class={cn(
              'hover:bg-sidebar-accent focus-visible:ring-sidebar-ring flex items-center gap-2.5 rounded-md px-1.5 py-1.5 transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
              active && 'bg-sidebar-accent'
            )}
          >
            {#if item.kind === 'pinned-liked'}
              <span
                aria-hidden="true"
                class="grid size-9 shrink-0 place-items-center rounded-[5px] bg-linear-to-br from-emerald-400 via-[#2fbd55] to-emerald-900 text-white"
              >
                <Heart class="size-4" fill="currentColor" />
              </span>
            {:else}
              <span
                aria-hidden="true"
                class="border-border relative grid size-9 shrink-0 place-items-center rounded-[5px] border bg-linear-to-br from-zinc-700 via-zinc-800 to-zinc-950 text-[#2fbd55]"
              >
                <FolderOpen class="size-4" />
                {#if item.needsReviewCount > 0}
                  <span class="bg-warning absolute -top-0.5 -right-0.5 size-2 rounded-full"></span>
                {/if}
              </span>
            {/if}
            <div class="min-w-0 flex-1">
              <p class={cn('text-nav truncate font-medium', active && 'text-primary')}>
                {item.title}
              </p>
              <p class="text-muted-foreground text-nav-xs flex items-center gap-1 truncate">
                <Pin class="text-primary size-2.5 shrink-0 -rotate-45" aria-hidden="true" />
                <span class="truncate">{item.subtitle}</span>
              </p>
            </div>
            {#if item.kind === 'pinned-local' && item.needsReviewCount > 0}
              <span
                class="bg-warning/15 text-warning-text text-nav-badge shrink-0 rounded-full px-1.5 py-px font-semibold tabular-nums"
              >
                {item.needsReviewCount}
              </span>
            {/if}
          </a>
        {/each}

        {#each visibleRows as item (item.id)}
          {@const active = isHrefActive(item.href)}
          <a
            href={item.href}
            data-active={active || undefined}
            aria-current={active ? 'page' : undefined}
            class={cn(
              'hover:bg-sidebar-accent focus-visible:ring-sidebar-ring flex items-center gap-2.5 rounded-md px-1.5 py-1.5 transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
              active && 'bg-sidebar-accent'
            )}
          >
            {#if item.kind === 'playlist'}
              <PlaylistCover playlist={item.playlist} size={36} corner={5} dprCap={2} />
            {:else if item.kind === 'spotify-liked'}
              <span
                aria-hidden="true"
                class="grid size-9 shrink-0 place-items-center rounded-[5px] bg-linear-to-br from-teal-500 via-emerald-600 to-emerald-950 text-white"
              >
                <Music2 class="size-4" />
              </span>
            {:else if item.kind === 'album'}
              <Cover
                artist={item.album.artist}
                title={item.album.title}
                coverUrl={item.album.coverUrl}
                size={36}
                corner={5}
                dprCap={2}
                class="shrink-0"
              />
            {:else if item.kind === 'downloaded-songs'}
              <span
                aria-hidden="true"
                class="bg-primary/15 text-primary grid size-9 shrink-0 place-items-center rounded-[5px]"
              >
                <Download class="size-4" />
              </span>
            {:else}
              <Cover
                artist={item.artist.coverArtist}
                title={item.artist.coverTitle}
                coverUrl={artistPortraitFor(item.artist.label)}
                fallbackUrl={item.artist.coverUrl}
                size={36}
                corner={18}
                dprCap={2}
                class="shrink-0 rounded-full!"
              />
            {/if}
            <div class="min-w-0 flex-1">
              <p class={cn('text-nav truncate font-medium', active && 'text-primary')}>
                {item.title}
              </p>
              <p class="text-muted-foreground text-nav-xs truncate">{item.subtitle}</p>
            </div>
          </a>
        {/each}
      </nav>
    </Sidebar.Content>

    <!-- Footer: Collapsed Server & Pipeline control (Admin/Demo) + Storage + Settings -->
    {#if showServerFooter || showRequestsLink || settingsItem}
      <Sidebar.Footer class="border-sidebar-border gap-1.5 border-t px-2 pt-2 pb-2.5">
        {#if showServerFooter}
          <div class="flex flex-col gap-0.5">
            <button
              type="button"
              data-mh-server-footer-toggle=""
              {...disclosureProps(serverOpen, 'sidebar-server-menu')}
              onclick={() => (serverOpen = !serverOpen)}
              class={cn(
                'flex min-h-7 w-full items-center gap-2 rounded-md px-2 py-1 text-left transition-colors',
                'text-sidebar-foreground hover:bg-sidebar-accent',
                isServerRouteActive && !serverOpen && 'bg-sidebar-accent text-primary font-medium',
                'focus-visible:ring-sidebar-ring focus-visible:ring-2 focus-visible:outline-hidden'
              )}
            >
              <Server
                class={cn(
                  'size-4 shrink-0',
                  isServerRouteActive || indexing ? 'text-primary' : 'text-muted-foreground'
                )}
                aria-hidden="true"
              />
              <span class="text-nav flex-1 truncate">Server &amp; Pipeline</span>
              {#if indexing}
                <span
                  class="bg-primary mh-v2-pulse size-[7px] shrink-0 rounded-full"
                  aria-hidden="true"
                ></span>
                <span class="sr-only">pipeline running</span>
              {/if}
              {#if inboxPending > 0}
                <span
                  class="bg-warning/15 text-warning-text text-nav-badge shrink-0 rounded-full px-1.5 py-px font-semibold tabular-nums"
                >
                  {inboxPending > 99 ? '99+' : inboxPending.toLocaleString()}
                </span>
              {/if}
              <ChevronDown
                class={cn(
                  'text-muted-foreground size-3.5 shrink-0 transition-transform duration-150 motion-reduce:transition-none',
                  serverOpen && 'rotate-180'
                )}
                aria-hidden="true"
              />
            </button>

            {#if serverOpen}
              <div id="sidebar-server-menu" class="flex flex-col gap-0.5 pt-0.5 pl-2">
                <a
                  href="/inbox"
                  data-mh-nav-item=""
                  data-active={inboxActive || undefined}
                  aria-current={inboxActive ? 'page' : undefined}
                  class={cn(
                    'flex min-h-[26px] w-full items-center gap-2 rounded-md px-2 py-0.5 transition-colors',
                    'text-sidebar-foreground hover:bg-sidebar-accent',
                    'data-[active=true]:bg-sidebar-accent data-[active=true]:text-primary data-[active=true]:font-medium',
                    'focus-visible:ring-sidebar-ring focus-visible:ring-2 focus-visible:outline-hidden'
                  )}
                >
                  <Inbox
                    class={cn(
                      'size-3.5 shrink-0',
                      inboxActive ? 'text-primary' : 'text-muted-foreground'
                    )}
                    aria-hidden="true"
                  />
                  <span class="text-nav flex-1 truncate">Review Inbox</span>
                  {#if inboxPending > 0}
                    <span class="text-warning-text text-nav-count font-medium tabular-nums">
                      {inboxPending.toLocaleString()}
                    </span>
                  {/if}
                </a>

                <a
                  href="/pipeline"
                  data-mh-nav-item=""
                  data-active={pipelineActive || undefined}
                  aria-current={pipelineActive ? 'page' : undefined}
                  class={cn(
                    'flex min-h-[26px] w-full items-center gap-2 rounded-md px-2 py-0.5 transition-colors',
                    'text-sidebar-foreground hover:bg-sidebar-accent',
                    'data-[active=true]:bg-sidebar-accent data-[active=true]:text-primary data-[active=true]:font-medium',
                    'focus-visible:ring-sidebar-ring focus-visible:ring-2 focus-visible:outline-hidden'
                  )}
                >
                  <Workflow
                    class={cn(
                      'size-3.5 shrink-0',
                      pipelineActive || indexing ? 'text-primary' : 'text-muted-foreground'
                    )}
                    aria-hidden="true"
                  />
                  <span class="text-nav flex-1 truncate">Pipeline</span>
                  {#if indexing}
                    <span
                      class="bg-primary mh-v2-pulse size-1.5 shrink-0 rounded-full"
                      aria-hidden="true"
                    ></span>
                  {/if}
                </a>

                <a
                  href="/add"
                  data-mh-nav-item=""
                  data-active={addActive || undefined}
                  aria-current={addActive ? 'page' : undefined}
                  class={cn(
                    'flex min-h-[26px] w-full items-center gap-2 rounded-md px-2 py-0.5 transition-colors',
                    'text-sidebar-foreground hover:bg-sidebar-accent',
                    'data-[active=true]:bg-sidebar-accent data-[active=true]:text-primary data-[active=true]:font-medium',
                    'focus-visible:ring-sidebar-ring focus-visible:ring-2 focus-visible:outline-hidden'
                  )}
                >
                  <Download
                    class={cn(
                      'size-3.5 shrink-0',
                      addActive ? 'text-primary' : 'text-muted-foreground'
                    )}
                    aria-hidden="true"
                  />
                  <span class="text-nav flex-1 truncate">Add &amp; Sources</span>
                </a>

                <a
                  href="/manage"
                  data-mh-nav-item=""
                  data-active={manageActive || undefined}
                  aria-current={manageActive ? 'page' : undefined}
                  class={cn(
                    'flex min-h-[26px] w-full items-center gap-2 rounded-md px-2 py-0.5 transition-colors',
                    'text-sidebar-foreground hover:bg-sidebar-accent',
                    'data-[active=true]:bg-sidebar-accent data-[active=true]:text-primary data-[active=true]:font-medium',
                    'focus-visible:ring-sidebar-ring focus-visible:ring-2 focus-visible:outline-hidden'
                  )}
                >
                  <SlidersHorizontal
                    class={cn(
                      'size-3.5 shrink-0',
                      manageActive ? 'text-primary' : 'text-muted-foreground'
                    )}
                    aria-hidden="true"
                  />
                  <span class="text-nav flex-1 truncate">Manage</span>
                </a>
              </div>
            {/if}
          </div>
        {/if}

        {#if showRequestsLink}
          <a
            href="/add"
            data-mh-nav-item=""
            data-active={addActive || undefined}
            aria-current={addActive ? 'page' : undefined}
            class={cn(
              'flex min-h-7 w-full items-center gap-2 rounded-md px-2 py-1 transition-colors',
              'text-sidebar-foreground hover:bg-sidebar-accent',
              'data-[active=true]:bg-sidebar-accent data-[active=true]:text-primary data-[active=true]:font-medium',
              'focus-visible:ring-sidebar-ring focus-visible:ring-2 focus-visible:outline-hidden'
            )}
          >
            <Download
              class={cn('size-4 shrink-0', addActive ? 'text-primary' : 'text-muted-foreground')}
              aria-hidden="true"
            />
            <span class="text-nav flex-1 truncate">Add &amp; Sources</span>
          </a>
        {/if}

        {#if admin && storage}
          <button
            type="button"
            class="hover:bg-sidebar-accent focus-visible:ring-sidebar-ring flex min-h-6 items-center gap-2.5 rounded-md px-2 py-1 text-left transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
            aria-label="Storage, {storage.label}. Show breakdown"
            title="Storage breakdown"
            onclick={() => (storageUsage.dialogOpen = true)}
          >
            <span
              class="bg-muted border-control-border flex h-1.5 min-w-0 flex-1 overflow-hidden rounded-full border"
              aria-hidden="true"
            >
              {#each storage.segments as segment (segment.key)}
                <span
                  class="{segment.color} h-full transition-[width] duration-300"
                  style="width: {segment.pct}%;"
                ></span>
              {/each}
            </span>
            <span class="text-foreground text-nav-count shrink-0 whitespace-nowrap tabular-nums"
              >{storage.label}</span
            >
          </button>
        {/if}

        {#if settingsItem}
          {@const settingsActive = match?.item?.id === 'settings'}
          <a
            href={settingsItem.href}
            data-mh-nav-item=""
            data-active={settingsActive || undefined}
            aria-current={settingsActive ? 'page' : undefined}
            class={cn(
              'flex min-h-7 w-full items-center gap-2 rounded-md px-2 py-1 transition-colors',
              'text-sidebar-foreground hover:bg-sidebar-accent',
              'data-[active=true]:bg-sidebar-accent data-[active=true]:text-primary data-[active=true]:font-medium',
              'focus-visible:ring-sidebar-ring focus-visible:ring-2 focus-visible:outline-hidden'
            )}
          >
            <settingsItem.icon
              class={cn(
                'size-4 shrink-0',
                settingsActive ? 'text-primary' : 'text-muted-foreground'
              )}
            />
            <span class="text-nav flex-1 truncate">{settingsItem.label}</span>
          </a>
        {/if}
      </Sidebar.Footer>
    {/if}
  </Sidebar.Root>

  <PlaylistNameSheet
    bind:open={newPlaylistOpen}
    title="New Playlist"
    actionLabel="Create"
    onsubmit={createPlaylist}
  />
{/if}
