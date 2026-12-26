<script lang="ts">
  import type { SharePlaybackBridge } from '#lib/share-playback-bridge.ts';
  import { isPlaybackBusy } from '#lib/playback-status.ts';
  import { seekTargetForKey } from '#lib/player-seek.ts';
  import { formatDuration, formatElapsed } from '#lib/formatters.ts';
  import type { glassSeek } from '#lib/glass/glass-controls.svelte.ts';

  type Props = {
    /** Whether this is the currently-loaded track. When false, the fill locks at 0%. */
    isActive: boolean;
    /**
     * The player to show and seek. Passed in, not imported, so `/share/[token]` can use the scrubber
     * without loading `playerStore`.
     */
    player: Pick<SharePlaybackBridge, 'currentTime' | 'duration' | 'playbackStatus' | 'seek'>;
    /** The app's glass thumb, passed in for the same reason. */
    glass?: typeof glassSeek;
    /** Optional fixed duration (seconds) override when no audio is loaded. */
    fallbackDuration?: number;
    /**
     * Optional seek handler used when `isActive` is false (e.g. starting playback at a scrubbed
     * timestamp on `/share/[token]` before first play). When omitted, scrubbing stays disabled
     * until `isActive` is true.
     */
    onSeek?: (seconds: number) => void;
    /**
     * Where a scrub is pointing: the time under a hovering mouse, or under a dragging finger or
     * mouse, as the share of the bar it sits at; null when it leaves. The video player hangs its
     * frame preview on it.
     */
    onscrub?: (at: { time: number; ratio: number } | null, dragging?: boolean) => void;
    /**
     * Optional override invoked when a hovering mouse leaves the scrubber track without dragging.
     * When provided, the caller controls hover dismissal (e.g. keeping a hoverable preview open
     * across a shared pointer region); when omitted, `onscrub(null)` runs immediately.
     */
    onScrubLeave?: () => void;
  };

  const {
    isActive,
    player,
    glass,
    fallbackDuration = 0,
    onSeek,
    onscrub,
    onScrubLeave
  }: Props = $props();

  // Drives the thumb + thickened track on a touch drag, which produces no `:hover` at all
  // (Tailwind gates `hover:` behind `@media (hover: hover)`).
  let dragging = $state(false);
  // Pre-play drag preview ratio when `isActive` is false: shown live while dragging and committed
  // once via `onSeek` on pointer release so dragging doesn't fire a load per pointermove.
  let previewRatio = $state<number | null>(null);

  const effectiveDuration = $derived(
    isActive && player.duration > 0 ? player.duration : fallbackDuration
  );
  const effectiveCurrentTime = $derived(
    isActive ? player.currentTime : previewRatio !== null ? previewRatio * effectiveDuration : 0
  );
  const progress = $derived(
    isActive && effectiveDuration > 0
      ? Math.max(0, Math.min(1, player.currentTime / effectiveDuration))
      : previewRatio !== null
        ? previewRatio
        : 0
  );
  const canSeek = $derived((isActive || onSeek != null) && effectiveDuration > 0);
  const isBuffering = $derived(isActive && isPlaybackBusy(player.playbackStatus));

  function ratioAt(target: HTMLElement, clientX: number): number | null {
    const rect = target.getBoundingClientRect();
    if (rect.width <= 0) return null;
    return Math.max(0, Math.min(1, (clientX - rect.left) / rect.width));
  }

  function seekToClientX(target: HTMLElement, clientX: number) {
    const ratio = ratioAt(target, clientX);
    if (ratio === null) return;
    if (isActive) {
      player.seek(ratio * effectiveDuration);
    } else {
      previewRatio = ratio;
    }
    onscrub?.({ time: ratio * effectiveDuration, ratio }, true);
  }

  function onPointerDown(e: PointerEvent) {
    if (!canSeek) return;
    const target = e.currentTarget as HTMLElement;
    target.setPointerCapture(e.pointerId);
    dragging = true;
    seekToClientX(target, e.clientX);
  }

  function onPointerMove(e: PointerEvent) {
    if (!canSeek) return;
    const target = e.currentTarget as HTMLElement;
    if (!target.hasPointerCapture(e.pointerId)) {
      if (e.pointerType !== 'mouse' || !onscrub) return;
      const ratio = ratioAt(target, e.clientX);
      if (ratio !== null) onscrub({ time: ratio * effectiveDuration, ratio }, false);
      return;
    }
    seekToClientX(target, e.clientX);
  }

  function onPointerUp(e: PointerEvent) {
    if (dragging) (e.currentTarget as HTMLElement).blur();
    const pendingRatio = previewRatio;
    dragging = false;
    previewRatio = null;
    if (!isActive && pendingRatio !== null && e.type === 'pointerup') {
      onSeek?.(pendingRatio * effectiveDuration);
    }
    // A mouse is still over the bar after a drag, so its hover preview stays.
    if (e.pointerType !== 'mouse' || e.type === 'pointercancel') onscrub?.(null, false);
  }

  function onKeyDown(e: KeyboardEvent) {
    if (!canSeek) return;
    const next = seekTargetForKey(e.key, effectiveCurrentTime, effectiveDuration);
    if (next === null) return;
    e.preventDefault();
    if (isActive) {
      player.seek(next);
    } else {
      onSeek?.(next);
    }
  }
</script>

<!-- The iOS Now Playing scrubber: a 4px capsule that grows to 8px while it is being dragged (and
     on hover/focus with a mouse), filled in the label colour — Apple fills progress with the text
     colour, not the tint, which stays reserved for things you tap. A compact bordered thumb stays
     visible at rest (WCAG 2.2 SC 1.4.11) and scales up on fine-pointer hover, drag, or keyboard
     `:focus-visible` alongside the bar's growth. The root is 16px tall; an invisible `after:`
     pseudo-element grows the hit area to 44px without moving the bar: 20px up, 8px down, because
     the times row sits 6px under it and the speed capsule there is a control of its own. The
     pseudo-element needs its horizontal insets too — with only `inset-y` it has no width and
     catches nothing. `z-10` keeps this hit area above the capsule's (a later sibling). -->
<div
  role="slider"
  tabindex="0"
  aria-valuemin={0}
  aria-valuemax={100}
  aria-valuenow={Math.round(progress * 100)}
  aria-valuetext={`${formatElapsed(effectiveCurrentTime)} of ${formatDuration(effectiveDuration)}`}
  aria-label="Track progress"
  aria-disabled={!canSeek || undefined}
  data-dragging={dragging || undefined}
  class={[
    "group/seek relative z-10 flex h-4 w-full touch-none items-center rounded-full select-none after:absolute after:inset-x-0 after:-top-5 after:-bottom-2 after:content-['']",
    'focus-visible:outline-ring focus-visible:ring-background focus-visible:ring-2 focus-visible:outline-2 focus-visible:outline-offset-2',
    canSeek ? 'cursor-pointer' : 'cursor-default'
  ]}
  onpointerdown={onPointerDown}
  onpointermove={onPointerMove}
  onpointerup={onPointerUp}
  onpointercancel={onPointerUp}
  onlostpointercapture={onPointerUp}
  onpointerleave={(e) => {
    if (!dragging && e.pointerType === 'mouse') {
      if (onScrubLeave) onScrubLeave();
      else onscrub?.(null, false);
    }
  }}
  onkeydown={onKeyDown}
  {@attach glass?.(() => progress)}
>
  <div
    class={[
      'bg-slider-track relative w-full overflow-hidden rounded-full transition-[height] duration-150 ease-out group-focus-visible/seek:h-2 motion-reduce:transition-none forced-colors:border forced-colors:border-[CanvasText] pointer-fine:group-hover/seek:h-2',
      dragging ? 'h-2' : 'h-1'
    ]}
  >
    <div
      class="bg-foreground absolute inset-0 origin-left rounded-full"
      style="transform: scaleX({progress})"
    ></div>
    {#if isBuffering}
      <span
        aria-hidden="true"
        class="mh-buffer-shimmer via-foreground/45 pointer-events-none absolute inset-y-0 left-0 w-2/5 rounded-full bg-linear-to-r from-transparent to-transparent"
      ></span>
    {/if}
  </div>
  <div
    aria-hidden="true"
    class={[
      'border-ring pointer-events-none absolute size-2.5 -translate-x-1/2 rounded-full border bg-white shadow-[0_1px_4px_rgb(0_0_0/0.35)] transition-transform duration-150 group-focus-visible/seek:scale-125 motion-reduce:transition-none pointer-fine:group-hover/seek:scale-125',
      dragging && 'scale-125'
    ]}
    style="left: {progress * 100}%"
  ></div>
</div>
