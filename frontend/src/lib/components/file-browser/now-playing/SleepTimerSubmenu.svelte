<script lang="ts">
  import { Minus, Moon, Plus, X } from '@lucide/svelte';
  import { sleepTimerAnnouncement } from '#lib/announcements.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { captureFocusHandoff } from '#lib/focus-handoff.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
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

  let subContentEl = $state<HTMLElement | null>(null);
  let presetEls = $state<(HTMLElement | null)[]>([]);

  function announceSleepTimer() {
    liveAnnouncer.announce(
      sleepTimerAnnouncement(playerStore.sleepTimerMode, playerStore.sleepTimerRemainingSeconds),
      { politeness: 'polite', channel: 'sleep-timer' }
    );
  }

  function firstEnabledMenuItem(): HTMLElement | null {
    return (
      subContentEl?.querySelector<HTMLElement>(
        '[role="menuitem"]:not([aria-disabled="true"]):not([data-disabled]), [role="menuitemcheckbox"]:not([aria-disabled="true"]):not([data-disabled])'
      ) ?? null
    );
  }

  function handleAdd() {
    playerStore.adjustSleepTimer(SLEEP_TIMER_STEP_MINUTES);
    announceSleepTimer();
  }

  function handleSubtract() {
    const handoff = captureFocusHandoff(subContentEl);
    playerStore.adjustSleepTimer(-SLEEP_TIMER_STEP_MINUTES);
    announceSleepTimer();
    if (playerStore.sleepTimerMode === 'off') {
      void handoff.moveAfterTick([() => presetEls[0], firstEnabledMenuItem]);
    }
  }

  function handleCancel() {
    playerStore.cancelSleepTimer();
    announceSleepTimer();
  }

  function handleSetPreset(minutes: number) {
    playerStore.setSleepTimer(minutes);
    announceSleepTimer();
  }

  function handleEndOfTrackChange(checked: boolean) {
    if (checked) {
      playerStore.setSleepTimerEndOfTrack();
    } else {
      playerStore.cancelSleepTimer();
    }
    announceSleepTimer();
  }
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
    <DropdownMenu.SubContent bind:ref={subContentEl} class="min-w-48">
      {#if isActive}
        <DropdownMenu.Label class="text-footnote text-muted-foreground font-normal tabular-nums">
          {#if isDuration}
            Pausing in {formatSleepTimerRemaining(playerStore.sleepTimerRemainingSeconds)}
          {:else}
            Pausing at end of track
          {/if}
        </DropdownMenu.Label>
        {#if isDuration}
          <DropdownMenu.Item closeOnSelect={false} onSelect={handleAdd}>
            <Plus />
            Add {SLEEP_TIMER_STEP_MINUTES} minutes
          </DropdownMenu.Item>
          <DropdownMenu.Item
            closeOnSelect={false}
            disabled={!canSubtract}
            onSelect={handleSubtract}
          >
            <Minus />
            Subtract {SLEEP_TIMER_STEP_MINUTES} minutes
          </DropdownMenu.Item>
        {/if}
        <DropdownMenu.Item onSelect={handleCancel}>
          <X />
          Cancel timer
        </DropdownMenu.Item>
        <DropdownMenu.Separator />
      {/if}

      {#each SLEEP_TIMER_PRESETS as minutes, index (minutes)}
        <DropdownMenu.Item
          bind:ref={presetEls[index]}
          class="tabular-nums"
          onSelect={() => handleSetPreset(minutes)}
        >
          {minutes} minutes
        </DropdownMenu.Item>
      {/each}

      <DropdownMenu.CheckboxItem checked={isEndOfTrack} onCheckedChange={handleEndOfTrackChange}>
        End of track
      </DropdownMenu.CheckboxItem>
    </DropdownMenu.SubContent>
  </DropdownMenu.Sub>
{/if}
