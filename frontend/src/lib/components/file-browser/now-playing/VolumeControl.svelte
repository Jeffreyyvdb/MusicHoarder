<script lang="ts">
  import { Minus, Plus, Volume1, Volume2, VolumeX } from '@lucide/svelte';
  import { skinLook, useSkinOverride } from '#lib/hardware/hardware-mode.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { cn, mediaFocusRingClass } from '#lib/utils.ts';
  import { glassSlider } from '#lib/glass/glass-controls.svelte.ts';
  import { isKnobClick, knobAngleToVolume, stepVolumeLevel, VOLUME_STEP } from './volume-knob.ts';

  /**
   * Volume inside Now Playing: under the lg column's transport, and in the footer from md with a
   * mouse or trackpad. Now Playing hides the mini player — which is where the desktop volume lives
   * — so without this a desktop listener had to close the overlay to turn it down. Pointer-fine
   * only (the caller hides it on touch): iOS ignores `audio.volume`, and Apple
   * discourages an in-app volume slider on touch devices. Drawn with transforms and pointer
   * handlers, not a bits-ui Slider, for the same reflow reason as the scrubber.
   *
   * A skin may draw the slider as a knob, which can be turned by dragging vertically (2px per
   * percent), clicked directly along its 270° ring to jump to that angle, or stepped ±5% with the
   * adjacent buttons (WCAG 2.2 SC 2.5.7 / G219).
   */
  type Turn = { fromX: number; fromY: number; fromLevel: number; moved: boolean };

  let dragging = $state(false);
  let turn: Turn | null = null;
  const skinForced = useSkinOverride();
  const level = $derived(Math.max(0, Math.min(1, playerStore.volume)));
  const feel = $derived(skinLook<'slide' | 'turn'>('slide', 'turn', skinForced()));

  function setFromX(target: HTMLElement, clientX: number) {
    const rect = target.getBoundingClientRect();
    if (rect.width <= 0) return;
    playerStore.setVolume((clientX - rect.left) / rect.width);
  }

  function stepVolume(delta: number) {
    playerStore.setVolume(stepVolumeLevel(level, delta));
  }

  function endDrag() {
    dragging = false;
    turn = null;
  }

  function onKeyDown(e: KeyboardEvent) {
    const steps: Record<string, number> = {
      ArrowRight: VOLUME_STEP,
      ArrowUp: VOLUME_STEP,
      ArrowLeft: -VOLUME_STEP,
      ArrowDown: -VOLUME_STEP
    };
    let next: number | null = null;
    if (e.key in steps) next = stepVolumeLevel(level, steps[e.key]);
    else if (e.key === 'Home') next = 0;
    else if (e.key === 'End') next = 1;
    if (next === null) return;
    e.preventDefault();
    playerStore.setVolume(next);
  }
</script>

<div
  class="flex items-center gap-3"
  style:--np-volume={level}
  data-muted={level === 0 || undefined}
>
  <button
    type="button"
    data-mh-vol-mute
    class="text-muted-foreground hover:text-foreground focus-visible:ring-ring flex size-8 shrink-0 items-center justify-center rounded-full focus-visible:ring-2 focus-visible:outline-hidden"
    aria-label={level === 0 ? 'Unmute' : 'Mute'}
    onclick={() => playerStore.toggleMute()}
  >
    {#if level === 0}
      <VolumeX class="size-4" />
    {:else}
      <Volume1 class="size-4" />
    {/if}
  </button>
  <div
    role="slider"
    tabindex="0"
    aria-label="Volume"
    aria-valuemin={0}
    aria-valuemax={100}
    aria-valuenow={Math.round(level * 100)}
    aria-valuetext={`${Math.round(level * 100)}%`}
    class={cn(
      'group/vol relative flex h-6 min-w-0 flex-1 cursor-pointer touch-none items-center rounded-full select-none',
      feel === 'slide' && "after:absolute after:inset-x-0 after:-inset-y-1 after:content-['']",
      mediaFocusRingClass
    )}
    onpointerdown={(e) => {
      const target = e.currentTarget as HTMLElement;
      target.setPointerCapture(e.pointerId);
      dragging = true;
      if (feel === 'turn') {
        turn = { fromX: e.clientX, fromY: e.clientY, fromLevel: level, moved: false };
      } else {
        setFromX(target, e.clientX);
      }
    }}
    onpointermove={(e) => {
      const target = e.currentTarget as HTMLElement;
      if (!target.hasPointerCapture(e.pointerId)) return;
      if (turn) {
        if (!turn.moved && !isKnobClick(turn.fromX, turn.fromY, e.clientX, e.clientY)) {
          turn.moved = true;
        }
        if (turn.moved) {
          playerStore.setVolume(turn.fromLevel + (turn.fromY - e.clientY) / 200);
        }
      } else {
        setFromX(target, e.clientX);
      }
    }}
    onpointerup={(e) => {
      const target = e.currentTarget as HTMLElement;
      if (turn && !turn.moved && isKnobClick(turn.fromX, turn.fromY, e.clientX, e.clientY)) {
        const next = knobAngleToVolume(target.getBoundingClientRect(), e.clientX, e.clientY);
        if (next !== null) playerStore.setVolume(next);
      }
      endDrag();
    }}
    onpointercancel={endDrag}
    onkeydown={onKeyDown}
    {@attach glassSlider(() => level)}
  >
    <div
      class={cn(
        'bg-slider-track relative h-1 w-full overflow-hidden rounded-full transition-[height] duration-150 group-hover/vol:h-1.5 group-focus-visible/vol:h-1.5 motion-reduce:transition-none forced-colors:border forced-colors:border-[CanvasText]',
        dragging && 'h-1.5'
      )}
    >
      <div
        class="bg-foreground absolute inset-0 origin-left rounded-full"
        style="transform: scaleX({level})"
      ></div>
    </div>
    {#if feel === 'slide'}
      <div
        aria-hidden="true"
        class={cn(
          'border-ring pointer-events-none absolute size-2.5 -translate-x-1/2 rounded-full border bg-white shadow-sm transition-transform duration-150 group-hover/vol:scale-125 group-focus-visible/vol:scale-125 motion-reduce:transition-none',
          dragging && 'scale-125'
        )}
        style="left: {level * 100}%"
      ></div>
    {/if}
  </div>
  {#if feel === 'turn'}
    <div class="flex shrink-0 flex-col gap-1.5" data-mh-vol-steps>
      <button
        type="button"
        data-mh-vol-step="up"
        class="text-muted-foreground hover:text-foreground focus-visible:ring-ring flex size-8 shrink-0 items-center justify-center rounded-full focus-visible:ring-2 focus-visible:outline-hidden"
        aria-label="Volume up"
        title="Volume up (+5%)"
        onclick={() => stepVolume(VOLUME_STEP)}
      >
        <Plus class="size-3.5" aria-hidden="true" />
      </button>
      <button
        type="button"
        data-mh-vol-step="down"
        class="text-muted-foreground hover:text-foreground focus-visible:ring-ring flex size-8 shrink-0 items-center justify-center rounded-full focus-visible:ring-2 focus-visible:outline-hidden"
        aria-label="Volume down"
        title="Volume down (-5%)"
        onclick={() => stepVolume(-VOLUME_STEP)}
      >
        <Minus class="size-3.5" aria-hidden="true" />
      </button>
    </div>
  {/if}
  <Volume2
    class="text-muted-foreground size-4 shrink-0"
    aria-hidden="true"
    data-mh-decor="volume-max"
  />
</div>
