<script lang="ts">
  import { FastForward, Pause, Play, Rewind, RotateCw, Shuffle } from '@lucide/svelte';
  import type { Component, Snippet } from 'svelte';
  import PlaybackSpinner from '#lib/components/PlaybackSpinner.svelte';
  import { formatSpeedTriggerAriaLabel } from '#lib/components/file-browser/now-playing/playback-speed.ts';
  import {
    isPlaybackBusy,
    playbackStatusLabel,
    transportPlayAriaLabel,
    type PlaybackStatus
  } from '#lib/playback-status.ts';
  import type { SharePlaybackBridge } from '#lib/share-playback-bridge.ts';
  import type { ShareAudioController } from './share-audio-controller.svelte.ts';
  import ShareScrubber from './ShareScrubber.svelte';

  type Props = {
    controller: ShareAudioController;
    isActive: boolean;
    isPlaying: boolean;
    fallbackDuration: number;
    onPlayToggle: () => void;
    format?: string | null;
    media?: boolean;
    shuffle?: boolean;
    onSeek?: (seconds: number) => void;
    onPrevious?: () => void;
    onNext?: () => void;
    shuffleActive?: boolean;
    onShuffleToggle?: () => void;
    layout?: Snippet<[scrubber: Snippet, times: Snippet, buttons: Snippet]>;
  };

  const {
    controller,
    isActive,
    isPlaying,
    fallbackDuration,
    onPlayToggle,
    format = null,
    media = false,
    shuffle = false,
    onSeek,
    onPrevious,
    onNext,
    shuffleActive = false,
    onShuffleToggle,
    layout
  }: Props = $props();

  const canGoPrevious = $derived(isActive ? controller.hasPrevious : onPrevious != null);
  const canGoNext = $derived(isActive ? controller.hasNext : onNext != null);
  const canShuffle = $derived(isActive ? controller.shuffleAvailable : onShuffleToggle != null);
  const shuffleOn = $derived(
    isActive ? canShuffle && controller.shuffle : Boolean(onShuffleToggle && shuffleActive)
  );
  const showSpeed = $derived(controller.speedAdjustable && controller.playbackRate !== 1);

  const duration = $derived(
    isActive && controller.duration > 0 ? controller.duration : fallbackDuration
  );
  const elapsed = $derived(isActive ? controller.currentTime : 0);
  const remaining = $derived(Math.max(0, duration - elapsed));
  const effectiveStatus = $derived<PlaybackStatus>(
    isActive ? controller.playbackStatus : isPlaying ? 'playing' : 'paused'
  );
  const isBusy = $derived(isPlaybackBusy(effectiveStatus));
  const statusLabel = $derived(playbackStatusLabel(effectiveStatus));

  let SpeedMenuComponent = $state.raw<Component<{
    media?: boolean;
    open?: boolean;
    playback?: SharePlaybackBridge;
  }> | null>(null);
  let speedMenuOpen = $state(false);
  let speedMenuLoading = $state(false);

  function openSpeedMenu() {
    if (SpeedMenuComponent) {
      speedMenuOpen = true;
      return;
    }
    if (speedMenuLoading) return;
    speedMenuLoading = true;
    void import('#lib/components/file-browser/SongTransportSpeedMenu.svelte')
      .then((mod) => {
        SpeedMenuComponent = mod.default;
        speedMenuOpen = true;
      })
      .catch(() => {})
      .finally(() => {
        speedMenuLoading = false;
      });
  }

  function blurAfterPointerClick(event: MouseEvent): void {
    if (event.detail > 0) (event.currentTarget as HTMLElement | null)?.blur();
  }

  function formatTime(seconds: number): string {
    if (!Number.isFinite(seconds) || seconds < 0) return '0:00';
    const m = Math.floor(seconds / 60);
    const s = Math.floor(seconds % 60);
    return `${m}:${s.toString().padStart(2, '0')}`;
  }

  const glyphButtonBase =
    'focus-ring text-foreground hover:text-foreground inline-flex shrink-0 items-center justify-center rounded-full border border-transparent bg-transparent transition-transform duration-100 ease-out select-none hover:bg-transparent active:scale-90 focus-visible:border-transparent disabled:pointer-events-none disabled:opacity-30 dark:hover:bg-transparent [&_svg]:pointer-events-none [&_svg]:shrink-0';
</script>

{#snippet speedMenu()}
  {#if SpeedMenuComponent}
    <SpeedMenuComponent {media} bind:open={speedMenuOpen} playback={controller} />
  {:else}
    <button
      type="button"
      class={[
        "text-caption-1 focus-visible:ring-ring relative inline-flex min-h-5 items-center rounded-full px-2 py-0.5 font-semibold tabular-nums after:absolute after:-inset-x-3 after:top-0 after:-bottom-3 after:content-[''] focus-visible:ring-2 focus-visible:outline-hidden",
        controller.playbackRate === 1
          ? ['bg-secondary', media ? 'text-foreground' : 'text-muted-foreground']
          : 'bg-primary/15 text-primary'
      ]}
      aria-haspopup="menu"
      aria-expanded={speedMenuOpen}
      aria-busy={speedMenuLoading || undefined}
      aria-label={formatSpeedTriggerAriaLabel(controller.playbackRate)}
      title="Playback speed"
      onclick={openSpeedMenu}
      onkeydown={(e) => {
        if (e.key === 'ArrowDown') {
          e.preventDefault();
          openSpeedMenu();
        }
      }}
    >
      {controller.playbackRate}×
    </button>
  {/if}
{/snippet}

{#snippet scrubber()}
  <ShareScrubber {controller} {isActive} fallbackDuration={duration} {onSeek} />
{/snippet}

{#snippet times()}
  <div
    class="text-caption-1 text-muted-foreground mt-1.5 flex flex-wrap items-center justify-between gap-x-2 gap-y-1 font-medium tabular-nums"
  >
    <span class="min-w-0 shrink-0">{formatTime(elapsed)}</span>
    <span
      data-mh-capsules
      class="flex min-w-0 flex-1 flex-wrap items-center justify-center gap-1.5"
    >
      {#if statusLabel}
        <span
          class={[
            'inline-flex min-h-5 max-w-full items-center rounded-full px-2 py-0.5 font-semibold',
            effectiveStatus === 'failed'
              ? 'bg-destructive/15 text-destructive-text'
              : ['bg-secondary', media ? 'text-foreground' : 'text-muted-foreground']
          ]}
        >
          {statusLabel}
        </span>
      {:else if format}
        <span
          class={[
            'bg-secondary inline-flex min-h-5 max-w-full items-center rounded-full px-2 py-0.5 font-semibold tracking-wide',
            media ? 'text-foreground' : 'text-muted-foreground'
          ]}
        >
          {format}
        </span>
      {/if}
      {#if showSpeed}
        {@render speedMenu()}
      {/if}
    </span>
    <span class="min-w-0 shrink-0 text-right">
      <span aria-hidden="true">−{formatTime(remaining)}</span>
      <span class="sr-only">{formatTime(remaining)} remaining</span>
    </span>
  </div>
{/snippet}

{#snippet buttons()}
  <div class="@container mt-2 flex items-center justify-evenly" data-mh-rocker>
    {#if shuffle}
      <button
        type="button"
        class={[
          glyphButtonBase,
          'relative size-11 @max-[300px]:size-[44px]',
          shuffleOn &&
            'text-[var(--np-liked,var(--primary))] hover:text-[var(--np-liked,var(--primary))]'
        ]}
        onclick={(e) => {
          blurAfterPointerClick(e);
          if (isActive) controller.toggleShuffle();
          else onShuffleToggle?.();
        }}
        disabled={!canShuffle}
        aria-label="Shuffle"
        aria-pressed={shuffleOn}
        title={shuffleOn ? 'Shuffle on' : 'Shuffle off'}
      >
        <Shuffle class="size-6 @max-[300px]:size-[24px]" />
        {#if shuffleOn}
          <span
            aria-hidden="true"
            class="absolute bottom-0.5 left-1/2 size-1 -translate-x-1/2 rounded-full bg-current"
          ></span>
        {/if}
      </button>
    {/if}
    <button
      type="button"
      class={[glyphButtonBase, 'size-14 @max-[300px]:size-[44px]']}
      onclick={(e) => {
        blurAfterPointerClick(e);
        if (isActive) controller.playPrevious();
        else onPrevious?.();
      }}
      disabled={!canGoPrevious}
      aria-label="Previous track"
    >
      <Rewind class="size-8 @max-[300px]:size-[28px]" fill="currentColor" />
    </button>
    <button
      type="button"
      class={[glyphButtonBase, 'size-[72px] @max-[300px]:size-[56px]']}
      onclick={(e) => {
        blurAfterPointerClick(e);
        onPlayToggle();
      }}
      aria-label={transportPlayAriaLabel(effectiveStatus)}
    >
      {#if isBusy}
        <PlaybackSpinner class="size-11 @max-[300px]:size-[36px]" />
      {:else if effectiveStatus === 'failed'}
        <RotateCw class="size-11 @max-[300px]:size-[36px]" strokeWidth={2} />
      {:else if effectiveStatus === 'playing'}
        <Pause class="size-11 @max-[300px]:size-[36px]" fill="currentColor" />
      {:else}
        <Play class="size-11 translate-x-0.5 @max-[300px]:size-[36px]" fill="currentColor" />
      {/if}
    </button>
    <button
      type="button"
      class={[glyphButtonBase, 'size-14 @max-[300px]:size-[44px]']}
      onclick={(e) => {
        blurAfterPointerClick(e);
        if (isActive) controller.playNext();
        else onNext?.();
      }}
      disabled={!canGoNext}
      aria-label="Next track"
    >
      <FastForward class="size-8 @max-[300px]:size-[28px]" fill="currentColor" />
    </button>
    {#if shuffle}
      <span class="size-11 @max-[300px]:hidden" aria-hidden="true" data-mh-decor="transport-spacer"
      ></span>
    {/if}
  </div>
{/snippet}

{#if layout}
  {@render layout(scrubber, times, buttons)}
{:else}
  {@render scrubber()}
  {@render times()}
  {@render buttons()}
{/if}
<span class="sr-only" role="status" aria-live="polite" aria-atomic="true">
  {statusLabel ?? ''}
</span>
