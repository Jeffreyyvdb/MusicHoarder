<script lang="ts">
  import type { Snippet } from 'svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';

  type Props = {
    open?: boolean;
    onCloseAutoFocus?: (event: Event) => void;
    children: Snippet;
  };

  let { open = $bindable(false), onCloseAutoFocus, children }: Props = $props();
</script>

<BottomSheet.Root bind:open title="Account" {onCloseAutoFocus}>
  {#snippet trailing()}
    <BottomSheet.Action prominent onclick={() => (open = false)}>Done</BottomSheet.Action>
  {/snippet}
  {@render children()}
</BottomSheet.Root>
