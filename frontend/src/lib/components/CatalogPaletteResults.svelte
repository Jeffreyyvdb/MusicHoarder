<script lang="ts">
  import { CircleCheck, Mic2, Pause, Play, RotateCw, TriangleAlert, X } from '@lucide/svelte';
  import * as Command from '#lib/components/ui/command/index.ts';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import {
    searchCatalog,
    type CatalogAlbumHit,
    type CatalogArtistHit,
    type CatalogSearchResult,
    type CatalogTrack
  } from '#lib/api-client.ts';
  import { KIND_LABEL, messageOf } from '#lib/artist-discography.ts';
  import { page } from '$app/state';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
  import { buildOwnedIndex, isInLibrary } from '#lib/catalog-match.ts';
  import { catalogPreview, previewAvailable } from '#lib/catalog-preview.svelte.ts';
  import { catalogPaletteStatus } from '#lib/components/command-palette-status.ts';
  import { formatDuration } from '#lib/formatters.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { cn } from '#lib/utils.ts';

  // A row holds no button of its own: an option's content is flattened for a screen reader, and
  // the list takes Enter from anything inside it.

  let {
    query,
    onhighlight,
    onnavigate,
    onclear,
    onstatus
  }: {
    query: string;
    /** The row to highlight once the search answers: the row the palette highlighted is gone. */
    onhighlight: (value: string) => void;
    onnavigate: (href: string) => void;
    /** Empties the palette's field, offered when the catalog has nothing for the query. */
    onclear: () => void;
    /** Reports polite live-region status updates for the palette's status region outside the listbox. */
    onstatus?: (message: string) => void;
  } = $props();

  const VALUE_PREFIX = 'catalog-track-';
  const ARTIST_PREFIX = 'catalog-artist-';
  const ALBUM_PREFIX = 'catalog-album-';
  const canPreview = previewAvailable();
  const canBrowseCatalog = $derived(isAdmin(page.data.user));

  type Search =
    | { status: 'loading' }
    | ({ status: 'ready' } & CatalogSearchResult)
    | { status: 'error'; message: string };

  let search = $state.raw<Search>({ status: 'loading' });
  let attempt = $state(0);

  $effect(() => {
    const q = query;
    const browse = canBrowseCatalog;
    void attempt;
    const controller = new AbortController();
    search = { status: 'loading' };
    searchCatalog(q, controller.signal).then(
      (result) => {
        if (controller.signal.aborted) return;
        const visible = browse ? result : { ...result, artists: [], albums: [] };
        search = { status: 'ready', ...visible };
        catalogAdds.remember(visible.tracks);
        onhighlight(firstValue(visible));
      },
      (err: unknown) => {
        if (controller.signal.aborted) return;
        search = { status: 'error', message: messageOf(err, 'Search is unavailable right now.') };
        onhighlight('catalog-retry');
      }
    );
    return () => controller.abort();
  });

  function firstValue(result: CatalogSearchResult): string {
    const [artist] = result.artists;
    if (artist) return ARTIST_PREFIX + artist.deezerId;
    const [album] = result.albums;
    if (album) return ALBUM_PREFIX + album.deezerId;
    const [track] = result.tracks;
    return track ? VALUE_PREFIX + track.deezerId : 'catalog-clear';
  }

  const isEmpty = $derived(
    search.status === 'ready' &&
      search.artists.length === 0 &&
      search.albums.length === 0 &&
      search.tracks.length === 0
  );

  $effect(() => {
    onstatus?.(catalogPaletteStatus(search, query));
  });

  const owned = $derived(buildOwnedIndex(songsStore.builtSongs));

  function albumLine(album: CatalogAlbumHit): string {
    return `${KIND_LABEL[album.kind]} · ${album.artist}`;
  }

  /** ⌘↵ from the palette: add the highlighted song. False when the value is not a song row here. */
  export function addByValue(value: string): boolean {
    if (search.status !== 'ready' || !value.startsWith(VALUE_PREFIX)) return false;
    const track = search.tracks.find((t) => VALUE_PREFIX + t.deezerId === value);
    if (!track) return false;
    void catalogAdds.add(track);
    return true;
  }

  function choose(track: CatalogTrack) {
    if (canPreview && track.hasPreview) {
      catalogPreview.toggle(
        { deezerId: track.deezerId, title: track.title, artist: track.artist },
        canBrowseCatalog
      );
    } else {
      void catalogAdds.add(track);
    }
  }

  function previewIcon(id: string): 'play' | 'pause' | 'loading' | 'error' {
    if (catalogPreview.track?.deezerId !== id) return 'play';
    const state = catalogPreview.state;
    if (state === 'playing') return 'pause';
    if (state === 'loading') return 'loading';
    if (state === 'error') return 'error';
    return 'play';
  }

  const secondLine =
    'text-muted-foreground text-footnote truncate md:text-xs flex items-center gap-1 min-w-0';
</script>

{#snippet explicitBadge()}
  <span
    class="text-caption-2 text-muted-foreground border-border shrink-0 rounded-[3px] border px-1 leading-4"
    aria-label="Explicit">E</span
  >
{/snippet}

{#snippet artistRow(artist: CatalogArtistHit)}
  <Command.Item
    value={ARTIST_PREFIX + artist.deezerId}
    onSelect={() => onnavigate(`/catalog/artist/${artist.deezerId}`)}
  >
    <span
      class="bg-muted text-muted-foreground relative flex size-10 shrink-0 items-center justify-center overflow-hidden rounded-full"
    >
      <Mic2 class="size-4" aria-hidden="true" />
      {#if artist.pictureUrl}
        <img
          src={artist.pictureUrl}
          alt=""
          class="absolute inset-0 size-full object-cover"
          onerror={(event) => event.currentTarget.setAttribute('hidden', '')}
        />
      {/if}
    </span>
    <span class="flex min-w-0 flex-1 flex-col">
      <span class="truncate">{artist.name}</span>
      <span class={secondLine}>Artist</span>
    </span>
  </Command.Item>
{/snippet}

{#snippet albumRow(album: CatalogAlbumHit)}
  <Command.Item
    value={ALBUM_PREFIX + album.deezerId}
    onSelect={() => onnavigate(`/catalog/album/${album.deezerId}`)}
  >
    <Cover
      artist={album.artist}
      title={album.title}
      coverUrl={album.coverUrl}
      size={40}
      corner={4}
      caption={false}
      class="shrink-0"
    />
    <span class="flex min-w-0 flex-1 flex-col">
      <span class="flex min-w-0 items-center gap-1.5">
        <span class="truncate">{album.title}</span>
        {#if album.explicit}{@render explicitBadge()}{/if}
      </span>
      <span class={secondLine}><span class="truncate">{albumLine(album)}</span></span>
    </span>
  </Command.Item>
{/snippet}

{#if search.status === 'ready' && !isEmpty}
  <!-- Each group is bounded by the server: at most 4 artists, 8 albums and 25 songs. -->
  {#if search.artists.length > 0}
    <Command.Group heading="Artists in the catalog">
      {#each search.artists as artist (artist.deezerId)}
        {@render artistRow(artist)}
      {/each}
    </Command.Group>
  {/if}
  {#if search.albums.length > 0}
    <Command.Group heading="Albums in the catalog">
      {#each search.albums as album (album.deezerId)}
        {@render albumRow(album)}
      {/each}
    </Command.Group>
  {/if}
{/if}

{#if search.status !== 'ready' || isEmpty || search.tracks.length > 0}
  <Command.Group
    heading={search.status === 'ready' && !isEmpty ? 'Songs in the catalog' : 'From the catalog'}
  >
    {#if search.status === 'loading'}
      <Command.Item value="catalog-loading" disabled>
        <Spinner class="size-4" />
        <span class="text-muted-foreground">Searching for “{query}”…</span>
      </Command.Item>
    {:else if search.status === 'error'}
      <Command.Item value="catalog-retry" onSelect={() => (attempt += 1)}>
        <TriangleAlert class="text-warning-text" />
        <span class="min-w-0 flex-1 truncate">{search.message}</span>
        <span class="text-muted-foreground text-footnote shrink-0 pl-3 md:text-xs">Try again</span>
      </Command.Item>
    {:else if isEmpty}
      <Command.Item value="catalog-none" disabled>
        <span class="text-muted-foreground">Nothing in the catalog for “{query}”.</span>
      </Command.Item>
      <Command.Item value="catalog-clear" onSelect={onclear}>
        <X class="text-muted-foreground" />
        <span class="min-w-0 flex-1 truncate">Clear search</span>
      </Command.Item>
    {:else}
      {#each search.tracks as track (track.deezerId)}
        {@const label = catalogAdds.labelOf(track)}
        {@const previews = canPreview && track.hasPreview}
        {@const icon = previewIcon(track.deezerId)}
        <Command.Item value={VALUE_PREFIX + track.deezerId} onSelect={() => choose(track)}>
          <span class="relative shrink-0">
            <Cover
              artist={track.artist}
              title={track.title}
              coverUrl={track.coverUrl}
              size={40}
              corner={4}
              caption={false}
            />
            {#if previews}
              <!-- What choosing the row does, drawn on the cover: play, pause or loading. -->
              <span
                class="absolute inset-0 flex items-center justify-center rounded-[4px] bg-black/40 text-white"
                aria-hidden="true"
              >
                {#if icon === 'pause'}
                  <Pause class="size-4" />
                {:else if icon === 'loading'}
                  <Spinner class="size-4" />
                {:else if icon === 'error'}
                  <RotateCw class="size-4" />
                {:else}
                  <Play class="size-4" />
                {/if}
              </span>
            {/if}
          </span>
          <span class="flex min-w-0 flex-1 flex-col">
            <span
              class={cn(
                'flex min-w-0 items-center gap-1.5',
                catalogPreview.track?.deezerId === track.deezerId && 'text-primary'
              )}
            >
              <span class="truncate">{track.title}</span>
              {#if track.explicit}{@render explicitBadge()}{/if}
            </span>
            <span class={secondLine}>
              <span class="truncate"
                >{track.artist}{track.album ? ` · ${track.album}` : ''} · {formatDuration(
                  track.durationMs / 1000
                )}</span
              >
              {#if isInLibrary(owned, track)}
                <span class="shrink-0">· In library</span>
              {/if}
            </span>
          </span>
          {#if catalogAdds.isAdding(track.deezerId)}
            <span class="flex shrink-0 items-center pl-2" role="status">
              <Spinner class="size-4" />
              <span class="sr-only">Adding {track.title}</span>
            </span>
          {:else if label}
            <span
              class="text-muted-foreground text-footnote flex shrink-0 items-center gap-1 pl-2 md:text-xs"
            >
              <CircleCheck class="text-primary size-4" aria-hidden="true" />
              {label}
            </span>
          {:else if !previews}
            <span class="text-primary text-footnote shrink-0 pl-2 md:text-xs">Add</span>
          {/if}
        </Command.Item>
      {/each}
    {/if}
  </Command.Group>
{/if}
