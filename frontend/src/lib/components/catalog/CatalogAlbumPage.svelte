<script lang="ts">
  import { page } from '$app/state';
  import { Compass, Disc3, Download, Library, Mic2, RefreshCw, Search } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import CatalogTrackRows from '#lib/components/catalog/CatalogTrackRows.svelte';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { Skeleton } from '#lib/components/ui/skeleton/index.ts';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import PlaybackActionBar from '#lib/components/v2/PlaybackActionBar.svelte';
  import {
    acquireArtistReleases,
    fetchCatalogAlbum,
    type CatalogAlbum,
    type CatalogTrack
  } from '#lib/api-client.ts';
  import { acquireSummary, KIND_LABEL, messageOf } from '#lib/artist-discography.ts';
  import { canRequestMusic } from '#lib/auth/capabilities.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
  import { buildOwnedIndex, isInLibrary } from '#lib/catalog-match.ts';
  import { loadCatalog } from '#lib/catalog-page.svelte.ts';
  import { warmCatalog } from '#lib/catalog-warm.ts';
  import { catalogQueueEntry, totalSeconds } from '#lib/catalog-queue.ts';
  import { formatTotalDuration } from '#lib/formatters.ts';
  import { captureFocusHandoff } from '#lib/focus-handoff.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';

  type Props = { id: string };
  const { id }: Props = $props();

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  function withAlbum(album: CatalogAlbum): CatalogAlbum {
    return {
      ...album,
      tracks: album.tracks.map((track) => ({
        ...track,
        album: track.album ?? album.title,
        coverUrl: track.coverUrl ?? album.coverUrl
      }))
    };
  }

  const load = loadCatalog(async (signal) => withAlbum(await fetchCatalogAlbum(id, signal)));
  const album = $derived(load.state.status === 'ready' ? load.state.data : null);
  const tracks = $derived<readonly CatalogTrack[]>(album?.tracks ?? []);

  const canAdd = $derived(canRequestMusic(page.data.user));
  /** Where a dead end leads: Discover is for whoever may ask for music. */
  const elsewhere = $derived(
    canAdd
      ? { label: 'Browse Discover', icon: Compass, href: '/discover' }
      : { label: 'Search', icon: Search, href: '/search' }
  );

  $effect(() => {
    songsStore.revalidate();
  });
  $effect(() => {
    if (album) catalogAdds.remember(album.tracks);
  });
  $effect(() => {
    if (album) tabMemory.setTitle(page.url, album.title);
  });
  const desktopBack = $derived(
    compact ? undefined : tabMemory.backTarget(page.url, page.data.user)
  );

  // What Play starts with.
  $effect(() => {
    const first = entries[0]?.catalogId;
    if (first) warmCatalog(first);
  });

  const owned = $derived(buildOwnedIndex(songsStore.builtSongs));
  const entries = $derived(tracks.map((track) => catalogQueueEntry(track, owned)));

  const heroMeta = $derived.by(() => {
    if (!album) return '';
    const parts = [KIND_LABEL[album.kind]];
    const year = album.releaseDate?.slice(0, 4);
    if (year) parts.push(year);
    parts.push(`${tracks.length} ${tracks.length === 1 ? 'song' : 'songs'}`);
    const seconds = totalSeconds(tracks);
    if (seconds > 0) parts.push(formatTotalDuration(seconds));
    return parts.join(' · ');
  });

  const discs = $derived.by(() => {
    const byDisc = new Map<number, { tracks: CatalogTrack[]; from: number }>();
    tracks.forEach((track, index) => {
      const disc = track.disc ?? 1;
      const group = byDisc.get(disc) ?? { tracks: [], from: index };
      group.tracks.push(track);
      byDisc.set(disc, group);
    });
    return [...byDisc].map(([disc, group]) => ({ disc, ...group }));
  });

  const shuffleScope = $derived(shuffleScopes.album(`catalog:${id}`));
  function playFrom(index: number, shuffle?: boolean) {
    if (!album) return;
    void playerStore.startQueue([...entries], index, {
      shuffle,
      source: { label: album.title, href: `/catalog/album/${id}`, shuffleScope }
    });
  }
  function playAll() {
    playFrom(0, playerStore.shuffleFor(shuffleScope));
  }
  const starting = $derived.by(() => {
    const loading = playerStore.loadingSong;
    return loading !== null && entries.some((entry) => entry.id === loading.id);
  });

  const missing = $derived(
    tracks.filter((track) => !isInLibrary(owned, track) && catalogAdds.labelOf(track) === null)
      .length
  );
  let getting = $state(false);
  let asked = $state(false);
  let getButtonEl = $state<HTMLButtonElement | HTMLAnchorElement | null>(null);
  let askedStatusEl = $state<HTMLParagraphElement | null>(null);
  let playbackBarEl = $state<HTMLDivElement | null>(null);

  async function getAlbum() {
    if (!album || getting) return;
    const handoff = captureFocusHandoff(getButtonEl);
    getting = true;
    try {
      const result = await acquireArtistReleases(album.artist, [
        { key: `catalog:${id}`, editionIds: [id], kind: album.kind }
      ]);
      // The button stays while the request left tracks behind (a release it could not read, or a
      // request limit), so the rest can be asked for again.
      const leftBehind =
        result.capped > 0 || result.skippedReleases > 0 || result.results.some((r) => r.error);
      asked = result.queued > 0 && !leftBehind;
      const summary = acquireSummary(result);
      if (result.queued === 0 && leftBehind) toast.error(summary, { description: album.title });
      else toast.success(summary, { description: album.title });
      if (asked) {
        void handoff.moveAfterTick([
          () => askedStatusEl,
          () => playbackBarEl?.querySelector<HTMLElement>('button:not([disabled])')
        ]);
      }
    } catch (err) {
      toast.error(messageOf(err, 'Could not get that album.'));
    } finally {
      getting = false;
    }
  }

  let heroTitleEl = $state<HTMLElement | null>(null);
</script>

{#snippet getButton()}
  {#if asked}
    <p
      bind:this={askedStatusEl}
      role="status"
      tabindex="-1"
      class="text-footnote text-muted-foreground mt-3 outline-hidden md:text-xs"
    >
      Asked for. Its tracks download in the background.
    </p>
  {:else if missing > 0}
    <Button
      bind:ref={getButtonEl}
      variant="gray"
      class="mt-3 h-11 w-full gap-2 rounded-full px-5 md:h-8 md:w-auto md:px-3.5 md:text-sm"
      busy={getting}
      onclick={() => void getAlbum()}
    >
      {#if getting}<Spinner class="size-4" />{:else}<Download class="size-4" />{/if}
      Get album
    </Button>
  {:else}
    <p class="text-footnote text-muted-foreground mt-3 md:text-xs">
      Every track is in your library or on its way.
    </p>
  {/if}
{/snippet}

<ScrollArea class="min-h-0 flex-1">
  <PageToolbarV2
    title={album?.title ?? 'Album'}
    largeTitle={false}
    collapseAfter={heroTitleEl}
    back={desktopBack}
  />

  {#if load.state.status === 'loading'}
    <div role="status" aria-busy="true">
      <span class="sr-only">Loading album</span>
      <div
        class="flex flex-col items-center px-4 pt-2 md:flex-row md:items-end md:gap-7 md:px-7"
        aria-hidden="true"
      >
        <Skeleton class="aspect-square w-60 shrink-0 rounded-[10px] md:w-[232px]" />
        <div class="mt-4 flex w-full flex-col items-center gap-2 md:mt-0 md:items-start">
          <Skeleton class="h-7 w-3/5 rounded-full md:w-64" />
          <Skeleton class="h-5 w-2/5 rounded-full md:w-40" />
          <Skeleton class="h-3.5 w-1/2 rounded-full md:w-52" />
          <Skeleton class="mt-3 h-11 w-full rounded-full md:h-8 md:w-44" />
          <Skeleton class="mt-1 h-11 w-full rounded-full md:h-8 md:w-28" />
        </div>
      </div>
      <ul class="pt-4 pb-6 md:px-5" aria-hidden="true">
        {#each { length: 8 } as _, i (i)}
          <li class="flex min-h-14 items-center gap-3 pr-1 pl-4 md:pl-2">
            <span class="w-8 shrink-0"></span>
            <span class="flex min-w-0 flex-1 flex-col gap-1.5">
              <Skeleton class="h-3.5 w-2/5 rounded-full" />
              <Skeleton class="h-3 w-1/4 rounded-full" />
            </span>
          </li>
        {/each}
      </ul>
    </div>
  {:else if load.state.status === 'missing'}
    <EmptyState
      icon={Disc3}
      title="Album not found"
      hint="The catalog has no album under this address."
      action={elsewhere}
      secondaryActions={[{ label: 'Open library', icon: Library, href: '/library' }]}
    />
  {:else if load.state.status === 'error'}
    <LoadErrorState
      variant="empty"
      title="Could not load this album"
      detail={load.state.message}
      onRetry={load.retry}
      secondaryLink={{ label: elsewhere.label, href: elsewhere.href }}
    />
  {:else if album}
    <div
      class="flex flex-col items-center px-4 pt-2 text-center md:flex-row md:items-end md:gap-7 md:px-7 md:text-left"
    >
      <div class="w-60 shrink-0 md:w-[232px]">
        <Cover
          eager
          artist={album.artist}
          title={album.title}
          coverUrl={album.coverUrl}
          size={240}
          corner={10}
          dprCap={3}
          class="aspect-square h-auto! w-full! shadow-[0_12px_32px_rgb(0_0_0/0.28)]!"
        />
      </div>
      <div
        class="mt-4 flex w-full min-w-0 flex-1 flex-col items-center gap-0.5 md:mt-0 md:w-auto md:items-start"
      >
        <h2
          bind:this={heroTitleEl}
          class="text-title-2 md:text-title-1 max-w-full text-balance md:leading-tight"
        >
          {album.title}
        </h2>
        {#if album.artistId}
          <a
            href={`/catalog/artist/${album.artistId}`}
            class="text-title-3 text-primary relative flex max-w-full font-normal after:absolute after:inset-x-0 after:-inset-y-2.5 after:content-[''] hover:underline md:text-lg"
          >
            <span class="block truncate">{album.artist}</span>
          </a>
        {:else}
          <p class="text-title-3 text-muted-foreground max-w-full truncate font-normal md:text-lg">
            {album.artist}
          </p>
        {/if}
        <p class="text-footnote text-muted-foreground mt-1">{heroMeta}</p>
        {#if tracks.length > 0}
          <div bind:this={playbackBarEl} class="mt-4 w-full md:w-auto">
            <PlaybackActionBar
              appearance={compact ? 'pill' : 'sm'}
              onplay={playAll}
              {shuffleScope}
              loading={starting}
            />
          </div>
          {#if canAdd}{@render getButton()}{/if}
        {/if}
      </div>
    </div>

    <div class="pt-4 pb-6 md:px-5">
      {#if tracks.length === 0}
        {#if load.refreshError}
          <LoadErrorState
            variant="banner"
            title="Could not refresh album"
            detail={load.refreshError}
            onRetry={load.refresh}
            retrying={load.refreshing}
            class="mb-4"
          />
        {/if}
        <EmptyState
          icon={Disc3}
          title="No tracks listed"
          hint="The catalog lists this album without a tracklist."
          action={
            album.artistId
              ? { label: 'View artist', icon: Mic2, href: `/catalog/artist/${album.artistId}` }
              : {
                  label: load.refreshing ? 'Retrying…' : 'Retry',
                  icon: RefreshCw,
                  disabled: load.refreshing,
                  onclick: () => void load.refresh()
                }
          }
          secondaryActions={
            album.artistId
              ? [
                  {
                    label: load.refreshing ? 'Retrying…' : 'Retry',
                    icon: RefreshCw,
                    disabled: load.refreshing,
                    onclick: () => void load.refresh()
                  },
                  elsewhere
                ]
              : [elsewhere]
          }
        />
      {:else}
        <!-- Bounded by the album: a tracklist is as long as its release. -->
        {#each discs as group (group.disc)}
          {#if discs.length > 1}
            <h3
              class="text-footnote text-muted-foreground px-4 pt-5 pb-1 font-semibold md:px-2 md:text-xs"
            >
              Disc {group.disc}
            </h3>
          {/if}
          <CatalogTrackRows
            tracks={group.tracks}
            entries={entries.slice(group.from, group.from + group.tracks.length)}
            {owned}
            albumArtist={album.artist}
            label={discs.length > 1 ? `Disc ${group.disc}` : 'Tracks'}
            onplay={(index) => playFrom(group.from + index)}
          />
        {/each}
      {/if}
    </div>
  {/if}
</ScrollArea>
