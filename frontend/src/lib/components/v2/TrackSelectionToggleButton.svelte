<script lang="ts">
  import { CheckSquare } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import type { TrackSelection } from '#lib/track-selection.svelte.ts';

  // Turns a track list's selection mode on and off, from its toolbar.
  type Props = {
    selection: TrackSelection;
    /** The phone toolbar's text button rather than the icon. */
    compact: boolean;
  };
  const { selection, compact }: Props = $props();
</script>

{#if compact}
  <Button
    variant={selection.active ? 'secondary' : 'ghost'}
    size="sm"
    onclick={() => selection.toggleMode()}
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
    onclick={() => selection.toggleMode()}
  >
    <CheckSquare />
  </Button>
{/if}
