<script lang="ts">
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import { ChevronDown, Plus, Server } from '@lucide/svelte';
  import * as Sidebar from '#lib/components/ui/sidebar/index.ts';
  import BrandMark from '#lib/components/BrandMark.svelte';
  import FilterChip from '#lib/components/v2/FilterChip.svelte';
  import LibraryEntryV2 from '#lib/components/v2/LibraryEntryV2.svelte';
  import PlaylistNameSheet from '#lib/components/v2/PlaylistNameSheet.svelte';
  import {
    curationLinksFor,
    navGroupsFor,
    resolveNav,
    type CurationLink,
    type NavItem
  } from '#lib/nav.ts';
  import { APP_HOME } from '#lib/app-home.ts';
  import {
    entryHref,
    entryKey,
    libraryFeed,
    toggleFilter,
    type LibraryEntry,
    type LibraryFilter
  } from '#lib/library-feed.ts';
  import { appVersionStore } from '#lib/stores/app-version.svelte.ts';
  import { createLibraryFeed } from '#lib/stores/library-feed.svelte.ts';
  import { inboxBadgeCount } from '#lib/stores/nav-badges.svelte.ts';
  import { chatStore } from '#lib/stores/chat.svelte.ts';
  import { pipelineOverlay } from '#lib/stores/pipeline-overlay.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { storageUsage } from '#lib/stores/storage-usage.svelte.ts';
  import { storageSummary } from '#lib/storage-usage-meta.ts';
  import { cn } from '#lib/utils.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';

  // The desktop sidebar, Spotify's: a few listening destinations on top, Your Library as the
  // scrolling body (pinned Liked Songs and Local Files, then playlists, albums and artists), and
  // the curation machinery folded into one quiet Server & Pipeline control in the footer. The
  // routes, the guard and the Manage pages are unchanged — only where an admin reaches them is.
  //
  // Desktop only. Below md the tab bar and the account sheet carry all of this.
  const sidebar = Sidebar.useSidebar();

  const version = $derived(
    appVersionStore.current ?? (page.data.appVersion as string | null | undefined) ?? null
  );

  const user = $derived(page.data.user);
  const isFriend = $derived(!isAdmin(user));
  const navItems = $derived(navGroupsFor(user).flatMap((g) => g.items));
  const item = (id: string): NavItem | null => navItems.find((i) => i.id === id) ?? null;

  // ── top destinations ──────────────────────────────────────────────────────
  // Home, Discover (if this account can request music), Chats (if it can chat) and Listening.
  const topItems = $derived(
    ['overview', 'discover', 'messages', 'listening']
      .map(item)
      .filter((i): i is NavItem => i !== null)
  );
  const settingsItem = $derived(item('settings'));

  const match = $derived(resolveNav(page.url));
  function itemActive(navItem: NavItem): boolean {
    return match?.item?.id === navItem.id;
  }

  // ── Your Library ──────────────────────────────────────────────────────────
  const feed = createLibraryFeed(() => page.data.user);
  $effect(() => {
    if (!sidebar.isMobile) feed.load();
  });
  const MINI_FILTERS: { id: LibraryFilter; label: string }[] = [
    { id: 'playlists', label: 'Playlists' },
    { id: 'albums', label: 'Albums' },
    { id: 'artists', label: 'Artists' }
  ];
  let filter = $state<LibraryFilter | null>(null);
  const entries = $derived<LibraryEntry[]>([
    ...feed.pinned
      .filter((p) => filter === null || (p.id === 'liked' && filter === 'playlists'))
      .map((pinned) => ({ type: 'pinned' as const, pinned })),
    ...libraryFeed(feed.items, { filter, sort: 'recents' }).map((libraryItem) => ({
      type: 'item' as const,
      item: libraryItem
    }))
  ]);
  const here = $derived(page.url.pathname + page.url.search);
  let newOpen = $state(false);
  async function createPlaylist(name: string) {
    const playlist = await playlistsStore.create(name);
    void goto(`/playlists/${playlist.id}`);
  }

  // ── Server & Pipeline ─────────────────────────────────────────────────────
  const curation = $derived(curationLinksFor(user));
  // Live state has ONE source: the pipeline stream. Admin only — the demo has no stream.
  const indexing = $derived(!isFriend && pipelineOverlay.isAnyRunning);
  const queueRemaining = $derived.by(() => {
    const job = pipelineOverlay.overview?.job;
    if (!indexing || !job) return null;
    return Math.max(0, (job.tracksDiscovered ?? 0) - (job.tracksProcessed ?? 0));
  });
  const inboxBadge = $derived(isFriend ? null : inboxBadgeCount());
  const curationOnPage = $derived(
    match ? ['inbox', 'add', 'manage'].includes(match.group.id) : false
  );
  const SERVER_KEY = 'mh:sidebar-server-open';
  function readServerOpen(): boolean {
    try {
      return typeof localStorage !== 'undefined' && localStorage.getItem(SERVER_KEY) === '1';
    } catch {
      return false;
    }
  }
  let serverOpen = $state(readServerOpen());
  function toggleServer() {
    serverOpen = !serverOpen;
    try {
      localStorage.setItem(SERVER_KEY, serverOpen ? '1' : '0');
    } catch {
      /* not remembered — still toggles for this page load */
    }
  }
  function curationActive(link: CurationLink): boolean {
    if (!match) return false;
    if (link.id === 'pipeline') return match.item?.id === 'pipeline';
    if (link.id === 'manage') return match.group.id === 'manage' && match.item?.id !== 'pipeline';
    return match.group.id === link.id;
  }

  const storage = $derived(storageSummary(storageUsage.snapshot, storageUsage.computing));

  const rowClass = cn(
    'flex min-h-7 w-full items-center gap-2.5 rounded-md px-2 py-1 transition-colors',
    'text-sidebar-foreground hover:bg-sidebar-accent',
    'data-[active=true]:bg-sidebar-accent data-[active=true]:text-primary data-[active=true]:font-medium',
    'focus-visible:ring-sidebar-ring focus-visible:ring-2 focus-visible:outline-hidden'
  );
</script>

{#if !sidebar.isMobile}
  <Sidebar.Root collapsible="offcanvas" variant="floating">
    <Sidebar.Header class="gap-1 px-2 pt-2 pb-1">
      <Sidebar.Menu>
        <Sidebar.MenuItem>
          <Sidebar.MenuButton size="lg" tooltipContent="MusicHoarder">
            {#snippet child({ props })}
              <a {...props} href={APP_HOME}>
                <!-- The one app mark: the same disc as the favicon, the Home Screen icon and the
                     sign-in, invite and error screens. -->
                <BrandMark class="size-[30px]" aria-hidden="true" data-mh-decor="brand" />
                <div data-mh-brand="" class="grid min-w-0 flex-1 text-left leading-tight">
                  <span class="truncate text-sm font-semibold">MusicHoarder</span>
                  <span class="text-muted-foreground truncate text-[11px]">
                    {version ? `v${version} · ` : ''}self-hosted
                  </span>
                </div>
              </a>
            {/snippet}
          </Sidebar.MenuButton>
        </Sidebar.MenuItem>
      </Sidebar.Menu>

      <nav aria-label="Primary" class="flex flex-col">
        {#each topItems as navItem (navItem.id)}
          {@const active = itemActive(navItem)}
          {@const unread =
            navItem.id === 'messages' && chatStore.unreadTotal > 0 ? chatStore.unreadTotal : null}
          <a
            href={navItem.href}
            data-mh-nav-item=""
            data-active={active || undefined}
            aria-current={active ? 'page' : undefined}
            class={rowClass}
          >
            <navItem.icon
              class={cn('size-4 shrink-0', active ? 'text-primary' : 'text-muted-foreground')}
            />
            <span class="text-nav flex-1 truncate"
              >{navItem.id === 'messages' ? 'Chats' : navItem.label}</span
            >
            {#if unread}
              <span class="text-nav-count text-muted-foreground tabular-nums">{unread}</span>
            {/if}
          </a>
        {/each}
      </nav>
    </Sidebar.Header>

    <section aria-labelledby="sidebar-library" class="flex min-h-0 flex-1 flex-col">
      <div class="flex items-center gap-2 px-4 pt-2 pb-1">
        <a
          id="sidebar-library"
          href="/library"
          class="text-nav hover:text-primary focus-visible:ring-sidebar-ring flex-1 truncate rounded-sm font-semibold focus-visible:ring-2 focus-visible:outline-hidden"
          >Your Library</a
        >
        <button
          type="button"
          aria-label="New playlist"
          title="New playlist"
          class="text-muted-foreground hover:text-foreground hover:bg-sidebar-accent focus-visible:ring-sidebar-ring grid size-7 place-items-center rounded-full focus-visible:ring-2 focus-visible:outline-hidden"
          onclick={() => (newOpen = true)}
        >
          <Plus class="size-4" aria-hidden="true" />
        </button>
      </div>
      <div role="group" aria-label="Filter Your Library" class="flex gap-1.5 px-3 pb-1.5">
        {#each MINI_FILTERS as pill (pill.id)}
          <FilterChip
            pressed={filter === pill.id}
            onclick={() => (filter = toggleFilter(filter, pill.id))}
            class="h-7 px-2.5 text-[12px]">{pill.label}</FilterChip
          >
        {/each}
      </div>
      <Sidebar.Content class="no-scrollbar px-1.5 pb-2">
        <ul aria-label="Your Library" class="flex flex-col">
          {#each entries as entry (entryKey(entry))}
            <li><LibraryEntryV2 {entry} dense current={entryHref(entry) === here} /></li>
          {/each}
        </ul>
      </Sidebar.Content>
    </section>

    <Sidebar.Footer class="border-sidebar-border gap-1 border-t px-2 pt-2 pb-2.5">
      {#if curation.length}
        <!-- Server & Pipeline: everything an admin curates, folded behind one quiet control. The
             header keeps the two live signals visible while it is folded. -->
        <div class="flex flex-col">
          <button
            type="button"
            aria-expanded={serverOpen || curationOnPage}
            aria-controls="sidebar-server"
            data-mh-server-toggle=""
            class={cn(rowClass, 'text-left')}
            onclick={toggleServer}
          >
            <Server
              class={cn('size-4 shrink-0', indexing ? 'text-primary' : 'text-muted-foreground')}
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
            {#if inboxBadge}
              <span
                class="grid h-[18px] min-w-[18px] place-items-center rounded-full bg-amber-400/15 px-1.5 text-[11px] font-semibold text-amber-400 tabular-nums"
                aria-label="{inboxBadge} to review">{inboxBadge > 99 ? '99+' : inboxBadge}</span
              >
            {/if}
            <ChevronDown
              class={cn(
                'text-muted-foreground size-3.5 shrink-0 transition-transform duration-150 motion-reduce:transition-none',
                !(serverOpen || curationOnPage) && '-rotate-90'
              )}
              aria-hidden="true"
            />
          </button>
          {#if serverOpen || curationOnPage}
            <div id="sidebar-server" class="flex flex-col pl-3">
              {#each curation as link (link.id)}
                {@const active = curationActive(link)}
                <a
                  href={link.href}
                  data-mh-nav-item=""
                  data-active={active || undefined}
                  aria-current={active ? 'page' : undefined}
                  class={rowClass}
                >
                  <link.icon
                    class={cn('size-4 shrink-0', active ? 'text-primary' : 'text-muted-foreground')}
                  />
                  <span class="text-nav flex-1 truncate">{link.label}</span>
                  {#if link.id === 'inbox' && inboxBadge}
                    <span class="text-nav-count text-muted-foreground tabular-nums"
                      >{inboxBadge}</span
                    >
                  {:else if link.id === 'pipeline' && queueRemaining}
                    <span class="text-nav-count text-muted-foreground tabular-nums"
                      >{queueRemaining.toLocaleString()} active</span
                    >
                  {/if}
                </a>
              {/each}
            </div>
          {/if}
        </div>
      {/if}
      {#if settingsItem}
        {@const settingsActive = itemActive(settingsItem)}
        <a
          href={settingsItem.href}
          data-mh-nav-item=""
          data-active={settingsActive || undefined}
          aria-current={settingsActive ? 'page' : undefined}
          class={rowClass}
        >
          <settingsItem.icon
            class={cn('size-4 shrink-0', settingsActive ? 'text-primary' : 'text-muted-foreground')}
          />
          <span class="text-nav flex-1 truncate">{settingsItem.label}</span>
        </a>
      {/if}
      {#if !isFriend && storage}
        <button
          type="button"
          class="hover:bg-sidebar-accent focus-visible:ring-sidebar-ring flex items-center gap-2.5 rounded-md px-2 py-1 text-left transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
          aria-label="Storage, {storage.label}. Show breakdown"
          title="Storage breakdown"
          onclick={() => (storageUsage.dialogOpen = true)}
        >
          <span
            class="bg-muted flex h-[3px] min-w-0 flex-1 overflow-hidden rounded-full"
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
    </Sidebar.Footer>
  </Sidebar.Root>

  <PlaylistNameSheet
    bind:open={newOpen}
    title="New Playlist"
    actionLabel="Create"
    onsubmit={createPlaylist}
  />
{/if}
