<script lang="ts">
  import { goto } from '$app/navigation';
  import { FileUp, ListVideo, Loader2, Plus, Search, Sparkles } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import OfflineSongsCard from './OfflineSongsCard.svelte';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import PlaylistCover from '#lib/components/v2/PlaylistCover.svelte';
  import PlaylistNameSheet from '#lib/components/v2/PlaylistNameSheet.svelte';
  import SmartPlaylistBuilderSheet from '#lib/components/v2/SmartPlaylistBuilderSheet.svelte';
  import type { LibraryPlaylist, SmartPlaylistRules } from '#lib/api/playlists.ts';
  import { isSmart, isSynced, playlistSubtitle } from '#lib/playlists.ts';
  import { importListDialog } from '#lib/stores/import-list-dialog.svelte.ts';
  import { filterRowsBySearch, type SearchEntry } from '#lib/search/match.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { useSearchStatusAnnouncer } from '#lib/hooks/search-status-announcer.svelte.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { offersMusicSources } from '#lib/native/ios-limits.ts';

  // Listen → Playlists: the ones made here first, then the ones that follow a playlist collected
  // from Spotify, Deezer or YouTube (under Add). Cards like the Albums grid; a card opens the
  // playlist's page. The library is loaded too, for the covers (a playlist is song ids).
  $effect(() => {
    playlistsStore.revalidate();
    songsStore.revalidate();
  });

  const offlineCount = $derived(
    downloadsStore.available
      ? downloadsStore.readySongIds.filter((id) => songsStore.songsById.has(id)).length
      : 0
  );
  const isInitialLoading = $derived(playlistsStore.isLoading && !playlistsStore.hasLoaded);
  $effect(() => {
    if (isInitialLoading) {
      liveAnnouncer.announce('Loading playlists…', {
        politeness: 'polite',
        channel: 'playlists-loading'
      });
    }
  });

  const online = $derived(offlineStore.canMutate);
  let query = $state('');
  let newOpen = $state(false);
  let smartOpen = $state(false);
  const importName = $derived(offersMusicSources() ? 'Import list' : 'Import M3U');

  const playlistSearchCache = new WeakMap<LibraryPlaylist, SearchEntry<LibraryPlaylist>>();
  const matching = $derived(
    filterRowsBySearch(playlistsStore.playlists, query, (p) => [p.name], playlistSearchCache)
  );
  const smart = $derived(matching.filter(isSmart));
  const own = $derived(matching.filter((p) => !isSynced(p) && !isSmart(p)));
  const synced = $derived(matching.filter(isSynced));
  const showOffline = $derived(
    offlineCount > 0 && 'offline songs'.includes(query.trim().toLowerCase())
  );
  const hasMultipleSections = $derived(
    Number(smart.length > 0) + Number(own.length > 0 || showOffline) + Number(synced.length > 0) > 1
  );
  const total = $derived(playlistsStore.playlists.length + Number(offlineCount > 0));

  useSearchStatusAnnouncer({
    channel: 'playlists-search',
    query: () => query,
    shown: () => matching.length + Number(showOffline),
    total: () => total,
    singular: 'playlist',
    plural: 'playlists',
    loading: () => isInitialLoading,
    error: () => Boolean(playlistsStore.error && !playlistsStore.hasLoaded)
  });
  const meta = $derived(
    !playlistsStore.hasLoaded
      ? playlistsStore.error
        ? undefined
        : null
      : `${total} ${total === 1 ? 'playlist' : 'playlists'}`
  );

  async function createPlaylist(name: string) {
    const playlist = await playlistsStore.create(name);
    void goto(`/playlists/${playlist.id}`);
  }

  async function createSmartPlaylist(name: string, rules: SmartPlaylistRules) {
    const playlist = await playlistsStore.createSmart(name, rules);
    void goto(`/playlists/${playlist.id}`);
  }
</script>

{#snippet searchField()}
  <SearchField bind:value={query} label="Search playlists" />
{/snippet}

{#snippet grid(list: LibraryPlaylist[], offline = false)}
  <div
    class="grid grid-cols-2 gap-x-4 gap-y-5 md:grid-cols-4 md:gap-x-5 md:gap-y-6 lg:grid-cols-5 xl:grid-cols-6"
  >
    {#if offline}<OfflineSongsCard count={offlineCount} />{/if}
    {#each list as playlist (playlist.id)}
      <a
        href="/playlists/{playlist.id}"
        class="group focus-visible:ring-ring rounded-lg p-1 transition-transform hover:-translate-y-0.5 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97]"
        aria-label="Open playlist {playlist.name}"
      >
        <div class="flex flex-col gap-2">
          <PlaylistCover
            {playlist}
            class="aspect-square h-auto! w-full! shadow-[0_2px_10px_rgba(0,0,0,0.12)] dark:shadow-[0_4px_14px_rgba(0,0,0,0.5)]"
          />
          <div class="min-w-0 px-0.5">
            <p
              class="text-subheadline md:text-nav-sm truncate font-semibold md:leading-snug md:font-medium"
            >
              {playlist.name}
            </p>
            <p class="text-footnote text-muted-foreground truncate md:text-[0.71875rem]">
              {playlistSubtitle(playlist)}
            </p>
          </div>
        </div>
      </a>
    {/each}
  </div>
{/snippet}

<ScrollArea class="min-h-0 flex-1">
  <PageToolbarV2
    title="Playlists"
    {meta}
    metaFrom="lg"
    search={playlistsStore.error && !playlistsStore.hasLoaded ? undefined : searchField}
    matches={{ shown: matching.length + Number(showOffline), total }}
  >
    {#snippet actions()}
      <Button
        variant="outline"
        size="sm"
        disabled={!online}
        aria-label={online ? 'New Smart Playlist' : 'New Smart Playlist — Requires connection'}
        title={online ? 'New Smart Playlist' : 'Requires connection'}
        onclick={() => (smartOpen = true)}
        class="gap-1.5"
      >
        <Sparkles class="size-4" aria-hidden="true" />
        <span class="hidden sm:inline">New Smart Playlist</span>
      </Button>
      <Button
        variant="outline"
        size="sm"
        disabled={!online}
        aria-label={online ? importName : `${importName} — Requires connection`}
        title={online ? importName : 'Requires connection'}
        onclick={() => importListDialog.open()}
        class="gap-1.5"
      >
        <FileUp class="size-4" aria-hidden="true" />
        <span class="hidden sm:inline">{importName}</span>
      </Button>
      <Button
        variant="ghost"
        size="icon"
        disabled={!online}
        aria-label={online ? 'New playlist' : 'New playlist — Requires connection'}
        title={online ? 'New playlist' : 'Requires connection'}
        onclick={() => (newOpen = true)}
      >
        <Plus />
      </Button>
    {/snippet}
  </PageToolbarV2>

  <div class="flex flex-col gap-7 px-3 pt-2 pb-6 md:px-6">
    {#if isInitialLoading}
      <p
        role="status"
        class="text-subheadline text-muted-foreground flex items-center justify-center gap-2 py-16"
      >
        <Loader2 class="size-4 animate-spin" aria-hidden="true" /> Loading playlists…
      </p>
    {:else if playlistsStore.error && !playlistsStore.hasLoaded}
      <LoadErrorState
        variant="empty"
        title="Couldn't load playlists"
        detail={playlistsStore.error}
        retrying={playlistsStore.isLoading}
        announceChannel="playlists-load-error"
        onRetry={() => playlistsStore.load()}
      />
    {:else if total === 0}
      <EmptyState
        icon={ListVideo}
        title="No playlists yet"
        hint={online
          ? offersMusicSources()
            ? 'Make one here, import a list, or pick Add to playlist… from any track’s ⋯ menu. Spotify, Deezer and YouTube playlists you collect under Add show up here too.'
            : 'Make one here, import an .m3u or .m3u8 file, or pick Add to playlist… from any track’s ⋯ menu.'
          : 'Creating or importing playlists requires a connection.'}
        action={{
          label: 'New Playlist',
          disabled: !online,
          title: online ? undefined : 'Requires connection',
          ariaLabel: online ? undefined : 'New Playlist — Requires connection',
          onclick: () => (newOpen = true)
        }}
        secondaryActions={[
          {
            label: 'New Smart Playlist',
            icon: Sparkles,
            disabled: !online,
            title: online ? undefined : 'Requires connection',
            ariaLabel: online ? undefined : 'New Smart Playlist — Requires connection',
            onclick: () => (smartOpen = true)
          },
          {
            label: importName,
            icon: FileUp,
            disabled: !online,
            title: online ? undefined : 'Requires connection',
            ariaLabel: online ? undefined : `${importName} — Requires connection`,
            onclick: () => importListDialog.open()
          }
        ]}
      />
    {:else if matching.length === 0 && !showOffline}
      <EmptyState
        role={null}
        icon={Search}
        title={`No results for “${query.trim()}”`}
        action={{ label: 'Clear search', onclick: () => (query = '') }}
      />
    {:else}
      {#if smart.length > 0}
        <section aria-labelledby="playlists-smart">
          <h2 id="playlists-smart" class="text-title-2 mb-0.5 px-1 md:text-lg">Smart</h2>
          <p class="text-footnote text-muted-foreground mb-2 px-1 md:text-xs">
            Rule-based playlists that update automatically as your library grows.
          </p>
          {@render grid(smart)}
        </section>
      {/if}
      {#if own.length > 0 || showOffline}
        <section aria-labelledby={hasMultipleSections ? 'playlists-own' : undefined}>
          {#if hasMultipleSections}
            <h2 id="playlists-own" class="text-title-2 mb-2 px-1 md:text-lg">Made here</h2>
          {/if}
          {@render grid(own, showOffline)}
        </section>
      {/if}
      {#if synced.length > 0}
        <section aria-labelledby="playlists-synced">
          <h2 id="playlists-synced" class="text-title-2 mb-0.5 px-1 md:text-lg">Synced</h2>
          <p class="text-footnote text-muted-foreground mb-2 px-1 md:text-xs">
            Collected from Spotify, Deezer and YouTube. Tracks you add here play after their own.
          </p>
          {@render grid(synced)}
        </section>
      {/if}
    {/if}
  </div>
</ScrollArea>

<PlaylistNameSheet
  bind:open={newOpen}
  title="New Playlist"
  actionLabel="Create"
  onsubmit={createPlaylist}
/>

<SmartPlaylistBuilderSheet
  bind:open={smartOpen}
  title="New Smart Playlist"
  actionLabel="Create"
  onsubmit={createSmartPlaylist}
/>
