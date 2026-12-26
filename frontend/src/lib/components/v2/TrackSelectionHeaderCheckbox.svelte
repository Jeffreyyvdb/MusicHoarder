<script lang="ts">
  import { Check } from '@lucide/svelte';
  import type { TrackSelection } from '#lib/track-selection.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    selection: TrackSelection;
    /** Disables the checkbox when there are no selectable tracks. */
    disabled?: boolean;
  };
  const { selection, disabled = false }: Props = $props();
</script>

<button
  type="button"
  role="checkbox"
  aria-checked={selection.allSelected ? 'true' : selection.count > 0 ? 'mixed' : 'false'}
  aria-label="Select all tracks"
  {disabled}
  onclick={() =>
    selection.allSelected || selection.atLimit ? selection.selectNone() : selection.selectAll()}
  class={cn(
    'focus-visible:ring-ring grid size-6 place-items-center rounded transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
    disabled && 'opacity-40'
  )}
>
  <span
    class={cn(
      'grid size-4 place-items-center rounded-[4px] border transition-colors',
      selection.allSelected || selection.count > 0
        ? 'border-primary bg-primary text-primary-foreground'
        : 'border-muted-foreground/50 hover:border-foreground bg-transparent'
    )}
  >
    {#if selection.allSelected}
      <Check class="size-3 stroke-[3]" aria-hidden="true" />
    {:else if selection.count > 0}
      <span class="bg-primary-foreground h-0.5 w-2 rounded-full"></span>
    {/if}
  </span>
</button>
