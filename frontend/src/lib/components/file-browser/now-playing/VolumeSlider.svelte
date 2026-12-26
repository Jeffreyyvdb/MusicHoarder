<script lang="ts">
  import { Minus, Plus, Volume1, Volume2, VolumeX } from '@lucide/svelte';
  import { skinLook, useSkinOverride } from '#lib/hardware/hardware-mode.svelte.ts';
  import type { glassSlider } from '#lib/glass/glass-controls.svelte.ts';
  import type { SharePlaybackBridge } from '#lib/share-playback-bridge.ts';
  import { isKnobClick, knobAngleToVolume, stepVolumeLevel, VOLUME_STEP } from './volume-knob.ts';

  /**
   * The volume slider without a player of its own, so `/share/[token]` can use it without loading
   * `playerStore`. `VolumeControl` is this one on the app's player.
   *
   * A skin may draw the slider as a knob, which can be turned by dragging vertically (2px per
   * percent), clicked directly along its 270° ring to jump to that angle, or stepped ±5% with the
   * adjacent buttons (WCAG 2.2 SC 2.5.7 / G219).
   */
  type Props = {
    player: Pick<SharePlaybackBridge, 'volume' | 'setVolume' | 'toggleMute'>;
    /** The app's glass thumb, passed in for the same reason as the player. */
    glass?: typeof glassSlider;
  };

  const { player, glass }: Props = $props();

  type Turn = { fromX: number; fromY: number; fromLevel: number; moved: boolean };

  let dragging = $state(false);
  let turn: Turn | null = null;
  const skinForced = useSkinOverride();
  const level = $derived(Math.max(0, Math.min(1, player.volume)));
  const feel = $derived(skinLook<'slide' | 'turn'>('slide', 'turn', skinForced()));

  function setFromX(target: HTMLElement, clientX: number) {
    const rect = target.getBoundingClientRect();
    if (rect.width <= 0) return;
    player.setVolume((clientX - rect.left) / rect.width);
  }

  function stepVolume(delta: number) {
    player.setVolume(stepVolumeLevel(level, delta));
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
    player.setVolume(next);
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
    onclick={() => player.toggleMute()}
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
    class={[
      'group/vol relative flex h-6 min-w-0 flex-1 cursor-pointer touch-none items-center rounded-full select-none',
      'focus-visible:outline-ring focus-visible:ring-background focus-visible:ring-2 focus-visible:outline-2 focus-visible:outline-offset-2',
      feel === 'slide' && "after:absolute after:inset-x-0 after:-inset-y-1 after:content-['']"
    ]}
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
          player.setVolume(turn.fromLevel + (turn.fromY - e.clientY) / 200);
        }
      } else {
        setFromX(target, e.clientX);
      }
    }}
    onpointerup={(e) => {
      const target = e.currentTarget as HTMLElement;
      if (turn && !turn.moved && isKnobClick(turn.fromX, turn.fromY, e.clientX, e.clientY)) {
        const next = knobAngleToVolume(target.getBoundingClientRect(), e.clientX, e.clientY);
        if (next !== null) player.setVolume(next);
      }
      endDrag();
    }}
    onpointercancel={endDrag}
    onkeydown={onKeyDown}
    {@attach glass?.(() => level)}
  >
    <div
      class={[
        'bg-slider-track relative w-full overflow-hidden rounded-full transition-[height] duration-150 group-hover/vol:h-1.5 group-focus-visible/vol:h-1.5 motion-reduce:transition-none forced-colors:border forced-colors:border-[CanvasText]',
        dragging ? 'h-1.5' : 'h-1'
      ]}
    >
      <div
        class="bg-foreground absolute inset-0 origin-left rounded-full"
        style="transform: scaleX({level})"
      ></div>
    </div>
    {#if feel === 'slide'}
      <div
        aria-hidden="true"
        class={[
          'border-ring pointer-events-none absolute size-2.5 -translate-x-1/2 rounded-full border bg-white shadow-sm transition-transform duration-150 group-hover/vol:scale-125 group-focus-visible/vol:scale-125 motion-reduce:transition-none',
          dragging && 'scale-125'
        ]}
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
