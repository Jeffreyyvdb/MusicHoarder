<script lang="ts" module>
  /** A volume change to show: the new level, and a key that changes on every press. */
  export type VolumeHint = { level: number; key: number };
  /** A skip burst to show: its running total in signed seconds, and a key per press. */
  export type SkipHint = { total: number; key: number };
</script>

<script lang="ts">
  import {
    ChevronsLeft,
    ChevronsRight,
    FastForward,
    Volume1,
    Volume2,
    VolumeX,
    X
  } from '@lucide/svelte';
  import { fade } from 'svelte/transition';
  import { videoSkipAnnouncement, videoVolumeAnnouncement } from '#lib/announcements.ts';
  import { formatElapsed } from '#lib/formatters.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { cn } from '#lib/utils.ts';

  // What the video player says on the picture, as YouTube does: the volume level after Arrow
  // Up/Down, the seconds a skip burst has added up to on the side it went, "2×" while the picture or
  // Space is held, a spinner when loading takes a while, and where a video resumed. Only the resume
  // chip takes a tap; everything else lets taps through to the picture.
  let {
    volume,
    skip,
    holding,
    loading,
    resumedAt,
    visible = true,
    onStartOver,
    onDismiss,
    onFocusChange,
    onHoverChange
  }: {
    volume: VolumeHint | null;
    skip: SkipHint | null;
    holding: boolean;
    loading: boolean;
    resumedAt: number | null;
    visible?: boolean;
    onStartOver: () => void;
    onDismiss?: () => void;
    onFocusChange?: (focused: boolean) => void;
    onHoverChange?: (hovered: boolean) => void;
  } = $props();

  let lastVolumeKey: number | null = null;
  $effect(() => {
    if (!volume) {
      lastVolumeKey = null;
      return;
    }
    if (volume.key === lastVolumeKey) return;
    lastVolumeKey = volume.key;
    liveAnnouncer.announce(videoVolumeAnnouncement(volume.level), {
      politeness: 'polite',
      channel: 'video-osd-volume',
      throttleMs: 250
    });
  });

  let lastSkipKey: number | null = null;
  $effect(() => {
    if (!skip || skip.total === 0) {
      lastSkipKey = null;
      return;
    }
    if (skip.key === lastSkipKey) return;
    lastSkipKey = skip.key;
    const message = videoSkipAnnouncement(skip.total);
    if (message) {
      liveAnnouncer.announce(message, {
        politeness: 'polite',
        channel: 'video-osd-skip',
        throttleMs: 250
      });
    }
  });

  let wasHolding = false;
  $effect(() => {
    if (holding && !wasHolding) {
      liveAnnouncer.announce('2× speed', {
        politeness: 'polite',
        channel: 'video-osd-state',
        throttleMs: 400
      });
    }
    wasHolding = holding;
  });

  let wasLoading = false;
  $effect(() => {
    if (loading && !wasLoading) {
      liveAnnouncer.announce('Loading video…', {
        politeness: 'polite',
        channel: 'video-osd-state',
        throttleMs: 400
      });
    }
    wasLoading = loading;
  });

  function onChipKeyDown(e: KeyboardEvent) {
    if (e.key === 'Escape' && onDismiss) {
      e.preventDefault();
      e.stopPropagation();
      onDismiss();
    }
  }
</script>

{#if holding}
  <div
    transition:fade={{ duration: 120 }}
    class="pointer-events-none absolute inset-x-0 top-[max(0.75rem,env(safe-area-inset-top))] z-20 flex justify-center"
  >
    <span
      class="text-subheadline flex items-center gap-1 rounded-full bg-black/70 px-3 py-1 font-semibold text-white"
    >
      2× <FastForward class="size-4" fill="currentColor" aria-hidden="true" />
    </span>
  </div>
{/if}

{#if volume}
  {#key volume.key}
    <div
      out:fade={{ duration: 200 }}
      class="pointer-events-none absolute inset-x-0 top-1/2 z-20 flex -translate-y-1/2 justify-center"
    >
      <span
        class="text-subheadline flex items-center gap-2 rounded-full bg-black/70 px-4 py-2 font-semibold text-white tabular-nums"
      >
        {#if volume.level === 0}
          <VolumeX class="size-5" aria-hidden="true" />
        {:else if volume.level < 0.5}
          <Volume1 class="size-5" aria-hidden="true" />
        {:else}
          <Volume2 class="size-5" aria-hidden="true" />
        {/if}
        <span class="relative h-1 w-20 overflow-hidden rounded-full bg-white/30" aria-hidden="true">
          <span
            class="absolute inset-0 origin-left rounded-full bg-white"
            style="transform: scaleX({volume.level})"
          ></span>
        </span>
        <span class="w-10 text-right">{Math.round(volume.level * 100)}%</span>
      </span>
    </div>
  {/key}
{/if}

{#if skip && skip.total !== 0}
  {#key skip.key}
    <div
      out:fade={{ duration: 200 }}
      class={cn(
        'pointer-events-none absolute inset-y-0 z-20 flex w-1/3 items-center justify-center',
        skip.total < 0
          ? 'left-0 rounded-r-[50%] bg-linear-to-r from-white/20 to-transparent'
          : 'right-0 rounded-l-[50%] bg-linear-to-l from-white/20 to-transparent'
      )}
    >
      <span class="flex flex-col items-center gap-0.5 text-white [text-shadow:0_1px_4px_#000]">
        {#if skip.total < 0}
          <ChevronsLeft class="size-7" aria-hidden="true" />
        {:else}
          <ChevronsRight class="size-7" aria-hidden="true" />
        {/if}
        <span class="text-footnote font-semibold">
          {Math.abs(skip.total)} seconds
        </span>
      </span>
    </div>
  {/key}
{/if}

{#if loading}
  <div
    in:fade={{ duration: 150 }}
    class="pointer-events-none absolute inset-0 z-[15] flex items-center justify-center"
    aria-hidden="true"
  >
    <span
      class="size-12 animate-spin rounded-full border-4 border-white/25 border-t-white motion-reduce:animate-none"
    ></span>
  </div>
{/if}

{#if resumedAt !== null}
  <div
    data-drag-ignore
    role="group"
    aria-label="Resume playback"
    transition:fade={{ duration: 150 }}
    class={cn(
      'absolute top-[max(0.75rem,env(safe-area-inset-top))] right-3 z-30 flex items-center gap-1 rounded-full bg-black/75 py-1 pr-1 pl-3 text-white transition-opacity duration-200',
      visible ? 'opacity-100' : 'pointer-events-none opacity-0'
    )}
    onfocusin={() => onFocusChange?.(true)}
    onfocusout={(e) => {
      if (!e.currentTarget.contains(e.relatedTarget as Node | null)) onFocusChange?.(false);
    }}
    onpointerenter={(e) => {
      if (e.pointerType !== 'touch') onHoverChange?.(true);
    }}
    onpointerleave={(e) => {
      if (e.pointerType !== 'touch') onHoverChange?.(false);
    }}
  >
    <span class="text-footnote">Resumed at {formatElapsed(resumedAt)}</span>
    <button
      type="button"
      class="text-footnote rounded-full px-2.5 py-1.5 font-semibold underline-offset-2 hover:underline focus-visible:outline-2 focus-visible:outline-white"
      onclick={onStartOver}
      onkeydown={onChipKeyDown}
    >
      Start over
    </button>
    {#if onDismiss}
      <button
        type="button"
        class="flex size-7 items-center justify-center rounded-full text-white/80 hover:bg-white/15 hover:text-white focus-visible:outline-2 focus-visible:outline-white"
        onclick={onDismiss}
        onkeydown={onChipKeyDown}
        aria-label="Dismiss resume notice"
      >
        <X class="size-4" aria-hidden="true" />
      </button>
    {/if}
  </div>
{/if}
