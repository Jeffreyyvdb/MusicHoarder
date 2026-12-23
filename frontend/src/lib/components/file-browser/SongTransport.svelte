<script lang="ts">
  import {
    FastForward,
    Pause,
    Play,
    Repeat,
    Repeat1,
    Rewind,
    RotateCw,
    Shuffle
  } from '@lucide/svelte';
  import type { Component, Snippet } from 'svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import PlaybackSpinner from '#lib/components/PlaybackSpinner.svelte';
  import { formatSpeedTriggerAriaLabel } from '#lib/components/file-browser/now-playing/playback-speed.ts';
  import Scrubber from './Scrubber.svelte';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { repeatModeAnnouncement } from '#lib/announcements.ts';
  import {
    isPlaybackBusy,
    playbackStatusLabel,
    transportPlayAriaLabel,
    type PlaybackStatus
  } from '#lib/playback-status.ts';
  import { blurAfterPointerClick, cn, transportGlyphClass } from '#lib/utils.ts';

  /**
   * The iOS Now Playing transport: the scrubber, the times UNDER it (elapsed at leading, time
   * remaining at trailing, a format capsule between), then previous / play-pause / next spaced
   * across the width at 56 / 72 / 56pt. Shared by Now Playing and the public share page; parents
   * control width and placement via a wrapper element. With `shuffle`, a five-button row: Shuffle
   * at the leading edge and Repeat at the trailing edge, keeping play/pause centred.
   */
  type Props = {
    /** Whether this transport's track is the one loaded in the player. */
    isActive: boolean;
    isPlaying: boolean;
    /** Track duration in seconds, shown before the track is loaded in the player. */
    fallbackDuration: number;
    onPlayToggle: () => void;
    /** Scrubber, times and a single play/pause — the share page's fullscreen lyrics bar. */
    minimal?: boolean;
    /** "FLAC", "MP3 320": the quality capsule centred between the times (Apple's Lossless badge). */
    format?: string | null;
    /**
     * Keep the speed capsule up at 1× too. For surfaces with no ⋯ menu to reach Playback speed
     * from (the share page); Now Playing shows it only while a non-1× speed is on.
     */
    speedAlways?: boolean;
    /** Inside Now Playing: its menus take the dark media appearance and open above its z-60. */
    media?: boolean;
    /** Show the Shuffle toggle (Now Playing and multi-track album shares). */
    shuffle?: boolean;
    /** Optional pre-play seek handler forwarded to Scrubber when `isActive` is false. */
    onSeek?: (seconds: number) => void;
    /** Optional pre-play Previous handler when `isActive` is false. */
    onPrevious?: () => void;
    /** Optional pre-play Next handler when `isActive` is false. */
    onNext?: () => void;
    /** Pre-play Shuffle state when `isActive` is false. */
    shuffleActive?: boolean;
    /** Optional pre-play Shuffle toggle handler when `isActive` is false. */
    onShuffleToggle?: () => void;
    layout?: Snippet<[scrubber: Snippet, times: Snippet, buttons: Snippet]>;
  };
  const {
    isActive,
    isPlaying,
    fallbackDuration,
    onPlayToggle,
    minimal = false,
    format = null,
    speedAlways = false,
    media = false,
    shuffle = false,
    onSeek,
    onPrevious,
    onNext,
    shuffleActive = false,
    onShuffleToggle,
    layout
  }: Props = $props();

  // Prev/next walk the active playback queue, so they only act while this track is the one loaded
  // in the player unless the parent supplies pre-play callbacks (e.g. an album share before first
  // play). Previous is otherwise always live (it restarts the first item), next while the queue or
  // the radio can supply.
  const canGoPrevious = $derived(isActive ? playerStore.hasPrevious : onPrevious != null);
  const canGoNext = $derived(isActive ? playerStore.hasNext : onNext != null);
  // Shuffle reorders this device's queue, so like prev/next it acts only on the loaded track
  // unless the parent supplies a pre-play toggle.
  const canShuffle = $derived(isActive ? playerStore.shuffleAvailable : onShuffleToggle != null);
  const shuffleOn = $derived(
    isActive ? canShuffle && playerStore.shuffle : Boolean(onShuffleToggle && shuffleActive)
  );
  const canRepeat = $derived(isActive && playerStore.repeatAvailable);
  const repeatMode = $derived(canRepeat ? playerStore.repeat : 'off');
  const repeatOn = $derived(repeatMode !== 'off');
  const repeatLabel = $derived(repeatModeAnnouncement(repeatMode));

  // Not while the music plays on another device: the speed is this device's own (see
  // `playerStore.speedAdjustable`).
  const showSpeed = $derived(
    playerStore.speedAdjustable && (speedAlways || playerStore.playbackRate !== 1)
  );

  const duration = $derived(
    isActive && playerStore.duration > 0 ? playerStore.duration : fallbackDuration
  );
  const elapsed = $derived(isActive ? playerStore.currentTime : 0);
  const remaining = $derived(Math.max(0, duration - elapsed));
  const effectiveStatus = $derived<PlaybackStatus>(
    isActive ? playerStore.playbackStatus : isPlaying ? 'playing' : 'paused'
  );
  const isBusy = $derived(isPlaybackBusy(effectiveStatus));
  const statusLabel = $derived(playbackStatusLabel(effectiveStatus));

  let SpeedMenuComponent = $state.raw<Component<{ media?: boolean; open?: boolean }> | null>(null);
  let speedMenuOpen = $state(false);
  let speedMenuLoading = $state(false);

  function openSpeedMenu() {
    if (SpeedMenuComponent) {
      speedMenuOpen = true;
      return;
    }
    if (speedMenuLoading) return;
    speedMenuLoading = true;
    void import('./SongTransportSpeedMenu.svelte')
      .then((mod) => {
        SpeedMenuComponent = mod.default;
        speedMenuOpen = true;
      })
      .catch(() => {})
      .finally(() => {
        speedMenuLoading = false;
      });
  }

  function formatTime(seconds: number): string {
    if (!Number.isFinite(seconds) || seconds < 0) return '0:00';
    const m = Math.floor(seconds / 60);
    const s = Math.floor(seconds % 60);
    return `${m}:${s.toString().padStart(2, '0')}`;
  }
</script>

{#snippet speedMenu()}
  {#if SpeedMenuComponent}
    <SpeedMenuComponent {media} bind:open={speedMenuOpen} />
  {:else}
    <!-- Lightweight trigger rendered until first click/keyboard open so bits-ui DropdownMenu
         stays out of initial route bundles (e.g. /share/[token]). -->
    <button
      type="button"
      class={cn(
        "text-caption-1 focus-visible:ring-ring relative inline-flex min-h-5 items-center rounded-full px-2 py-0.5 font-semibold tabular-nums after:absolute after:-inset-x-3 after:top-0 after:-bottom-3 after:content-[''] focus-visible:ring-2 focus-visible:outline-hidden",
        playerStore.playbackRate === 1
          ? cn('bg-secondary', media ? 'text-foreground' : 'text-muted-foreground')
          : 'bg-primary/15 text-primary'
      )}
      aria-haspopup="menu"
      aria-expanded={speedMenuOpen}
      aria-busy={speedMenuLoading || undefined}
      aria-label={formatSpeedTriggerAriaLabel(playerStore.playbackRate)}
      title="Playback speed"
      onclick={openSpeedMenu}
      onkeydown={(e) => {
        if (e.key === 'ArrowDown') {
          e.preventDefault();
          openSpeedMenu();
        }
      }}
    >
      {playerStore.playbackRate}×
    </button>
  {/if}
{/snippet}

{#snippet scrubber()}
  <Scrubber {isActive} fallbackDuration={duration} {onSeek} />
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
          class={cn(
            'inline-flex min-h-5 max-w-full items-center rounded-full px-2 py-0.5 font-semibold',
            effectiveStatus === 'failed'
              ? 'bg-destructive/15 text-destructive-text'
              : cn('bg-secondary', media ? 'text-foreground' : 'text-muted-foreground')
          )}
        >
          {statusLabel}
        </span>
      {:else if format}
        <!-- Label-colour text on the capsule: over Now Playing's coloured wash the 72% secondary
           tone on a 14% white fill lands near 4:1, short of what 12px text needs. -->
        <span
          class={cn(
            'bg-secondary inline-flex min-h-5 max-w-full items-center rounded-full px-2 py-0.5 font-semibold tracking-wide',
            media ? 'text-foreground' : 'text-muted-foreground'
          )}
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
  {#if minimal}
    <div class="mt-1 flex items-center justify-center">
      <Button
        variant="ghost"
        size="icon"
        class={cn(transportGlyphClass, 'size-16')}
        onclick={(e) => {
          blurAfterPointerClick(e);
          onPlayToggle();
        }}
        aria-label={transportPlayAriaLabel(effectiveStatus)}
      >
        {#if isBusy}
          <PlaybackSpinner class="size-9" />
        {:else if effectiveStatus === 'failed'}
          <RotateCw class="size-9" strokeWidth={2} />
        {:else if effectiveStatus === 'playing'}
          <Pause class="size-9" fill="currentColor" />
        {:else}
          <Play class="size-9 translate-x-0.5" fill="currentColor" />
        {/if}
      </Button>
    </div>
  {:else}
    <!-- Naked solid glyphs, no disc and no hover wash (a translucent circle reads as a smudge on
       artwork); feedback is press-scale on the glyph itself. Evenly spread, like iOS. Below 300px
       inline width, scale controls to 44px/56px. -->
    <div class="@container mt-2 flex items-center justify-evenly" data-mh-rocker>
      {#if shuffle}
        <!-- On: a dot under the glyph (Spotify's), so the state is not colour alone, and the green
           Now Playing keeps for live state (the liked heart's): its --primary is white there, since
           the brand green cannot hold contrast over every cover. -->
        <Button
          variant="ghost"
          size="icon"
          class={cn(
            transportGlyphClass,
            'relative size-11 disabled:opacity-30 @max-[300px]:size-[44px]',
            shuffleOn &&
              'text-[var(--np-liked,var(--primary))] hover:text-[var(--np-liked,var(--primary))]'
          )}
          onclick={(e) => {
            blurAfterPointerClick(e);
            if (isActive) playerStore.toggleShuffle();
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
        </Button>
      {/if}
      <Button
        variant="ghost"
        size="icon"
        class={cn(transportGlyphClass, 'size-14 disabled:opacity-30 @max-[300px]:size-[44px]')}
        onclick={(e) => {
          blurAfterPointerClick(e);
          if (isActive) playerStore.playPrevious();
          else onPrevious?.();
        }}
        disabled={!canGoPrevious}
        aria-label="Previous track"
      >
        <Rewind class="size-8 @max-[300px]:size-[28px]" fill="currentColor" />
      </Button>
      <Button
        variant="ghost"
        size="icon"
        class={cn(transportGlyphClass, 'size-[72px] @max-[300px]:size-[56px]')}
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
      </Button>
      <Button
        variant="ghost"
        size="icon"
        class={cn(transportGlyphClass, 'size-14 disabled:opacity-30 @max-[300px]:size-[44px]')}
        onclick={(e) => {
          blurAfterPointerClick(e);
          if (isActive) playerStore.playNext();
          else onNext?.();
        }}
        disabled={!canGoNext}
        aria-label="Next track"
      >
        <FastForward class="size-8 @max-[300px]:size-[28px]" fill="currentColor" />
      </Button>
      {#if shuffle}
        <Button
          variant="ghost"
          size="icon"
          class={cn(
            transportGlyphClass,
            'relative size-11 disabled:opacity-30 @max-[300px]:size-[44px]',
            repeatOn &&
              'text-[var(--np-liked,var(--primary))] hover:text-[var(--np-liked,var(--primary))]'
          )}
          onclick={(e) => {
            blurAfterPointerClick(e);
            if (!isActive) return;
            const previous = playerStore.repeat;
            playerStore.cycleRepeat();
            if (playerStore.repeat !== previous) {
              liveAnnouncer.announce(repeatModeAnnouncement(playerStore.repeat), {
                politeness: 'polite',
                channel: 'playback-repeat'
              });
            }
          }}
          disabled={!canRepeat}
          data-active={repeatOn ? '' : undefined}
          aria-label={repeatLabel}
          title={repeatLabel}
        >
          {#if repeatMode === 'one'}
            <Repeat1 class="size-6 @max-[300px]:size-[24px]" />
          {:else}
            <Repeat class="size-6 @max-[300px]:size-[24px]" />
          {/if}
          {#if repeatOn}
            <span
              aria-hidden="true"
              class="absolute bottom-0.5 left-1/2 size-1 -translate-x-1/2 rounded-full bg-current"
            ></span>
          {/if}
        </Button>
      {/if}
    </div>
  {/if}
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
