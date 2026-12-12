<script lang="ts">
  import { CircleAlert, CircleArrowDown, Loader2 } from '@lucide/svelte';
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
  {:else if state === 'waiting'}
    <Loader2
      class={cn(
        'text-muted-foreground size-3.5 shrink-0',
        !waitsForWifi && 'animate-spin',
        className
      )}
      role="img"
      aria-label={waitsForWifi ? 'Waiting for Wi-Fi to download' : 'Downloading'}
    />
  {:else}
    <CircleAlert
      class={cn('text-destructive-text size-3.5 shrink-0', className)}
      role="img"
      aria-label="Download failed"
    />
  {/if}
{/if}
