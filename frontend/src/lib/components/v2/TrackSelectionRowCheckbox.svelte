<script lang="ts">
  import { Check } from '@lucide/svelte';
  import type { TrackSelection } from '#lib/track-selection.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    selection: TrackSelection;
    songId: number;
    index: number;
    /** Track title used for the accessible label (`Select {label}`). */
    label: string;
    /** Layout positioning classes supplied by the host row (e.g. `relative z-10` or `ml-2 shrink-0`). */
    class?: string;
  };
  const { selection, songId, index, label, class: className }: Props = $props();

  const checked = $derived(selection.isSelected(songId));
  const visible = $derived(selection.active || checked);
</script>

<button
  type="button"
  role="checkbox"
  aria-checked={checked}
  aria-label="Select {label}"
  onclick={(e) => selection.handleCheckboxClick(songId, index, e)}
  class={cn(
    'focus-visible:ring-ring grid size-6 place-items-center rounded transition-opacity focus-visible:opacity-100 focus-visible:ring-2 focus-visible:outline-hidden',
    visible ? 'opacity-100' : 'opacity-0 group-hover:opacity-100 pointer-coarse:opacity-100',
    className
  )}
>
  <span
    class={cn(
      'grid size-4 place-items-center rounded-[4px] border transition-colors',
      checked
        ? 'border-primary bg-primary text-primary-foreground'
        : 'border-muted-foreground/50 hover:border-foreground bg-transparent'
    )}
  >
    {#if checked}
      <Check class="size-3 stroke-[3]" aria-hidden="true" />
    {/if}
  </span>
</button>
