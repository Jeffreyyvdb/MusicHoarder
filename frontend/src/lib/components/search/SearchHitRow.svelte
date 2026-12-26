<script lang="ts">
  import { CircleCheck, Library, Plus } from '@lucide/svelte';
  import { longpress, type LongPressPoint } from '#lib/actions/long-press.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
  import { warmsOnIntent } from '#lib/catalog-warm.ts';
  import CatalogTrackMenu from '#lib/components/catalog/CatalogTrackMenu.svelte';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import PlaybackEqualizer from '#lib/components/PlaybackEqualizer.svelte';
  import { describeHit } from '#lib/components/search/hit-display.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';
  import { activateTrack } from '#lib/components/v2/activate-track.ts';
  import PlaylistCover from '#lib/components/v2/PlaylistCover.svelte';
  import TrackRowMenu from '#lib/components/v2/TrackRowMenu.svelte';
  import type { SearchHit } from '#lib/search/unified-search.ts';
  import { playerStore, type PlayerSong } from '#lib/stores/player.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    hit: SearchHit;
    /** The song as the player takes it; null for a result that opens a page instead. */
    entry: PlayerSong | null;
    /** Plays the list the row belongs to, starting at it. */
    onplay: () => void;
    /** The result was used: opened, played or added. */
    onuse: () => void;
    /** The top result: a card with a larger cover. */
    prominent?: boolean;
    /** On a phone, where the card's cover is smaller to leave its title room. */
    compact?: boolean;
    /** Whether this account may add a catalog song to the library. */
    canAdd?: boolean;
  };
  const {
    hit,
    entry,
    onplay,
    onuse,
    prominent = false,
    compact = false,
    canAdd = false
  }: Props = $props();

  const shown = $derived(describeHit(hit));
  const track = $derived(hit.from === 'catalog' && hit.kind === 'song' ? hit.track : null);
  const added = $derived(track ? catalogAdds.labelOf(track) : null);
  const adding = $derived(track !== null && catalogAdds.isAdding(track.deezerId));

  const isLoaded = $derived(entry !== null && playerStore.currentSong?.id === entry.id);
  /** What the song is doing, drawn on its cover; null while it does nothing. */
  const activity = $derived.by((): 'loading' | 'playing' | 'paused' | null => {
    if (!entry) return null;
    if (playerStore.loadingSong?.id === entry.id) return 'loading';
    if (!isLoaded) return null;
    return playerStore.isPlaying ? 'playing' : 'paused';
  });
  const active = $derived(activity !== null);

  const size = $derived(prominent ? (compact ? 64 : 96) : 48);
  const corner = $derived(hit.kind === 'artist' ? size / 2 : prominent ? 8 : 6);

  const detail = $derived([shown.detail, added].filter(Boolean).join(' · '));

  function activate() {
    onuse();
    if (entry) activateTrack(entry.id, onplay);
  }

  function add() {
    if (!track) return;
    onuse();
    void catalogAdds.add(track);
  }

  let menu = $state<{ openAt: (point: LongPressPoint) => void } | undefined>();

  const mainClass =
    'focus-visible:ring-ring flex min-w-0 flex-1 items-center text-left focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset rounded-lg';
</script>

{#snippet body()}
  <span class="relative shrink-0">
    {#if hit.kind === 'playlist'}
      <PlaylistCover playlist={hit.playlist} {size} {corner} />
    {:else}
      <Cover
        artist={shown.detail}
        title={shown.title}
        coverUrl={shown.coverUrl}
        {size}
        {corner}
        dprCap={3}
      />
    {/if}
    {#if active}
      <span
        class="absolute inset-0 grid place-items-center bg-black/45 text-white"
        style:border-radius="{corner}px"
        aria-hidden="true"
      >
        {#if activity === 'loading'}
          <Spinner class="size-4" />
        {:else}
          <PlaybackEqualizer playing={activity === 'playing'} />
        {/if}
      </span>
    {/if}
  </span>
  <span class="flex min-w-0 flex-1 flex-col">
    <span class="flex min-w-0 items-center gap-1.5">
      <span
        class={cn(
          prominent ? 'text-title-2 line-clamp-2' : 'text-body truncate md:text-sm',
          active && 'text-primary'
        )}
      >
        {shown.title}
      </span>
      {#if shown.explicit}
        <span
          class="text-caption-2 text-muted-foreground border-border shrink-0 rounded-[3px] border px-1 leading-4"
        >
          <span aria-hidden="true">E</span><span class="sr-only">Explicit</span>
        </span>
      {/if}
    </span>
    <!-- A phone says what the result is before who made it; md+ has a column for that. -->
    <span class="text-subheadline text-muted-foreground truncate md:text-xs">
      <span class={cn(!prominent && 'md:sr-only')}>{shown.type}{detail ? ' · ' : ''}</span>{detail}
    </span>
  </span>
  {#if !prominent}
    <span class="text-muted-foreground hidden w-24 shrink-0 text-xs md:block" aria-hidden="true">
      {shown.type}
    </span>
  {/if}
{/snippet}

<div
  {@attach warmsOnIntent(track?.deezerId)}
  use:longpress={{ onlongpress: (point) => menu?.openAt(point) }}
  oncontextmenu={(event) => {
    if (!menu) return;
    event.preventDefault();
    menu.openAt({ x: event.clientX, y: event.clientY });
  }}
  role="presentation"
  class={cn(
    'relative flex items-center transition-colors duration-100',
    prominent
      ? 'bg-secondary hover:bg-secondary-hover rounded-xl pr-1 md:pr-3'
      : 'has-[[data-row-main]:active]:bg-accent md:hover:bg-accent min-h-14 rounded-lg pr-1'
  )}
>
  {#if shown.href}
    <a
      href={shown.href}
      data-row-main=""
      data-ui="Search: Open result"
      onclick={onuse}
      class={cn(mainClass, prominent ? 'gap-3 p-3 md:gap-4 md:p-4' : 'gap-3 px-2 py-1.5')}
    >
      {@render body()}
    </a>
  {:else}
    <button
      type="button"
      data-row-main=""
      data-ui="Search: Play result"
      onclick={activate}
      aria-current={isLoaded ? 'true' : undefined}
      class={cn(mainClass, prominent ? 'gap-3 p-3 md:gap-4 md:p-4' : 'gap-3 px-2 py-1.5')}
    >
      {@render body()}
    </button>
  {/if}

  <span class="flex shrink-0 items-center justify-end gap-1 md:min-w-20">
    {#if shown.inLibrary}
      <span class="grid size-11 place-items-center md:size-8" title={shown.inLibrary}>
        <Library class="text-muted-foreground size-4" aria-hidden="true" />
        <span class="sr-only">{shown.inLibrary}</span>
      </span>
    {/if}
    {#if track}
      {#if adding}
        <span class="grid size-11 place-items-center md:size-8" role="status">
          <Spinner class="size-4" />
          <span class="sr-only">Adding {track.title}</span>
        </span>
      {:else if added}
        <span class="grid size-11 place-items-center md:size-8" title={added}>
          <CircleCheck class="text-primary size-5" aria-hidden="true" />
        </span>
      {:else if canAdd}
        <Button
          variant="ghost"
          size="icon"
          class="text-muted-foreground size-11 rounded-full md:size-8"
          aria-label="Add {track.title} to library"
          title="Add to library"
          data-ui="Search: Add to library"
          onclick={add}
        >
          <Plus class="size-5" />
        </Button>
      {/if}
      {#if entry}
        <CatalogTrackMenu bind:this={menu} {track} {entry} {onplay} />
      {/if}
    {:else if hit.from === 'library' && hit.kind === 'song'}
      <TrackRowMenu bind:this={menu} song={hit.song} {onplay} />
    {/if}
  </span>
</div>
