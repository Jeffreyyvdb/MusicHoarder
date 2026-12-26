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
  import type { Snippet } from 'svelte';
  import { formatElapsed } from '#lib/formatters.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import PlaybackSpinner from '#lib/components/PlaybackSpinner.svelte';
  import Scrubber from './Scrubber.svelte';
  import SongTransportSleepTimerPill from './SongTransportSleepTimerPill.svelte';
  import SongTransportSpeedMenu from './SongTransportSpeedMenu.svelte';
  import { glassSeek } from '#lib/glass/glass-controls.svelte.ts';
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
   * across the width at 56 / 72 / 56pt. Parents control width and placement via a wrapper
   * element. With `shuffle`, a five-button row: Shuffle at the leading edge and Repeat at the
   * trailing edge, keeping play/pause centred.
   */
  type Props = {
    /** Whether this transport's track is the one loaded in the player. */
    isActive: boolean;
    isPlaying: boolean;
    /** Track duration in seconds, shown before the track is loaded in the player. */
    fallbackDuration: number;
    onPlayToggle: () => void;
    /** "FLAC", "MP3 320": the quality capsule centred between the times (Apple's Lossless badge). */
    format?: string | null;
    /** Inside Now Playing: its menus take the dark media appearance and open above its z-60. */
    media?: boolean;
    /** Show the Shuffle toggle (Now Playing and multi-track album shares). */
    shuffle?: boolean;
    layout?: Snippet<[scrubber: Snippet, times: Snippet, buttons: Snippet]>;
  };
  const {
    isActive,
    isPlaying,
    fallbackDuration,
    onPlayToggle,
    format = null,
    media = false,
    shuffle = false,
    layout
  }: Props = $props();

  // Prev/next walk the active playback queue, so they only act while this track is the one loaded
  // in the player. Previous is otherwise always live (it restarts the first item), next while the
  // queue or the radio can supply.
  const canGoPrevious = $derived(isActive && playerStore.hasPrevious);
  const canGoNext = $derived(isActive && playerStore.hasNext);
  // Shuffle reorders this device's queue, so like prev/next it acts only on the loaded track.
  const canShuffle = $derived(isActive && playerStore.shuffleAvailable);
  const shuffleOn = $derived(canShuffle && playerStore.shuffle);
  const canRepeat = $derived(isActive && playerStore.repeatAvailable);
  const repeatMode = $derived(canRepeat ? playerStore.repeat : 'off');
  const repeatOn = $derived(repeatMode !== 'off');
  const repeatLabel = $derived(repeatModeAnnouncement(repeatMode));

  // Not while the music plays on another device: the speed is this device's own (see
  // `playerStore.speedAdjustable`). Now Playing shows it only while a non-1× speed is on.
  const showSpeed = $derived(playerStore.speedAdjustable && playerStore.playbackRate !== 1);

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
</script>

{#snippet scrubber()}
  <Scrubber player={playerStore} glass={glassSeek} {isActive} fallbackDuration={duration} />
{/snippet}

{#snippet times()}
  <div
    class="text-caption-1 text-muted-foreground mt-1.5 flex flex-wrap items-center justify-between gap-x-2 gap-y-1 font-medium tabular-nums"
  >
    <span class="min-w-0 shrink-0">{formatElapsed(elapsed)}</span>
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
        <SongTransportSpeedMenu {media} />
      {/if}
      <SongTransportSleepTimerPill {media} expandHitArea />
    </span>
    <span class="min-w-0 shrink-0 text-right">
      <span aria-hidden="true">−{formatElapsed(remaining)}</span>
      <span class="sr-only">{formatElapsed(remaining)} remaining</span>
    </span>
  </div>
{/snippet}

{#snippet buttons()}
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
