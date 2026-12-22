<script lang="ts">
  import { formatDuration, formatElapsed } from '#lib/formatters.ts';
  import { isPlaybackBusy } from '#lib/playback-status.ts';
  import { seekTargetForKey } from '#lib/player-seek.ts';
  import type { ShareAudioController } from './share-audio-controller.svelte.ts';

  type Props = {
    controller: ShareAudioController;
    isActive: boolean;
    fallbackDuration?: number;
    onSeek?: (seconds: number) => void;
  };

  const { controller, isActive, fallbackDuration = 0, onSeek }: Props = $props();

  let dragging = $state(false);
  let previewRatio = $state<number | null>(null);

  const effectiveDuration = $derived(
    isActive && controller.duration > 0 ? controller.duration : fallbackDuration
  );
  const effectiveCurrentTime = $derived(
    isActive ? controller.currentTime : previewRatio !== null ? previewRatio * effectiveDuration : 0
  );
  const progress = $derived(
    isActive && effectiveDuration > 0
      ? Math.max(0, Math.min(1, controller.currentTime / effectiveDuration))
      : previewRatio !== null
        ? previewRatio
        : 0
  );
  const canSeek = $derived((isActive || onSeek != null) && effectiveDuration > 0);
  const isBuffering = $derived(isActive && isPlaybackBusy(controller.playbackStatus));

  function ratioAt(target: HTMLElement, clientX: number): number | null {
    const rect = target.getBoundingClientRect();
    if (rect.width <= 0) return null;
    return Math.max(0, Math.min(1, (clientX - rect.left) / rect.width));
  }

  function seekToClientX(target: HTMLElement, clientX: number) {
    const ratio = ratioAt(target, clientX);
    if (ratio === null) return;
    if (isActive) {
      controller.seek(ratio * effectiveDuration);
    } else {
      previewRatio = ratio;
    }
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
    if (!target.hasPointerCapture(e.pointerId)) return;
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
  }

  function onKeyDown(e: KeyboardEvent) {
    if (!canSeek) return;
    const next = seekTargetForKey(e.key, effectiveCurrentTime, effectiveDuration);
    if (next === null) return;
    e.preventDefault();
    if (isActive) {
      controller.seek(next);
    } else {
      onSeek?.(next);
    }
  }
</script>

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
    "group/seek focus-visible:outline-ring focus-visible:ring-background relative z-10 flex h-4 w-full touch-none items-center rounded-full select-none after:absolute after:inset-x-0 after:-top-5 after:-bottom-2 after:content-[''] focus-visible:ring-2 focus-visible:outline-2 focus-visible:outline-offset-2",
    canSeek ? 'cursor-pointer' : 'cursor-default'
  ]}
  onpointerdown={onPointerDown}
  onpointermove={onPointerMove}
  onpointerup={onPointerUp}
  onpointercancel={onPointerUp}
  onlostpointercapture={onPointerUp}
  onkeydown={onKeyDown}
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
