<script lang="ts">
  import { CheckSquare } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import type { TrackSelection } from '#lib/track-selection.svelte.ts';

  // Turns a track list's selection mode on and off, from its toolbar.
  type Props = {
    selection: TrackSelection;
    /** The phone toolbar's text button rather than the icon. */
    compact: boolean;
    /** Runs before the selection is cleared, while the bulk action bar is still mounted. */
    onexit: () => void;
  };
  let { selection, compact, onexit }: Props = $props();

  function toggleSelectionMode() {
    if (selection.active) {
      onexit();
      selection.clear();
    } else {
      selection.enterMode();
    }
  }
</script>

{#if compact}
  <Button
    variant={selection.active ? 'secondary' : 'ghost'}
    size="sm"
    onclick={toggleSelectionMode}
    class="h-9 rounded-full px-3 text-xs font-medium"
  >
    {selection.active ? 'Done' : 'Select'}
  </Button>
{:else}
  <Button
    variant={selection.active ? 'secondary' : 'ghost'}
    size="icon"
    aria-pressed={selection.active}
    aria-label="Select tracks"
    title="Select tracks"
    onclick={toggleSelectionMode}
  >
    <CheckSquare />
  </Button>
{/if}
