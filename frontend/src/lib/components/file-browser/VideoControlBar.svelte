<script lang="ts">
  import {
    FastForward,
    Maximize,
    Minimize,
    MessageSquareQuote,
    Pause,
    PictureInPicture2,
    Play,
    Rewind
  } from '@lucide/svelte';
  import { untrack } from 'svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { formatDuration, formatElapsed } from '#lib/formatters.ts';
  import { parseLrc } from '#lib/lyrics/parse-lrc.ts';
  import type { SharePlaybackBridge } from '#lib/share-playback-bridge.ts';
  import { glassSeek } from '#lib/glass/glass-controls.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { blurAfterPointerClick, cn, transportGlyphClass } from '#lib/utils.ts';
  import {
    createScrubPreviewState,
    dismissScrubPreview as dismissScrubPreviewState,
    resetScrubPreview,
    scrubPreviewDrag,
    scrubPreviewEnterOverlay,
    scrubPreviewEnterRegion,
    scrubPreviewHover,
    scrubPreviewLeaveOverlay,
    scrubPreviewLeaveRegion,
    type ScrubPosition,
    type ScrubPreviewState
  } from '#lib/video-player/chrome.ts';
  import type { MediaAvailability } from './now-playing/media-availability.ts';
  import Scrubber from './Scrubber.svelte';
  import VideoScrubPreview from './VideoScrubPreview.svelte';

  // The music-video player's control bar, YouTube's: the scrubber, with a frame preview and the
  // lyric line sung there over the point it is aimed at, then play/pause (and Previous/Next in
  // fullscreen), the time, and the lyrics, picture-in-picture and fullscreen keys. A key the
  // picture cannot offer right now is passed as null and left out.
  let {
    expanded,
    visible,
    isCurrent,
    playing,
    playback,
    fallbackDuration,
    duration,
    previewSrc,
    offsetS,
    syncedLyrics,
    lyrics,
    pip,
    onToggleFullscreen,
    onTogglePlayback,
    onScrub,
    onFocusChange
  }: {
    expanded: boolean;
    visible: boolean;
    isCurrent: boolean;
    playing: boolean;
    playback?: SharePlaybackBridge;
    fallbackDuration: number;
    duration: number;
    previewSrc: string;
    offsetS: number;
    syncedLyrics?: string;
    lyrics: { visible: boolean; availability: MediaAvailability; toggle: () => void } | null;
    pip: { active: boolean; toggle: () => Promise<void> } | null;
    onToggleFullscreen: (() => void) | null;
    onTogglePlayback: () => void;
    onScrub: (at: { time: number; ratio: number } | null) => void;
    onFocusChange?: (focused: boolean) => void;
  } = $props();

  const player = $derived(playback ?? playerStore);
  let scrubPreview = $state<ScrubPreviewState>(createScrubPreviewState());
  let scrubDragging = false;
  const lyricLines = $derived(parseLrc(syncedLyrics ?? ''));

  function applyScrubPreview(next: ScrubPreviewState) {
    const prevPosition = scrubPreview.position;
    scrubPreview = next;
    if (next.position !== prevPosition) {
      onScrub(next.position);
    }
  }

  function clearScrubPreview() {
    untrack(() => {
      scrubDragging = false;
      if (
        scrubPreview.position === null &&
        !scrubPreview.previewHovered &&
        !scrubPreview.dismissed
      ) {
        return;
      }
      applyScrubPreview(resetScrubPreview());
    });
  }

  export function dismissScrubPreview(): boolean {
    const result = dismissScrubPreviewState(scrubPreview);
    if (!result.dismissed) return false;
    scrubDragging = false;
    applyScrubPreview(result.next);
    return true;
  }

  function handleScrub(at: ScrubPosition | null, dragging = false) {
    if (at === null) {
      scrubDragging = false;
      applyScrubPreview(resetScrubPreview());
      return;
    }
    scrubDragging = dragging;
    applyScrubPreview(
      dragging ? scrubPreviewDrag(scrubPreview, at) : scrubPreviewHover(scrubPreview, at)
    );
  }

  let lastPreviewSrc = untrack(() => previewSrc);
  $effect(() => {
    if (previewSrc !== lastPreviewSrc) {
      lastPreviewSrc = previewSrc;
      clearScrubPreview();
    }
  });

  $effect(() => {
    if (!isCurrent || !visible) {
      clearScrubPreview();
    }
  });

  function lineAt(time: number): string | null {
    const ms = time * 1000;
    let text: string | null = null;
    for (const line of lyricLines) {
      if (line.timeMs > ms) break;
      text = line.text || null;
    }
    return text;
  }
</script>

<!-- The scrubber seeks the audio master, so the picture follows through the sync effect. -->
<div
  data-drag-ignore
  class={cn(
    'absolute inset-x-0 bottom-0 z-10 bg-linear-to-t from-black/85 via-black/55 to-transparent transition-opacity duration-200',
    expanded
      ? 'px-4 pt-10 pb-[max(0.75rem,env(safe-area-inset-bottom))] sm:px-8'
      : 'px-3 pt-8 pb-1',
    visible ? 'opacity-100' : 'pointer-events-none opacity-0'
  )}
  onfocusin={() => onFocusChange?.(true)}
  onfocusout={(e) => {
    if (!e.currentTarget.contains(e.relatedTarget as Node | null)) onFocusChange?.(false);
  }}
>
  <div class={cn('relative mx-auto w-full', expanded && 'max-w-4xl')}>
    <div
      role="presentation"
      class="relative"
      onpointerenter={(e) => {
        if (e.pointerType === 'mouse') {
          scrubPreview = scrubPreviewEnterRegion(scrubPreview);
        }
      }}
      onpointerleave={(e) => {
        if (e.pointerType === 'mouse' && !scrubDragging && e.buttons === 0) {
          applyScrubPreview(scrubPreviewLeaveRegion());
        }
      }}
      onpointerup={() => {
        scrubDragging = false;
      }}
      onpointercancel={() => {
        scrubDragging = false;
      }}
    >
      {#if scrubPreview.position && isCurrent}
        <div
          role="presentation"
          class="absolute bottom-full z-20 -translate-x-1/2 pb-3"
          style:left="clamp(6rem, {scrubPreview.position.ratio * 100}%, calc(100% - 6rem))"
          onpointerenter={(e) => {
            if (e.pointerType === 'mouse') {
              scrubPreview = scrubPreviewEnterOverlay(scrubPreview);
            }
          }}
          onpointerleave={(e) => {
            if (e.pointerType === 'mouse') {
              scrubPreview = scrubPreviewLeaveOverlay(scrubPreview);
            }
          }}
        >
          <VideoScrubPreview
            src={previewSrc}
            time={scrubPreview.position.time}
            {offsetS}
            line={lineAt(scrubPreview.position.time)}
          />
        </div>
      {/if}
      <Scrubber
        {player}
        glass={glassSeek}
        isActive={isCurrent}
        {fallbackDuration}
        onscrub={handleScrub}
        onScrubLeave={() => {}}
      />
    </div>
    <div class={cn('flex items-center', expanded ? 'mt-1 gap-3' : 'gap-1')}>
      <Button
        variant="ghost"
        size="icon"
        class={cn(transportGlyphClass, expanded ? 'size-11' : 'size-10')}
        onclick={(e) => {
          blurAfterPointerClick(e);
          onTogglePlayback();
        }}
        aria-label={playing ? 'Pause' : 'Play'}
        title={playing ? 'Pause (K)' : 'Play (K)'}
      >
        {#if playing}
          <Pause class={expanded ? 'size-6' : 'size-5'} fill="currentColor" />
        {:else}
          <Play class={cn('translate-x-px', expanded ? 'size-6' : 'size-5')} fill="currentColor" />
        {/if}
      </Button>
      {#if expanded}
        <Button
          variant="ghost"
          size="icon"
          class={cn(transportGlyphClass, 'size-11 disabled:opacity-30')}
          onclick={(e) => {
            blurAfterPointerClick(e);
            player.playPrevious();
          }}
          disabled={!isCurrent || !player.hasPrevious}
          aria-label="Previous track"
        >
          <Rewind class="size-6" fill="currentColor" />
        </Button>
        <Button
          variant="ghost"
          size="icon"
          class={cn(transportGlyphClass, 'size-11 disabled:opacity-30')}
          onclick={(e) => {
            blurAfterPointerClick(e);
            player.playNext();
          }}
          disabled={!isCurrent || !player.hasNext}
          aria-label="Next track"
        >
          <FastForward class="size-6" fill="currentColor" />
        </Button>
      {/if}
      <span class="text-caption-1 text-foreground shrink-0 px-1 tabular-nums">
        {isCurrent ? formatElapsed(player.currentTime) : '0:00'}
        <span class="text-muted-foreground">/ {formatDuration(duration)}</span>
      </span>
      <span class="flex-1"></span>
      {#if lyrics}
        <!-- oxlint-disable-next-line local/no-dynamic-aria-label-with-pressed -- label stays static "Lyrics" when enabled; only appends unavailability reason when disabled -->
        <Button
          variant="ghost"
          size="icon"
          class={cn(
            transportGlyphClass,
            'shrink-0 disabled:opacity-40 aria-pressed:bg-white aria-pressed:text-black',
            expanded ? 'size-11' : 'size-10'
          )}
          aria-label={lyrics.availability === 'none' ? 'Lyrics — none available here' : 'Lyrics'}
          aria-pressed={lyrics.visible}
          disabled={lyrics.availability === 'none'}
          onclick={(e) => {
            blurAfterPointerClick(e);
            lyrics.toggle();
          }}
          title={lyrics.availability === 'none' ? 'Lyrics — none available here' : 'Lyrics'}
        >
          <MessageSquareQuote class="size-5" />
        </Button>
      {/if}
      {#if pip}
        <Button
          variant="ghost"
          size="icon"
          class={cn(transportGlyphClass, 'shrink-0', expanded ? 'size-11' : 'size-10')}
          aria-label="Picture-in-picture"
          aria-pressed={pip.active}
          title="Picture-in-picture (I)"
          onclick={(e) => {
            blurAfterPointerClick(e);
            void pip.toggle();
          }}
        >
          <PictureInPicture2 class="size-5" />
        </Button>
      {/if}
      {#if onToggleFullscreen}
        <Button
          variant="ghost"
          size="icon"
          data-video-fullscreen=""
          class={cn(transportGlyphClass, 'shrink-0', expanded ? 'size-11' : 'size-10')}
          onclick={(e) => {
            blurAfterPointerClick(e);
            onToggleFullscreen();
          }}
          aria-label={expanded ? 'Exit fullscreen' : 'Watch fullscreen'}
          title={expanded ? 'Exit fullscreen (Esc)' : 'Watch fullscreen (F)'}
        >
          {#if expanded}
            <Minimize class="size-5" />
          {:else}
            <Maximize class="size-5" />
          {/if}
        </Button>
      {/if}
    </div>
  </div>
</div>
