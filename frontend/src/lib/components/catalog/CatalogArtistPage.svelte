<script lang="ts">
  import { tick } from 'svelte';
  import { page } from '$app/state';
  import { ChevronRight, Compass, Library, Mic2, RefreshCw, Search } from '@lucide/svelte';
  import CatalogTrackRows from '#lib/components/catalog/CatalogTrackRows.svelte';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { Skeleton } from '#lib/components/ui/skeleton/index.ts';
  import ArtistActionsV2 from '#lib/components/v2/ArtistActionsV2.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import {
    fetchCatalogArtist,
    type ArtistReleaseKind,
    type CatalogRelease
  } from '#lib/api-client.ts';
  import { releaseCaption } from '#lib/artist-discography.ts';
  import { canRequestMusic } from '#lib/auth/capabilities.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
  import { buildOwnedIndex } from '#lib/catalog-match.ts';
  import { loadCatalog } from '#lib/catalog-page.svelte.ts';
  import { warmCatalog } from '#lib/catalog-warm.ts';
  import { catalogQueueEntry } from '#lib/catalog-queue.ts';
  import { formatCompactCount } from '#lib/formatters.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { normalizeForSearch } from '#lib/search/match.ts';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';

  type Props = { id: string };
  const { id }: Props = $props();

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  const load = loadCatalog((signal) => fetchCatalogArtist(id, signal));
  const artist = $derived(load.state.status === 'ready' ? load.state.data : null);
  const topTracks = $derived(artist?.topTracks ?? []);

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
    if (artist) catalogAdds.remember(artist.topTracks);
  });
  $effect(() => {
    if (artist) tabMemory.setTitle(page.url, artist.name);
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
  const entries = $derived(topTracks.map((track) => catalogQueueEntry(track, owned)));

  const inLibrary = $derived.by(() => {
    const name = artist ? normalizeForSearch(artist.name) : '';
    if (!name) return null;
    return songsStore.leadArtistGroups.find((g) => normalizeForSearch(g.label) === name) ?? null;
  });

  const POPULAR_PREVIEW = 5;
  let popularExpanded = $state(false);
  const popularShown = $derived(popularExpanded ? topTracks.length : POPULAR_PREVIEW);

  function playFrom(index: number, shuffle?: boolean) {
    if (!artist) return;
    void playerStore.startQueue([...entries], index, {
      shuffle,
      source: {
        label: artist.name,
        href: `/catalog/artist/${id}`,
        shuffleScope: shuffleScopes.library
      }
    });
  }

  const SECTIONS: readonly { title: string; kinds: readonly ArtistReleaseKind[] }[] = [
    { title: 'Albums', kinds: ['album'] },
    { title: 'Singles & EPs', kinds: ['single', 'ep'] },
    { title: 'Compilations', kinds: ['compilation'] }
  ];
  const sections = $derived(
    SECTIONS.map((section) => ({
      title: section.title,
      releases: (artist?.releases ?? []).filter((r) => section.kinds.includes(r.kind))
    })).filter((section) => section.releases.length > 0)
  );
  const SECTION_PREVIEW = 12;
  let expanded = $state.raw<ReadonlySet<string>>(new Set());
  const releaseLinks: Record<string, HTMLAnchorElement> = {};
  function registerReleaseLink(key: string) {
    return (node: HTMLAnchorElement) => {
      releaseLinks[key] = node;
      return () => {
        if (releaseLinks[key] === node) delete releaseLinks[key];
      };
    };
  }
  function shownOf(section: { title: string; releases: CatalogRelease[] }): CatalogRelease[] {
    return expanded.has(section.title)
      ? section.releases
      : section.releases.slice(0, SECTION_PREVIEW);
  }
  async function expand(title: string) {
    const firstRevealed = sections.find((s) => s.title === title)?.releases[SECTION_PREVIEW];
    expanded = new Set([...expanded, title]);
    if (!firstRevealed) return;
    await tick();
    releaseLinks[`${title}:${firstRevealed.deezerId}`]?.focus();
  }

  let heroTitleEl = $state<HTMLElement | null>(null);
</script>

{#snippet card(release: CatalogRelease, artistName: string, sectionTitle: string)}
  <a
    href={`/catalog/album/${release.deezerId}`}
    {@attach registerReleaseLink(`${sectionTitle}:${release.deezerId}`)}
    class="group focus-visible:ring-ring flex flex-col gap-1.5 rounded-md focus-visible:ring-2 focus-visible:outline-hidden"
  >
    <Cover
      artist={artistName}
      title={release.title}
      coverUrl={release.coverUrl}
      size={180}
      corner={8}
      class="aspect-square h-auto! w-full! shadow-[0_2px_10px_rgb(0_0_0/0.15)]"
    />
    <span class="min-w-0">
      <span class="text-subheadline block truncate font-semibold group-hover:underline md:text-sm">
        {release.title}
      </span>
      <span class="text-muted-foreground text-footnote block truncate md:text-xs">
        {releaseCaption(release)}{release.explicit ? ' · E' : ''}{release.upcoming
          ? ' · Upcoming'
          : ''}
      </span>
    </span>
  </a>
{/snippet}

<ScrollArea class="min-h-0 flex-1">
  <PageToolbarV2
    title={artist?.name ?? 'Artist'}
    largeTitle={false}
    collapseAfter={heroTitleEl}
    back={desktopBack}
  />

  {#if load.state.status === 'loading'}
    <div class="flex flex-col gap-7 pb-6 md:px-7" role="status" aria-busy="true">
      <span class="sr-only">Loading artist</span>
      <div
        class="flex flex-col items-center gap-4 pt-2 md:flex-row md:items-end md:gap-7 md:pt-4"
        aria-hidden="true"
      >
        <Skeleton class="size-40 shrink-0 rounded-full md:size-52" />
        <div class="flex w-full flex-col items-center gap-2 md:items-start md:pb-2">
          <Skeleton class="h-10 w-3/5 rounded-full md:h-12 md:w-80" />
          <Skeleton class="h-4 w-24 rounded-full" />
        </div>
      </div>
      <div class="flex items-center gap-3 px-4 md:px-0" aria-hidden="true">
        <Skeleton class="size-14 rounded-full" />
        <Skeleton class="size-11 rounded-full" />
      </div>
      <ul aria-hidden="true">
        {#each { length: POPULAR_PREVIEW } as _, i (i)}
          <li class="flex min-h-14 items-center gap-3 pr-1 pl-4 md:pl-2">
            <Skeleton class="size-12 shrink-0 rounded-[6px] md:size-10" />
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
      icon={Mic2}
      title="Artist not found"
      hint="The catalog has no artist under this address."
      action={elsewhere}
      secondaryActions={[{ label: 'Open library', icon: Library, href: '/library' }]}
    />
  {:else if load.state.status === 'error'}
    <LoadErrorState
      variant="empty"
      title="Could not load this artist"
      detail={load.state.message}
      onRetry={load.retry}
      secondaryLink={{ label: elsewhere.label, href: elsewhere.href }}
    />
  {:else if artist}
    <div class="flex flex-col gap-7 pb-6 md:gap-8 md:px-7">
      <div class="flex flex-col gap-5">
        <div
          class="flex flex-col items-center gap-4 pt-2 md:flex-row md:items-end md:gap-7 md:pt-4"
        >
          <Cover
            eager
            artist={artist.name}
            title={artist.name}
            coverUrl={artist.pictureUrl}
            size={compact ? 160 : 208}
            corner={compact ? 80 : 104}
            dprCap={3}
            class="shrink-0 shadow-[0_10px_30px_rgb(0_0_0/0.25)]"
          />
          <div
            class="flex min-w-0 flex-col items-center gap-1 text-center md:items-start md:pb-2 md:text-left"
          >
            <h2
              bind:this={heroTitleEl}
              data-mh-hero-title=""
              class="text-large-title max-w-full truncate leading-tight font-black tracking-tight md:text-5xl lg:text-7xl"
            >
              {artist.name}
            </h2>
            <p class="text-muted-foreground text-subheadline md:text-sm">
              {formatCompactCount(artist.fans)}
              {artist.fans === 1 ? 'fan' : 'fans'}
            </p>
          </div>
        </div>
        <ArtistActionsV2
          page={null}
          canPlay={entries.length > 0}
          onplay={() => playFrom(0, playerStore.shuffleFor(shuffleScopes.library))}
          shuffleScope={shuffleScopes.library}
        />
      </div>

      {#if inLibrary}
        <a
          href={`/library?artist=${encodeURIComponent(inLibrary.key)}`}
          class="bg-secondary hover:bg-secondary-hover text-subheadline focus-visible:ring-ring mx-4 flex min-h-11 items-center gap-2 rounded-xl px-3 focus-visible:ring-2 focus-visible:outline-hidden md:mx-0 md:max-w-md md:text-sm"
        >
          <Library class="text-muted-foreground size-4 shrink-0" aria-hidden="true" />
          <span class="min-w-0 flex-1 truncate">
            In your library · {inLibrary.trackCount}
            {inLibrary.trackCount === 1 ? 'track' : 'tracks'}
          </span>
          <ChevronRight class="text-muted-foreground-dim size-4 shrink-0" aria-hidden="true" />
        </a>
      {/if}

      {#if topTracks.length > 0}
        <section aria-labelledby="catalog-artist-popular">
          <h2 id="catalog-artist-popular" class="text-title-2 mb-1 px-4 md:px-0 md:text-lg">
            Popular
          </h2>
          <!-- Bounded by the server: at most ten songs. -->
          <CatalogTrackRows
            id="catalog-artist-popular-list"
            tracks={topTracks.slice(0, popularShown)}
            entries={entries.slice(0, popularShown)}
            {owned}
            label="Popular"
            onplay={(index) => playFrom(index)}
          />
          {#if topTracks.length > POPULAR_PREVIEW}
            <button
              type="button"
              aria-expanded={popularExpanded}
              aria-controls="catalog-artist-popular-list"
              class="text-muted-foreground hover:text-foreground focus-visible:ring-ring text-subheadline relative mt-1 ml-4 h-11 rounded-sm font-semibold focus-visible:ring-2 focus-visible:outline-hidden md:ml-2 md:h-8 md:text-sm"
              onclick={() => (popularExpanded = !popularExpanded)}
            >
              {popularExpanded ? 'Show less' : 'See more'}
            </button>
          {/if}
        </section>
      {/if}

      {#each sections as section (section.title)}
        {@const shown = shownOf(section)}
        <section class="flex flex-col gap-2" aria-label={section.title}>
          <h2 class="text-title-2 px-4 md:px-0 md:text-lg">{section.title}</h2>
          {#if compact}
            <ScrollArea
              orientation="horizontal"
              data-scroll-x=""
              class="[&>[data-slot=scroll-area-viewport]]:snap-x [&>[data-slot=scroll-area-viewport]]:scroll-px-4"
            >
              <ul class="flex gap-3 px-4 pt-1 pb-3">
                {#each shown as release (release.deezerId)}
                  <li class="w-[148px] shrink-0 snap-start">
                    {@render card(release, artist.name, section.title)}
                  </li>
                {/each}
                {#if section.releases.length > shown.length}
                  <li class="flex w-[148px] shrink-0 snap-start">
                    <button
                      type="button"
                      class="bg-secondary hover:bg-secondary-hover text-subheadline aspect-square w-full rounded-md font-semibold"
                      onclick={() => void expand(section.title)}
                    >
                      Show all {section.releases.length}
                    </button>
                  </li>
                {/if}
              </ul>
            </ScrollArea>
          {:else}
            <ul class="grid grid-cols-[repeat(auto-fill,minmax(156px,1fr))] gap-x-4 gap-y-5 pt-1">
              {#each shown as release (release.deezerId)}
                <li>{@render card(release, artist.name, section.title)}</li>
              {/each}
            </ul>
            {#if section.releases.length > shown.length}
              <button
                type="button"
                class="mh-target-min focus-ring text-muted-foreground hover:text-foreground self-start text-sm font-semibold"
                onclick={() => void expand(section.title)}
              >
                Show all {section.releases.length}
              </button>
            {/if}
          {/if}
        </section>
      {/each}

      {#if artist.releasesUnavailable}
        <LoadErrorState
          variant="banner"
          title="Could not load releases"
          detail={
            load.refreshError ??
            'The catalog could not list this artist’s releases just now. Try again in a moment.'
          }
          onRetry={load.refresh}
          retrying={load.refreshing}
        />
      {:else if sections.length === 0 && topTracks.length === 0}
        {#if load.refreshError}
          <LoadErrorState
            variant="banner"
            title="Could not refresh artist"
            detail={load.refreshError}
            onRetry={load.refresh}
            retrying={load.refreshing}
          />
        {/if}
        <EmptyState
          icon={Mic2}
          title="Nothing listed"
          hint="The catalog lists no songs or releases for this artist."
          action={{
            label: load.refreshing ? 'Retrying…' : 'Retry',
            icon: RefreshCw,
            disabled: load.refreshing,
            onclick: () => void load.refresh()
          }}
          secondaryActions={[elsewhere, { label: 'Open library', icon: Library, href: '/library' }]}
        />
      {:else if sections.length === 0}
        <p class="text-muted-foreground text-subheadline px-4 md:px-0 md:text-sm">
          The catalog lists no releases yet.
        </p>
      {/if}
    </div>
  {/if}
</ScrollArea>
