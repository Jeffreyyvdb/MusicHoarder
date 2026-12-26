<script lang="ts">
  import { SelectionCheckbox } from '#lib/components/ui/selection-checkbox/index.ts';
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
</script>

<button
  type="button"
  role="checkbox"
  aria-checked={checked}
  aria-label="Select {label}"
  onclick={(e) => selection.handleCheckboxClick(songId, index, e)}
  class={cn(
    'focus-visible:ring-ring grid size-6 place-items-center rounded focus-visible:ring-2 focus-visible:outline-hidden',
    className
  )}
>
  <SelectionCheckbox {checked} />
</button>
