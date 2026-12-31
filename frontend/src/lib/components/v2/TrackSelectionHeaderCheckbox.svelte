<script lang="ts">
  import { SelectionCheckbox } from '#lib/components/ui/selection-checkbox/index.ts';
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
    selection.allSelected || selection.atLimit ? selection.selectNone() : selection.selectAll()
  }
  class={cn(
    'focus-visible:ring-ring grid size-6 place-items-center rounded transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
    disabled && 'opacity-40'
  )}
>
  <SelectionCheckbox
    checked={selection.allSelected}
    indeterminate={!selection.allSelected && selection.count > 0}
  />
</button>
