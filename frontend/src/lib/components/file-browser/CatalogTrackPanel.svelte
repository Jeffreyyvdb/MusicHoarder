<script lang="ts">
  import { CircleCheck, ListMusic, Plus } from '@lucide/svelte';
  import { page } from '$app/state';
  import type { Snippet } from 'svelte';
  import { MediaQuery } from 'svelte/reactivity';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';
  import SongTransport from '#lib/components/file-browser/SongTransport.svelte';
  import AirPlayButton from '#lib/components/file-browser/now-playing/AirPlayButton.svelte';
  import NowPlayingLayout from '#lib/components/file-browser/now-playing/NowPlayingLayout.svelte';
  import NowPlayingModeButton from '#lib/components/file-browser/now-playing/NowPlayingModeButton.svelte';
  import NowPlayingQueue from '#lib/components/file-browser/now-playing/NowPlayingQueue.svelte';
  import NowPlayingSourceLink from '#lib/components/file-browser/now-playing/NowPlayingSourceLink.svelte';
  import { buildQueuePreview } from '#lib/components/file-browser/now-playing/queue-preview.ts';
  import type { Stage } from '#lib/components/file-browser/now-playing/mode-motion.ts';
  import { canRequestMusic } from '#lib/auth/capabilities.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
  import { playerStore, type PlayerSong } from '#lib/stores/player.svelte.ts';
  import type { DetailMode } from '#lib/stores/song-detail.svelte.ts';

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

  const queuePreview = $derived.by(() => {
    const enabled = isLoaded && queueAvailable;
    const previewLimit = wide.current ? 5 : 3;
    return buildQueuePreview({
      enabled,
      wide: wide.current,
      upNext: enabled ? playerStore.upNextSlice(previewLimit) : [],
      repeatLoop: enabled ? playerStore.repeatLoopSlice(previewLimit) : [],
      onSelect: (index) => playerStore.skipToInQueue(index),
      onSelectRepeatLoop: (index) => playerStore.skipToRepeatLoop(index)
    });
  });

  const track = $derived(
    canRequestMusic(page.data.user) ? catalogAdds.track(song.catalogId) : undefined
  );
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
    <AirPlayButton visible={isLoaded} />
    {#if queueAvailable}
      <NowPlayingModeButton
        label="Queue"
        icon={ListMusic}
        active={stage === 'queue'}
        wide={wide.current}
        onclick={() => (showQueue = !showQueue)}
      />
    {/if}
  </div>
{/snippet}

{#snippet modeContent()}
  {#if stage === 'queue'}
    <NowPlayingQueue wide={wide.current} />
  {/if}
{/snippet}

{#snippet sourceLink()}
  <NowPlayingSourceLink source={playbackSource} onNavigate={onClose} />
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
