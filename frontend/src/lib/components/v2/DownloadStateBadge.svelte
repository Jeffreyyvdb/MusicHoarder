<script lang="ts">
  import { ArrowDownToLine, CircleAlert, CircleArrowDown, WifiOff } from '@lucide/svelte';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    songId: number;
    class?: string;
  };
  const { songId, class: className }: Props = $props();

  const available = $derived(downloadsStore.available);
  const state = $derived(available ? downloadsStore.stateOf(songId) : null);
  const waitsForWifi = $derived(state === 'waiting' && downloadsStore.library.waitsForWifi);
</script>

{#if available && state}
  {#if state === 'ready'}
    <CircleArrowDown
      class={cn('text-primary size-3.5 shrink-0', className)}
      role="img"
      aria-label="Downloaded"
    />
  {:else if state === 'waiting' && waitsForWifi}
    <WifiOff
      class={cn('text-warning-text size-3.5 shrink-0', className)}
      role="img"
      aria-label="Waiting for Wi-Fi to download"
    />
  {:else if state === 'waiting'}
    <ArrowDownToLine
      class={cn('text-muted-foreground size-3.5 shrink-0', className)}
      role="img"
      aria-label="Downloading"
    />
  {:else}
    <CircleAlert
      class={cn('text-destructive-text size-3.5 shrink-0', className)}
      role="img"
      aria-label="Download failed"
    />
  {/if}
{/if}
