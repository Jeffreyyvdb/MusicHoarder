<script lang="ts" module>
  export interface QueuePreviewEntry {
    id: number;
    title: string;
    artist: string;
    durationSeconds?: number | null;
    onSelect: () => void;
  }
</script>

<script lang="ts">
  import { untrack, type Snippet } from 'svelte';
  import { MediaQuery } from 'svelte/reactivity';
  import {
    arrive,
    glide,
    type Stage
  } from '#lib/components/file-browser/now-playing/mode-motion.ts';
  import { skinLook, useSkinOverride } from '#lib/hardware/hardware-mode.svelte.ts';
  import type { ShareAudioController, ShareAudioTrack } from './share-audio-controller.svelte.ts';
  import ShareCover from './ShareCover.svelte';
  import ShareVolumeControl from './ShareVolumeControl.svelte';

  type Props = {
    controller: ShareAudioController;
    wide: boolean;
    stage: Stage;
    trackTitle: string;
    trackArtist: string;
    albumTitle: string;
    coverUrl: string | null;
    isCurrentlyLoaded: boolean;
    isCurrentlyPlaying: boolean;
    artPlaying: boolean;
    durationSeconds?: number | null;
    metaLine?: string;
    showQueuePreview?: boolean;
    queuePreview?: readonly QueuePreviewEntry[];
    onShowArtwork: () => void;
    headerLeft?: Snippet;
    headerCenter?: Snippet;
    headerRight?: Snippet;
    titleBlock: Snippet;
    transport: Snippet<[layout?: Snippet<[Snippet, Snippet, Snippet]>]>;
    bottomRow: Snippet;
    playerLabel?: string;
    condensedTitleTag?: 'h1' | 'h2';
    modeContent: Snippet;
  };

  const {
    controller,
    wide,
    stage,
    trackTitle,
    trackArtist,
    albumTitle,
    coverUrl,
    isCurrentlyLoaded,
    isCurrentlyPlaying,
    artPlaying,
    durationSeconds = null,
    metaLine = '',
    showQueuePreview = false,
    queuePreview = [],
    onShowArtwork,
    headerLeft,
    headerCenter,
    headerRight,
    titleBlock,
    transport,
    bottomRow,
    playerLabel = 'Now playing',
    condensedTitleTag,
    modeContent
  }: Props = $props();

  const sideways = new MediaQuery(
    '(orientation: landscape) and (max-height: 500px) and (min-width: 560px)'
  );
  const touch = new MediaQuery('(any-pointer: coarse)');
  const skinForced = useSkinOverride();
  const hardwareActive = $derived(skinLook('', 'hardware', skinForced()) === 'hardware');
  const playerOnly = $derived(wide && stage === null);

  // Artwork swipe state (mirrors SwipeableArtwork without playerStore).
  function covers(preview: boolean) {
    return {
      current: { artist: trackArtist, title: albumTitle, coverUrl, playing: artPlaying },
      next: preview ? controller.previewStep('next') : null,
      previous: preview ? controller.previewStep('previous') : null
    };
  }
  let held = $state.raw<ReturnType<typeof covers> | null>(null);
  const slides = $derived(held ?? covers(isCurrentlyLoaded && touch.current));

  function stepArtwork(direction: 'next' | 'previous') {
    if (!isCurrentlyLoaded || !(direction === 'next' ? controller.hasNext : controller.hasPrevious))
      return false;
    const target = controller.previewStep(direction);
    if (direction === 'next') controller.playNext();
    else controller.playPrevious();
    return target !== null && target.id === held?.[direction]?.id;
  }

  type ShareArtworkSwipeParams = {
    enabled: boolean;
    songId: number | null;
    loadingSongId: number | null;
    onstart: () => void;
    hasPreview: (step: 'next' | 'previous') => boolean;
    onstep: (step: 'next' | 'previous') => boolean;
    onrest: () => void;
  };

  function lazyArtworkSwipe(node: HTMLElement, initial: ShareArtworkSwipeParams) {
    let current = initial;
    let instance: { update(next: ShareArtworkSwipeParams): void; destroy(): void } | null = null;
    let loading = false;
    let destroyed = false;

    function ensureLoaded() {
      if (destroyed || !current.enabled || instance || loading) return;
      loading = true;
      void import('#lib/actions/artwork-swipe.ts')
        .then(({ artworkSwipe }) => {
          if (destroyed) return;
          instance = artworkSwipe(node, current);
        })
        .catch(() => {})
        .finally(() => {
          loading = false;
        });
    }

    ensureLoaded();

    return {
      update(next: ShareArtworkSwipeParams) {
        current = next;
        if (instance) {
          instance.update(next);
        } else {
          ensureLoaded();
        }
      },
      destroy() {
        destroyed = true;
        instance?.destroy();
        instance = null;
      }
    };
  }

  // Mode transitions (mirrors NowPlayingLayout).
  let asideEl = $state<HTMLElement>();
  let playerBlockEl = $state<HTMLElement>();
  let columnEl = $state<HTMLElement>();
  let middleEl = $state<HTMLElement>();
  let artEl = $state<HTMLElement>();
  let readoutEl = $state<HTMLElement>();
  let thumbEl = $state<HTMLElement>();
  let moveFrom: DOMRect | undefined;
  let shownStage: Stage | undefined;
  let shownWide: boolean | undefined;

  $effect.pre(() => {
    const next = stage;
    const isWide = wide;
    untrack(() => {
      moveFrom = undefined;
      if (shownWide !== isWide || next === shownStage) return;
      const from = shownStage === null ? (isWide ? playerBlockEl : artEl) : undefined;
      const to = next === null ? (isWide ? playerBlockEl : thumbEl) : undefined;
      moveFrom = (from ?? to)?.getBoundingClientRect();
    });
  });

  $effect(() => {
    const isWide = wide;
    const next = stage;
    untrack(() => {
      const changed = shownWide === isWide && next !== shownStage;
      if (isWide) {
        if (moveFrom && asideEl && playerBlockEl) glide(asideEl, playerBlockEl, moveFrom);
        if (changed && next && columnEl) arrive(columnEl, shownStage === null);
      } else if (changed) {
        const cover = next === null ? artEl : thumbEl;
        if (moveFrom && cover) glide(cover, cover, moveFrom);
        if (next === null && moveFrom && readoutEl) arrive(readoutEl, false);
        else if (middleEl) arrive(middleEl, false);
      }
      moveFrom = undefined;
      shownStage = next;
      shownWide = isWide;
    });
  });
</script>

{#snippet neighbour(song: ShareAudioTrack, side: 'left' | 'right')}
  <div class="page adjacent absolute inset-0" class:left={side === 'left'}>
    <ShareCover
      artist={song.artist}
      title={song.album ?? song.title}
      coverUrl={song.coverUrl}
      size={wide ? 400 : 360}
      corner={12}
      playing={true}
      class="w-full"
    />
  </div>
{/snippet}

{#snippet coverArt(size: number, className: string, playing = artPlaying)}
  <div class={className} aria-hidden="true">
    <div class="window" class:sliding={held !== null}>
      <div
        class="relative select-none"
        use:lazyArtworkSwipe={{
          enabled: touch.current,
          songId: isCurrentlyLoaded ? (controller.currentSong?.id ?? null) : null,
          loadingSongId: controller.loadingSongId,
          onstart: () => (held = covers(true)),
          hasPreview: (direction) => Boolean(held?.[direction]),
          onstep: stepArtwork,
          onrest: () => (held = null)
        }}
      >
        {#if slides.previous}{@render neighbour(slides.previous, 'left')}{/if}
        <div class="page">
          <ShareCover
            artist={slides.current.artist}
            title={slides.current.title}
            coverUrl={slides.current.coverUrl}
            {size}
            corner={12}
            {playing}
            class="w-full"
          />
        </div>
        {#if slides.next}{@render neighbour(slides.next, 'right')}{/if}
      </div>
    </div>
  </div>
{/snippet}

{#snippet condensedTrackButton()}
  <button
    type="button"
    class="focus-visible:ring-ring relative z-10 flex min-w-0 flex-1 items-center gap-3 rounded-lg py-1 pl-2 text-left focus-visible:ring-2 focus-visible:outline-hidden"
    aria-label={`${trackTitle} by ${trackArtist}. Show the artwork`}
    onclick={onShowArtwork}
  >
    <span class="flex shrink-0" bind:this={thumbEl}>
      <ShareCover
        artist={trackArtist}
        title={albumTitle}
        {coverUrl}
        size={44}
        corner={6}
        class="shrink-0 shadow-[0_2px_8px_rgb(0_0_0/0.35)]!"
      />
    </span>
    <span class="flex min-w-0 flex-col">
      <span class="text-headline truncate">{trackTitle}</span>
      <span class="text-subheadline text-muted-foreground truncate">{trackArtist}</span>
    </span>
  </button>
{/snippet}

{#snippet topBar()}
  <div class="shrink-0 touch-none select-none">
    <div class="flex h-14 items-center gap-1 px-2">
      {#if stage === null && headerLeft}
        {@render headerLeft()}
      {/if}
      {#if stage !== null}
        {#if condensedTitleTag}
          <svelte:element this={condensedTitleTag} class="flex min-w-0 flex-1">
            {@render condensedTrackButton()}
          </svelte:element>
        {:else}
          {@render condensedTrackButton()}
        {/if}
      {:else if headerCenter}
        {@render headerCenter()}
      {:else}
        <div class="flex-1"></div>
      {/if}
      {@render headerRight?.()}
    </div>
  </div>
{/snippet}

<div class="flex h-full max-h-full min-h-0 flex-col" data-drag-ignore={wide || undefined}>
  {#if wide}
    <header class="flex shrink-0 items-center justify-between px-5 pt-3 pb-1">
      {#if headerLeft}
        {@render headerLeft()}
      {:else}
        <div class="w-11 shrink-0"></div>
      {/if}
      {#if headerCenter}
        {@render headerCenter()}
      {:else}
        <div class="flex-1"></div>
      {/if}
      {@render headerRight?.()}
    </header>
    <div
      class={[
        'grid min-h-0 flex-1 gap-12 px-12 pb-8 xl:gap-16',
        playerOnly
          ? 'grid-cols-[minmax(0,560px)] justify-center'
          : 'grid-cols-[minmax(300px,380px)_minmax(0,1fr)] xl:grid-cols-[400px_minmax(0,1fr)]'
      ]}
      data-mh-np-layout={playerOnly ? 'solo' : 'split'}
    >
      <aside
        aria-label={playerLabel}
        class="-mx-12 -mb-8 flex min-h-0 flex-col"
        bind:this={asideEl}
      >
        <div class="no-scrollbar flex min-h-0 flex-1 flex-col overflow-y-auto px-12 pt-6 pb-8">
          {#if hardwareActive}
            <div class="my-auto" bind:this={playerBlockEl}>
              {#snippet art()}{@render coverArt(400, 'w-full', true)}{/snippet}
              {#await import('./ShareHardwareConsole.svelte') then { default: ShareHardwareConsole }}
                <ShareHardwareConsole
                  {controller}
                  {wide}
                  {trackTitle}
                  {isCurrentlyLoaded}
                  {isCurrentlyPlaying}
                  {durationSeconds}
                  {metaLine}
                  {showQueuePreview}
                  {queuePreview}
                  volumeClass="hidden pointer-fine:block"
                  {art}
                  {titleBlock}
                  {transport}
                />
              {/await}
              <div class="mt-4" data-mh-np="modes">{@render bottomRow()}</div>
            </div>
          {:else}
            <div
              class="my-auto flex w-full flex-col"
              data-mh-np="body"
              data-playing={isCurrentlyPlaying || undefined}
              bind:this={playerBlockEl}
            >
              <div data-mh-np="screen">
                {@render coverArt(
                  400,
                  playerOnly
                    ? 'mx-auto w-full max-w-[min(100%,56vh,max(200px,calc(100svh-var(--mh-np-chrome,460px))))]'
                    : 'mx-auto w-full max-w-[min(100%,46vh,max(200px,calc(100svh-var(--mh-np-chrome,460px))))]'
                )}
              </div>
              <div class="mt-6" data-mh-np="readout">
                {@render titleBlock()}
                {#if metaLine}
                  <p class="text-footnote text-muted-foreground mt-1.5 tabular-nums">{metaLine}</p>
                {/if}
              </div>
              <div class="mt-5" data-mh-np="keys">{@render transport()}</div>
              <div class="mt-2" data-mh-np="modes">{@render bottomRow()}</div>
              <div class="mt-4 hidden pointer-fine:block" data-mh-np="volume">
                <ShareVolumeControl {controller} />
              </div>
            </div>
          {/if}
        </div>
      </aside>
      <div class={['flex min-h-0 flex-col pt-2', playerOnly && 'hidden']} bind:this={columnEl}>
        {@render modeContent()}
      </div>
    </div>
  {:else if sideways.current}
    <div
      class="flex h-full min-h-0 w-full flex-col"
      data-mh-np="body"
      data-playing={isCurrentlyPlaying || undefined}
    >
      {@render topBar()}
      <div class="flex min-h-0 flex-1 gap-6 pr-6 pl-4">
        <div class="flex min-h-0 min-w-0 flex-1 flex-col" bind:this={middleEl}>
          {#if stage === null}
            <div
              class="flex min-h-0 flex-1 touch-none items-center justify-center pb-3 select-none"
            >
              <div class="w-[min(100%,calc(100svh-120px))]" data-mh-np="screen" bind:this={artEl}>
                {@render coverArt(360, 'w-full')}
              </div>
            </div>
          {/if}
          {@render modeContent()}
        </div>
        <div
          class="no-scrollbar flex w-[min(360px,max(300px,46%))] shrink-0 flex-col overflow-y-auto pb-2"
        >
          <div class="my-auto">
            {#if stage === null}
              <div class="mb-3" data-mh-np="readout" bind:this={readoutEl}>
                {@render titleBlock()}
              </div>
            {/if}
            <div data-mh-np="keys">{@render transport()}</div>
            <div class="mt-1" data-mh-np="modes">{@render bottomRow()}</div>
          </div>
        </div>
      </div>
    </div>
  {:else}
    {@const showDevice = stage === null && hardwareActive}
    <div
      class="mx-auto flex h-full min-h-0 w-full max-w-xl flex-col"
      data-mh-np="body"
      data-playing={isCurrentlyPlaying || undefined}
    >
      {@render topBar()}

      <div class="np-compact-scroll flex min-h-0 flex-1 flex-col">
        <div class="np-compact-middle flex min-h-0 flex-1 flex-col" bind:this={middleEl}>
          {#if showDevice}
            <div class="flex min-h-0 flex-1 flex-col overflow-y-auto px-4 py-3">
              <div class="my-auto">
                {#snippet art()}{@render coverArt(360, 'w-full', true)}{/snippet}
                {#await import('./ShareHardwareConsole.svelte') then { default: ShareHardwareConsole }}
                  <ShareHardwareConsole
                    {controller}
                    {wide}
                    {trackTitle}
                    {isCurrentlyLoaded}
                    {isCurrentlyPlaying}
                    {durationSeconds}
                    {metaLine}
                    {showQueuePreview}
                    {queuePreview}
                    volumeClass="hidden md:pointer-fine:block"
                    {art}
                    {titleBlock}
                    {transport}
                  />
                {/await}
              </div>
            </div>
          {:else if stage === null}
            <div
              class="np-compact-stage flex min-h-0 flex-1 touch-pan-y flex-col overflow-y-auto px-8 py-2 select-none"
            >
              <div
                class="np-compact-art-stack mx-auto my-auto flex w-full max-w-[min(100%,40svh,329px)] flex-col md:max-w-[min(100%,40svh,440px)]"
              >
                <div class="np-compact-screen" data-mh-np="screen" bind:this={artEl}>
                  {@render coverArt(360, 'w-full')}
                </div>
                <div class="np-compact-readout mt-7" data-mh-np="readout" bind:this={readoutEl}>
                  {@render titleBlock()}
                </div>
              </div>
            </div>
          {/if}
          {@render modeContent()}
        </div>

        <footer class="np-compact-footer shrink-0 px-7 pt-3 pb-2">
          {#if !showDevice}
            <div data-mh-np="keys">{@render transport()}</div>
          {/if}
          <div class="mt-1" data-mh-np="modes">{@render bottomRow()}</div>
          {#if !showDevice}
            <div class="mt-3 hidden md:pointer-fine:block" data-mh-np="volume">
              <ShareVolumeControl {controller} />
            </div>
          {/if}
        </footer>
      </div>
    </div>
  {/if}
</div>

<style>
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

  @media (max-height: 420px) {
    .np-compact-scroll {
      overflow-y: auto;
      touch-action: pan-y;
    }

    .np-compact-middle {
      flex: 1 0 auto;
    }

    .np-compact-stage {
      flex: 0 0 auto;
      overflow-y: visible;
      padding-inline: 1rem;
    }

    .np-compact-art-stack {
      max-width: 100%;
    }

    .np-compact-screen {
      width: 100%;
      max-width: min(100%, 180px);
      margin-inline: auto;
    }

    .np-compact-readout {
      margin-top: 1rem;
    }

    .np-compact-footer {
      padding-inline: 1rem;
    }
  }
</style>
