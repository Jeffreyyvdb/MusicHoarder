<script lang="ts">
  import { Check, Minus, Moon, Plus, X } from '@lucide/svelte';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import {
    canSubtractSleepTimer,
    formatSleepTimerRemaining,
    formatSleepTimerStatus,
    SLEEP_TIMER_PRESETS,
    SLEEP_TIMER_STEP_MINUTES
  } from './sleep-timer.ts';

  const activeStatus = $derived(
    formatSleepTimerStatus(playerStore.sleepTimerMode, playerStore.sleepTimerRemainingSeconds)
  );
  const isActive = $derived(playerStore.sleepTimerMode !== 'off');
  const isDuration = $derived(playerStore.sleepTimerMode === 'duration');
  const isEndOfTrack = $derived(playerStore.sleepTimerMode === 'end_of_track');
  const canSubtract = $derived(canSubtractSleepTimer(playerStore.sleepTimerRemainingSeconds));
</script>

<!-- This device's sleep timer, hidden while another device holds the account's session. -->
{#if playerStore.sleepTimerAvailable}
  <DropdownMenu.Sub>
    <DropdownMenu.SubTrigger>
      <Moon />
      <span class="flex-1">Sleep timer</span>
      {#if activeStatus}
        <span class="text-muted-foreground ml-2 text-xs tabular-nums">{activeStatus}</span>
      {/if}
    </DropdownMenu.SubTrigger>
    <DropdownMenu.SubContent class="min-w-48">
      {#if isActive}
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
      {/if}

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
    </DropdownMenu.SubContent>
  </DropdownMenu.Sub>
{/if}
