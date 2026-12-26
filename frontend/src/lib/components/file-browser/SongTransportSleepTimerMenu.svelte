<script lang="ts">
  import { Check, Minus, Moon, Plus, X } from '@lucide/svelte';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { mediaAppearance, useSkinOverride } from '#lib/hardware/hardware-mode.svelte.ts';
  import {
    canSubtractSleepTimer,
    formatSleepTimerRemaining,
    formatSleepTimerStatus,
    formatSleepTimerTriggerAriaLabel,
    SLEEP_TIMER_PRESETS,
    SLEEP_TIMER_STEP_MINUTES
  } from '#lib/components/file-browser/now-playing/sleep-timer.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { cn } from '#lib/utils.ts';

  let {
    media = false,
    open = $bindable(false),
    side = 'bottom',
    align = 'center',
    expandHitArea = false,
    class: className = ''
  }: {
    media?: boolean;
    open?: boolean;
    side?: 'top' | 'bottom' | 'left' | 'right';
    align?: 'start' | 'center' | 'end';
    /** Grow the tap target downward only so the scrubber above keeps its hit area. */
    expandHitArea?: boolean;
    class?: string;
  } = $props();

  const skinForced = useSkinOverride();

  const activeStatus = $derived(
    formatSleepTimerStatus(playerStore.sleepTimerMode, playerStore.sleepTimerRemainingSeconds)
  );
  const isDuration = $derived(playerStore.sleepTimerMode === 'duration');
  const isEndOfTrack = $derived(playerStore.sleepTimerMode === 'end_of_track');
  const canSubtract = $derived(canSubtractSleepTimer(playerStore.sleepTimerRemainingSeconds));
  const triggerAriaLabel = $derived(
    formatSleepTimerTriggerAriaLabel(
      playerStore.sleepTimerMode,
      playerStore.sleepTimerRemainingSeconds
    )
  );
</script>

{#if playerStore.sleepTimerAvailable && activeStatus}
  <DropdownMenu.Root bind:open>
    <DropdownMenu.Trigger>
      {#snippet child({ props })}
        <button
          {...props}
          type="button"
          data-mh-sleep-timer-pill=""
          class={cn(
            'text-caption-1 focus-visible:ring-ring bg-primary/15 text-primary hover:bg-primary/20 relative inline-flex min-h-5 shrink-0 items-center gap-1 rounded-full px-2 py-0.5 font-semibold tabular-nums transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
            expandHitArea &&
              "after:absolute after:-inset-x-3 after:top-0 after:-bottom-3 after:content-['']",
            className
          )}
          aria-label={triggerAriaLabel}
          title="Sleep timer"
        >
          <Moon class="size-3 shrink-0" aria-hidden="true" />
          <span>{activeStatus}</span>
        </button>
      {/snippet}
    </DropdownMenu.Trigger>
    <!-- z-[70]: this menu can open from inside Now Playing (z-[60]) or above MiniPlayer (z-40);
         the default z-50 would render it behind Now Playing. -->
    <DropdownMenu.Content
      {side}
      {align}
      sideOffset={side === 'top' ? 8 : undefined}
      class={cn('z-[70] min-w-48', media && mediaAppearance(skinForced()))}
    >
      <DropdownMenu.Label class="text-footnote text-muted-foreground font-normal tabular-nums">
        {#if isDuration}
          Pausing in {formatSleepTimerRemaining(playerStore.sleepTimerRemainingSeconds)}
        {:else}
          Pausing at end of track
        {/if}
      </DropdownMenu.Label>
      {#if isDuration}
        <DropdownMenu.Item
          closeOnSelect={false}
          onSelect={() => playerStore.adjustSleepTimer(SLEEP_TIMER_STEP_MINUTES)}
        >
          <Plus />
          Add {SLEEP_TIMER_STEP_MINUTES} minutes
        </DropdownMenu.Item>
        <DropdownMenu.Item
          closeOnSelect={false}
          disabled={!canSubtract}
          onSelect={() => playerStore.adjustSleepTimer(-SLEEP_TIMER_STEP_MINUTES)}
        >
          <Minus />
          Subtract {SLEEP_TIMER_STEP_MINUTES} minutes
        </DropdownMenu.Item>
      {/if}
      <DropdownMenu.Item onSelect={() => playerStore.cancelSleepTimer()}>
        <X />
        Cancel timer
      </DropdownMenu.Item>
      <DropdownMenu.Separator />
      {#each SLEEP_TIMER_PRESETS as minutes (minutes)}
        <DropdownMenu.Item class="tabular-nums" onSelect={() => playerStore.setSleepTimer(minutes)}>
          {minutes} minutes
        </DropdownMenu.Item>
      {/each}
      <DropdownMenu.Item onSelect={() => playerStore.setSleepTimerEndOfTrack()}>
        <span class="flex-1">End of track</span>
        {#if isEndOfTrack}
          <Check />
        {/if}
      </DropdownMenu.Item>
    </DropdownMenu.Content>
  </DropdownMenu.Root>
{/if}
