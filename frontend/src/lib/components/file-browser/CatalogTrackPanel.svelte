<script lang="ts">
  import { Airplay, ChevronRight, CircleCheck, ListMusic, Plus } from '@lucide/svelte';
  import type { Snippet } from 'svelte';
  import { MediaQuery } from 'svelte/reactivity';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';
  import SongTransport from '#lib/components/file-browser/SongTransport.svelte';
  import NowPlayingLayout, {
    type QueuePreviewEntry
  } from '#lib/components/file-browser/now-playing/NowPlayingLayout.svelte';
  import NowPlayingQueue from '#lib/components/file-browser/now-playing/NowPlayingQueue.svelte';
  import type { Stage } from '#lib/components/file-browser/now-playing/mode-motion.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
  import { playerStore, type PlayerSong } from '#lib/stores/player.svelte.ts';
  import type { DetailMode } from '#lib/stores/song-detail.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    song: PlayerSong & { catalogId: string };
    requestedMode?: DetailMode;
    /** Changes on every open(), so a repeat request still applies. */
    requestSeq?: number;
    onClose: () => void;
  };
  const { song, requestedMode, requestSeq = 0, onClose }: Props = $props();

  const wide = new MediaQuery('(min-width: 1024px)');

  const isLoaded = $derived(playerStore.currentSong?.id === song.id);
  const isPlaying = $derived(isLoaded && playerStore.isPlaying);
  const playbackSource = $derived(isLoaded ? playerStore.playbackSource : null);

  const queueAvailable = $derived(playerStore.queueEditable);
  let showQueue = $state(false);
  let appliedSeq: number | null = null;
  $effect(() => {
    if (appliedSeq === requestSeq) return;
    appliedSeq = requestSeq;
    if (requestedMode) showQueue = requestedMode === 'queue';
  });
  const stage = $derived<Stage>(showQueue && queueAvailable ? 'queue' : null);

  const queuePreview = $derived<QueuePreviewEntry[]>(
    isLoaded && queueAvailable
      ? playerStore.upNext.slice(0, wide.current ? 5 : 3).map((entry, index) => ({
          id: entry.id,
          title: entry.title,
          artist: entry.artist,
          onSelect: () => playerStore.skipToInQueue(index)
        }))
      : []
  );

  const track = $derived(catalogAdds.track(song.catalogId));
  const addLabel = $derived(track ? catalogAdds.labelOf(track) : null);
</script>

{#snippet addButton()}
  {#if track}
    {#if catalogAdds.isAdding(track.deezerId)}
      <span class="relative z-10 flex size-11 shrink-0 items-center justify-center" role="status">
        <Spinner class="size-5" />
        <span class="sr-only">Adding {track.title}</span>
      </span>
    {:else if addLabel}
      <span
        class="text-footnote text-muted-foreground relative z-10 flex shrink-0 items-center gap-1 px-2"
      >
        <CircleCheck class="text-primary size-4" aria-hidden="true" />
        {addLabel}
      </span>
    {:else}
      <Button
        variant="ghost"
        size="icon"
        class="focus-visible:ring-ring relative z-10 size-11 shrink-0 rounded-full hover:bg-transparent focus-visible:ring-2"
        aria-label="Add to library"
        title="Add to library"
        onclick={() => void catalogAdds.add(track)}
      >
        <Plus class="size-6" />
      </Button>
    {/if}
  {:else}
    <span class="w-11 shrink-0" aria-hidden="true"></span>
  {/if}
{/snippet}

{#snippet titleBlock()}
  <div class="min-w-0">
    <h2 class="text-title-2 truncate" title={song.title}>{song.title}</h2>
    <p class="text-body text-muted-foreground truncate">
      {song.artist}{song.album ? ` — ${song.album}` : ''}
    </p>
    <p class="text-footnote text-muted-foreground mt-1">Streaming from the catalog</p>
  </div>
{/snippet}

{#snippet transport(layout?: Snippet<[Snippet, Snippet, Snippet]>)}
  <SongTransport
    isActive={isLoaded}
    {isPlaying}
    fallbackDuration={0}
    onPlayToggle={() => playerStore.togglePlay()}
    {layout}
    media
    shuffle
  />
{/snippet}

{#snippet bottomRow()}
  <div class="flex items-center justify-evenly" data-mh-rocker>
    {#if playerStore.airPlayAvailable && isLoaded}
      <button
        type="button"
        class="text-muted-foreground focus-visible:ring-ring flex size-11 items-center justify-center rounded-full focus-visible:ring-2 focus-visible:outline-hidden"
        aria-label="AirPlay"
        title="AirPlay"
        onclick={() => playerStore.showAirPlayPicker()}
      >
        <Airplay class="size-[22px]" />
      </button>
    {/if}
    {#if queueAvailable}
      {@const active = stage === 'queue'}
      <button
        type="button"
        class={cn(
          'focus-visible:ring-ring flex size-11 items-center justify-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
          active ? 'text-foreground' : 'text-muted-foreground pointer-fine:hover:text-foreground'
        )}
        aria-pressed={active}
        aria-label="Queue"
        title="Queue"
        onclick={() => (showQueue = !active)}
      >
        <span
          class={cn(
            'flex h-8 w-11 items-center justify-center rounded-full transition-colors duration-200',
            active && 'bg-[var(--np-fill)]'
          )}
        >
          <ListMusic class="size-[22px]" />
        </span>
      </button>
    {/if}
  </div>
{/snippet}

{#snippet modeContent()}
  {#if stage === 'queue'}
    <NowPlayingQueue wide={wide.current} />
  {/if}
{/snippet}

{#snippet sourceLink()}
  {#if playbackSource}
    <div class="flex min-w-0 flex-1 justify-center">
      <a
        href={playbackSource.href}
        onclick={onClose}
        data-drag-ignore
        class="text-subheadline focus-visible:ring-ring inline-flex min-h-11 min-w-0 items-center gap-1 rounded-lg px-3 font-semibold focus-visible:ring-2 focus-visible:outline-hidden pointer-fine:hover:underline"
        aria-label={`Started from ${playbackSource.label}. Open source`}
      >
        <span class="truncate">{playbackSource.label}</span>
        <ChevronRight class="text-muted-foreground size-3.5 shrink-0" />
      </a>
    </div>
  {:else}
    <div class="flex-1"></div>
  {/if}
{/snippet}

<NowPlayingLayout
  wide={wide.current}
  {stage}
  trackTitle={song.title}
  trackArtist={song.artist}
  albumTitle={song.album ?? song.title}
  coverUrl={song.coverUrl ?? null}
  isCurrentlyLoaded={isLoaded}
  isCurrentlyPlaying={isPlaying}
  artPlaying={isPlaying}
  showQueuePreview={isLoaded}
  {queuePreview}
  {onClose}
  onShowArtwork={() => (showQueue = false)}
  headerCenter={sourceLink}
  headerRight={addButton}
  {titleBlock}
  {transport}
  {bottomRow}
  {modeContent}
/>
