<script lang="ts">
  import { MediaQuery } from 'svelte/reactivity';
  import { artworkSwipe } from '#lib/actions/artwork-swipe.ts';
  import NowPlayingArt from '#lib/components/file-browser/now-playing/NowPlayingArt.svelte';
  import { playerStore, type PlayerSong } from '#lib/stores/player.svelte.ts';

  type Props = {
    active: boolean;
    artist: string;
    title: string;
    coverUrl: string | null;
    size: number;
    playing: boolean;
    class: string;
  };
  const { active, artist, title, coverUrl, size, playing, class: className }: Props = $props();

  // Have adjacent images ready on touch screens. Take a fresh snapshot when the drag starts
  // (Previous may now mean restart) and keep those three covers in place through the slide,
  // even when the native player changes the song synchronously on release.
  const touch = new MediaQuery('(any-pointer: coarse)');
  function covers(preview: boolean) {
    return {
      current: { artist, title, coverUrl, playing },
      next: preview ? playerStore.previewStep('next') : null,
      previous: preview ? playerStore.previewStep('previous') : null
    };
  }
  let held = $state.raw<ReturnType<typeof covers> | null>(null);
  const slides = $derived(held ?? covers(active && touch.current));

  function step(direction: 'next' | 'previous') {
    if (!active || !(direction === 'next' ? playerStore.hasNext : playerStore.hasPrevious))
      return false;
    const target = playerStore.previewStep(direction);
    if (direction === 'next') playerStore.playNext();
    else playerStore.playPrevious();
    return target !== null && target.id === held?.[direction]?.id;
  }
</script>

{#snippet neighbour(song: PlayerSong, side: 'left' | 'right')}
  <div class="page adjacent absolute inset-0" class:left={side === 'left'}>
    <NowPlayingArt
      artist={song.artist}
      title={song.album ?? song.title}
      coverUrl={song.coverUrl ?? null}
      {size}
      corner={12}
      playing={true}
      class="w-full"
    />
  </div>
{/snippet}

<div class={className} aria-hidden="true">
  <div class="window" class:sliding={held !== null}>
    <div
      class="relative select-none"
      use:artworkSwipe={{
        songId: active ? (playerStore.currentSong?.id ?? null) : null,
        loadingSongId: playerStore.loadingSong?.id ?? null,
        onstart: () => (held = covers(true)),
        hasPreview: (direction) => Boolean(held?.[direction]),
        onstep: step,
        onrest: () => (held = null)
      }}
    >
      {#if slides.previous}{@render neighbour(slides.previous, 'left')}{/if}
      <div class="page">
        <NowPlayingArt {...slides.current} {size} corner={12} class="w-full" />
      </div>
      {#if slides.next}{@render neighbour(slides.next, 'right')}{/if}
    </div>
  </div>
</div>

<style>
  /* Extend the window into the surrounding gutters to keep the shadow and the gap between
     covers. The hardware console has controls immediately beside the art. */
  .window {
    --gutter: 2rem;
    margin-inline: calc(-1 * var(--gutter));
  }

  .sliding {
    overflow-x: clip;
  }

  .page {
    padding-inline: var(--gutter);
  }

  /* At rest the shadow can extend beyond the artwork, even on the narrow MH-1 screen. */
  .adjacent {
    visibility: hidden;
  }

  .sliding .adjacent {
    visibility: visible;
    transform: translateX(100%);
  }

  .sliding .left {
    transform: translateX(-100%);
  }

  :global([data-mh-console-art]) .window {
    --gutter: 0px;
  }

  @media (max-height: 420px), (orientation: landscape) and (max-height: 500px) {
    .window {
      --gutter: 1rem;
    }
  }
</style>
