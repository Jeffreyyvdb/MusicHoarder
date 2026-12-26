<script lang="ts">
  import { Moon } from '@lucide/svelte';
  import type { Component } from 'svelte';
  import {
    formatSleepTimerStatus,
    formatSleepTimerTriggerAriaLabel
  } from '#lib/components/file-browser/now-playing/sleep-timer.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type SleepTimerMenuProps = {
    media?: boolean;
    open?: boolean;
    side?: 'top' | 'bottom' | 'left' | 'right';
    align?: 'start' | 'center' | 'end';
    expandHitArea?: boolean;
    class?: string;
  };

  let {
    media = false,
    side = 'bottom',
    align = 'center',
    expandHitArea = false,
    class: className = ''
  }: Omit<SleepTimerMenuProps, 'open'> = $props();

  const activeStatus = $derived(
    playerStore.sleepTimerAvailable
      ? formatSleepTimerStatus(playerStore.sleepTimerMode, playerStore.sleepTimerRemainingSeconds)
      : null
  );
  const triggerAriaLabel = $derived(
    formatSleepTimerTriggerAriaLabel(
      playerStore.sleepTimerMode,
      playerStore.sleepTimerRemainingSeconds
    )
  );

  let MenuComponent = $state.raw<Component<SleepTimerMenuProps> | null>(null);
  let menuOpen = $state(false);
  let menuLoading = $state(false);

  $effect(() => {
    if (!activeStatus) {
      menuOpen = false;
    }
  });

  function openMenu() {
    if (MenuComponent) {
      menuOpen = true;
      return;
    }
    if (menuLoading) return;
    menuLoading = true;
    void import('./SongTransportSleepTimerMenu.svelte')
      .then((mod) => {
        MenuComponent = mod.default;
        if (activeStatus) menuOpen = true;
      })
      .catch(() => {})
      .finally(() => {
        menuLoading = false;
      });
  }
</script>

{#if activeStatus}
  {#if MenuComponent}
    <MenuComponent {media} {side} {align} {expandHitArea} class={className} bind:open={menuOpen} />
  {:else}
    <button
      type="button"
      data-mh-sleep-timer-pill=""
      class={cn(
        'text-caption-1 focus-visible:ring-ring bg-primary/15 text-primary hover:bg-primary/20 relative inline-flex min-h-5 shrink-0 items-center gap-1 rounded-full px-2 py-0.5 font-semibold tabular-nums transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
        expandHitArea &&
          "after:absolute after:-inset-x-3 after:top-0 after:-bottom-3 after:content-['']",
        className
      )}
      aria-haspopup="menu"
      aria-expanded={menuOpen}
      aria-busy={menuLoading || undefined}
      aria-label={triggerAriaLabel}
      title="Sleep timer"
      onclick={openMenu}
      onkeydown={(e) => {
        if (e.key === 'ArrowDown') {
          e.preventDefault();
          openMenu();
        }
      }}
    >
      <Moon class="size-3 shrink-0" aria-hidden="true" />
      <span>{activeStatus}</span>
    </button>
  {/if}
{/if}
