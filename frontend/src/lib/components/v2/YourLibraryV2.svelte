<script lang="ts">
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import {
    ArrowUpDown,
    Check,
    LayoutGrid,
    Library,
    Link,
    List,
    ListPlus,
    Plus,
    Search
  } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import FilterChip from '#lib/components/v2/FilterChip.svelte';
  import LibraryEntryV2 from '#lib/components/v2/LibraryEntryV2.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import PlaylistNameSheet from '#lib/components/v2/PlaylistNameSheet.svelte';
  import { canRequestMusic } from '#lib/auth/capabilities.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import {
    LIBRARY_FILTERS,
    LIBRARY_SORTS,
    entryKey,
    libraryFeed,
    parseSort,
    parseView,
    readPref,
    toggleFilter,
    writePref,
    type LibraryEntry,
    type LibraryFilter,
    type LibrarySort,
    type LibraryView
  } from '#lib/library-feed.ts';
  import { matchesTerms, searchTerms } from '#lib/search/match.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { createLibraryFeed } from '#lib/stores/library-feed.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { cn } from '#lib/utils.ts';

  // Your Library (`/library` with no album, artist or source view open): Spotify's library — Liked
  // Songs and Local Files pinned on top, then playlists, albums and artists in one list. Filter
  // pills narrow it (tapping the active one clears it), Sort reorders it, and the list / grid
  // choice and the sort are remembered on this device. The model is `#lib/library-feed.ts`.
  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);
  const user = $derived(page.data.user);
  const feed = createLibraryFeed(() => page.data.user);
  const canAddFromLink = $derived(canRequestMusic(user));

  $effect(() => {
    feed.load();
  });

  const storage = typeof localStorage === 'undefined' ? undefined : localStorage;
  let filter = $state<LibraryFilter | null>(null);
  let sort = $state<LibrarySort>(parseSort(readPref('sort', storage)));
  let view = $state<LibraryView>(parseView(readPref('view', storage)));
  let query = $state('');
  let searchOpen = $state(false);
  let newOpen = $state(false);

  function setSort(next: LibrarySort) {
    sort = next;
    writePref('sort', next, storage);
  }
  function setView(next: LibraryView) {
    view = next;
    writePref('view', next, storage);
  }

  const sortLabel = $derived(LIBRARY_SORTS.find((s) => s.id === sort)?.label ?? 'Recents');

  // Pinned rows stay on top under the filters that describe them: Liked Songs is a playlist, Local
  // Files is the Local filter itself.
  const terms = $derived(searchTerms(query));
  const pinned = $derived<LibraryEntry[]>(
    feed.pinned
      .filter((p) =>
        filter === null ? true : p.id === 'liked' ? filter === 'playlists' : filter === 'local'
      )
      .filter((p) => terms.length === 0 || matchesTerms(p.searchFields, terms))
      .map((p) => ({ type: 'pinned', pinned: p }))
  );
  const items = $derived(libraryFeed(feed.items, { filter, query, sort }));
  const entries = $derived<LibraryEntry[]>([
    ...pinned,
    ...items.map((item) => ({ type: 'item' as const, item }))
  ]);
  const total = $derived(feed.pinned.length + feed.items.length);

  const loading = $derived(
    (songsStore.isLoading && songsStore.songs.length === 0) ||
      (!playlistsStore.hasLoaded && playlistsStore.isLoading)
  );

  async function createPlaylist(name: string) {
    const playlist = await playlistsStore.create(name);
    void goto(`/playlists/${playlist.id}`);
  }
</script>

{#snippet searchField()}
  <SearchField bind:value={query} label="Search in Your Library" />
{/snippet}

{#snippet actions()}
  {#if compact}
    <Button
      variant="ghost"
      size="icon"
      aria-label={searchOpen ? 'Hide search' : 'Search in Your Library'}
      aria-pressed={searchOpen}
      onclick={() => {
        searchOpen = !searchOpen;
        if (!searchOpen) query = '';
      }}
    >
      <Search />
    </Button>
  {/if}
  {#if canAddFromLink}
    <DropdownMenu.Root>
      <DropdownMenu.Trigger>
        {#snippet child({ props })}
          <Button {...props} variant="ghost" size="icon" aria-label="Create" title="Create">
            <Plus />
          </Button>
        {/snippet}
      </DropdownMenu.Trigger>
      <DropdownMenu.Content align="end" class="w-56">
        <DropdownMenu.Item onSelect={() => (newOpen = true)}>
          <ListPlus /> New playlist
        </DropdownMenu.Item>
        <DropdownMenu.Item onSelect={() => addLinkDialog.open()}>
          <Link /> Add from link
        </DropdownMenu.Item>
      </DropdownMenu.Content>
    </DropdownMenu.Root>
  {:else}
    <Button
      variant="ghost"
      size="icon"
      aria-label="New playlist"
      title="New playlist"
      onclick={() => (newOpen = true)}
    >
      <Plus />
    </Button>
  {/if}
{/snippet}

<div class="flex min-h-0 flex-1 flex-col">
  <ScrollArea class="min-h-0 flex-1">
    {#if compact && !searchOpen}
      <PageToolbarV2
        title="Your Library"
        meta={songsStore.loaded ? `${total.toLocaleString()} items` : null}
        {actions}
      />
    {:else}
      <PageToolbarV2
        title="Your Library"
        meta={songsStore.loaded ? `${total.toLocaleString()} items` : null}
        metaFrom="lg"
        {actions}
        search={searchField}
        matches={{ shown: entries.length, total }}
      />
    {/if}

    <div class="mx-auto flex w-full max-w-[1400px] flex-col pb-6">
      <!-- Filter pills: Spotify's row, one at a time, the active one tapped again to clear. -->
      <div
        role="group"
        aria-label="Filter Your Library"
        data-scroll-x=""
        class="no-scrollbar flex gap-2 overflow-x-auto overflow-y-hidden px-4 py-1.5 md:px-7"
      >
        {#each LIBRARY_FILTERS as pill (pill.id)}
          <FilterChip
            pressed={filter === pill.id}
            onclick={() => (filter = toggleFilter(filter, pill.id))}
          >
            {pill.label}
          </FilterChip>
        {/each}
      </div>

      <div class="flex items-center justify-between gap-2 px-2 pt-1 pb-1 md:px-5">
        <DropdownMenu.Root>
          <DropdownMenu.Trigger>
            {#snippet child({ props })}
              <Button
                {...props}
                variant="ghost"
                size="sm"
                class="text-subheadline gap-1.5 font-medium md:text-[13px]"
                aria-label="Sort by {sortLabel}"
              >
                <ArrowUpDown class="size-4" aria-hidden="true" />
                {sortLabel}
              </Button>
            {/snippet}
          </DropdownMenu.Trigger>
          <DropdownMenu.Content align="start" class="w-52">
            <DropdownMenu.GroupHeading class="text-muted-foreground px-2 py-1 text-xs font-medium">
              Sort by
            </DropdownMenu.GroupHeading>
            {#each LIBRARY_SORTS as option (option.id)}
              <DropdownMenu.Item onSelect={() => setSort(option.id)}>
                <span class="flex-1">{option.label}</span>
                {#if option.id === sort}<Check class="text-primary" aria-hidden="true" />{/if}
              </DropdownMenu.Item>
            {/each}
          </DropdownMenu.Content>
        </DropdownMenu.Root>

        <Button
          variant="ghost"
          size="icon"
          aria-label={view === 'list' ? 'Show as grid' : 'Show as list'}
          title={view === 'list' ? 'Grid' : 'List'}
          onclick={() => setView(view === 'list' ? 'grid' : 'list')}
        >
          {#if view === 'list'}<LayoutGrid />{:else}<List />{/if}
        </Button>
      </div>

      {#if loading && entries.length === 0}
        <p class="text-subheadline text-muted-foreground py-24 text-center">
          Loading your library…
        </p>
      {:else if entries.length === 0}
        <EmptyState
          icon={Library}
          iconClass="size-12 text-muted-foreground-dim"
          title={query.trim() || filter ? 'Nothing matches' : 'Your library is empty'}
          hint={query.trim() || filter
            ? 'Try another filter or search.'
            : 'Albums, artists and playlists you collect show up here.'}
          class="py-16"
        />
      {:else if view === 'grid'}
        <ul
          class="grid grid-cols-2 gap-x-3 gap-y-4 px-3 pt-1 sm:grid-cols-3 md:grid-cols-4 md:px-6 lg:grid-cols-5 xl:grid-cols-6"
          aria-label="Your Library"
        >
          {#each entries as entry (entryKey(entry))}
            <li class="min-w-0"><LibraryEntryV2 {entry} view="grid" /></li>
          {/each}
        </ul>
      {:else}
        <ul class={cn('flex flex-col md:px-5')} aria-label="Your Library">
          {#each entries as entry (entryKey(entry))}
            <li><LibraryEntryV2 {entry} /></li>
          {/each}
        </ul>
      {/if}
    </div>
  </ScrollArea>
</div>

<PlaylistNameSheet
  bind:open={newOpen}
  title="New Playlist"
  actionLabel="Create"
  onsubmit={createPlaylist}
/>
