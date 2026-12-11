<script lang="ts">
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { mediaAppearance, useSkinOverride } from '#lib/hardware/hardware-mode.svelte.ts';
  import {
    formatSpeedLabel,
    PLAYBACK_SPEED_OPTIONS
  } from '#lib/components/file-browser/now-playing/playback-speed.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { cn } from '#lib/utils.ts';

  let {
    media = false,
    open = $bindable(true)
  }: {
    media?: boolean;
    open?: boolean;
  } = $props();

  const skinForced = useSkinOverride();
</script>

<DropdownMenu.Root bind:open>
  <DropdownMenu.Trigger>
    {#snippet child({ props })}
      <!-- A capsule: 20px visual, the hit area grown by the after: pseudo-element — 44pt wide
           (the times either side leave the room) and 32pt tall, growing downward only: upward
           is the scrubber's hit area, which must win the few pixels they share. -->
      <button
        {...props}
        type="button"
        class={cn(
          "text-caption-1 focus-visible:ring-ring relative inline-flex min-h-5 items-center rounded-full px-2 py-0.5 font-semibold tabular-nums after:absolute after:-inset-x-3 after:top-0 after:-bottom-3 after:content-[''] focus-visible:ring-2 focus-visible:outline-hidden",
          playerStore.playbackRate === 1
            ? cn('bg-secondary', media ? 'text-foreground' : 'text-muted-foreground')
            : 'bg-primary/15 text-primary'
        )}
        aria-label={`Playback speed, ${formatSpeedLabel(playerStore.playbackRate)}`}
        title="Playback speed"
      >
        {playerStore.playbackRate}×
      </button>
    {/snippet}
  </DropdownMenu.Trigger>
  <!-- z-[70]: this menu can open from inside Now Playing (z-[60]); the default z-50 would render
       it invisibly behind the overlay. -->
  <DropdownMenu.Content
    align="center"
    class={cn('z-[70] min-w-36', media && mediaAppearance(skinForced()))}
  >
    <DropdownMenu.RadioGroup
      value={String(playerStore.playbackRate)}
      onValueChange={(v) => playerStore.setPlaybackRate(Number(v))}
    >
      {#each PLAYBACK_SPEED_OPTIONS as rate (rate)}
        <DropdownMenu.RadioItem value={String(rate)} class="tabular-nums">
          {formatSpeedLabel(rate)}
        </DropdownMenu.RadioItem>
      {/each}
    </DropdownMenu.RadioGroup>
  </DropdownMenu.Content>
</DropdownMenu.Root>
