<script lang="ts" generics="T extends string">
  // A label that swaps (Play → Pause, Follow → Following) without changing its button's width:
  // every label sits in the same grid cell and the inactive ones keep their size invisibly, so the
  // control is always as wide as its longest label and nothing beside it moves on a press.
  import type { Snippet } from 'svelte';
  import { cn } from '#lib/utils.ts';

  type Props = {
    /** Every label the control can show. */
    labels: readonly T[];
    /** The one to show. */
    current: T;
    /** Renders a label; defaults to its text. Use it to put an icon beside each one. */
    item?: Snippet<[T]>;
    class?: string;
  };
  const { labels, current, item, class: className }: Props = $props();
</script>

<span class={cn('inline-grid', className)}>
  {#each labels as label (label)}
    <span
      class={cn(
        'col-start-1 row-start-1 inline-flex items-center justify-center gap-[inherit]',
        label !== current && 'invisible'
      )}
      aria-hidden={label === current ? undefined : 'true'}
    >
      {#if item}{@render item(label)}{:else}{label}{/if}
    </span>
  {/each}
</span>
