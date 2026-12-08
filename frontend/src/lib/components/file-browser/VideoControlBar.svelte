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
  import { Button } from '#lib/components/ui/button/index.ts';
  import { formatDuration, formatElapsed } from '#lib/formatters.ts';
  import { parseLrc } from '#lib/lyrics/parse-lrc.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { blurAfterPointerClick, cn, transportGlyphClass } from '#lib/utils.ts';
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

  let scrub = $state<{ time: number; ratio: number } | null>(null);
  const lyricLines = $derived(parseLrc(syncedLyrics ?? ''));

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
    'absolute inset-x-0 bottom-0 z-10 bg-gradient-to-t from-black/85 via-black/55 to-transparent transition-opacity duration-200',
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
    {#if scrub && isCurrent}
      <div
        class="pointer-events-none absolute bottom-full z-20 mb-3 -translate-x-1/2"
        style:left="clamp(6rem, {scrub.ratio * 100}%, calc(100% - 6rem))"
      >
        <VideoScrubPreview src={previewSrc} time={scrub.time} {offsetS} line={lineAt(scrub.time)} />
      </div>
    {/if}
    <Scrubber
      isActive={isCurrent}
      {fallbackDuration}
      onscrub={(at) => {
        scrub = at;
        onScrub(at);
      }}
    />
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
            playerStore.playPrevious();
          }}
          disabled={!isCurrent || !playerStore.hasPrevious}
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
            playerStore.playNext();
          }}
          disabled={!isCurrent || !playerStore.hasNext}
          aria-label="Next track"
        >
          <FastForward class="size-6" fill="currentColor" />
        </Button>
      {/if}
      <span class="text-caption-1 text-foreground shrink-0 px-1 tabular-nums">
        {isCurrent ? formatElapsed(playerStore.currentTime) : '0:00'}
        <span class="text-muted-foreground">/ {formatDuration(duration)}</span>
      </span>
      <span class="flex-1"></span>
      {#if lyrics}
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
          aria-label={pip.active ? 'Exit picture-in-picture' : 'Picture-in-picture'}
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
