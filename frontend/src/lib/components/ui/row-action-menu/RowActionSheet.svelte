<script lang="ts">
  import type { Snippet } from 'svelte';
  import type { ClassValue } from 'svelte/elements';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { cn } from '#lib/utils.ts';
  import type { RowAction } from './RowActionMenuShell.svelte';

  /** The compact half of `RowActionMenuShell`, in its own chunk: loaded when a row's ⋯ is touched. */
  type Props = {
    open: boolean;
    groups: RowAction[][];
    header?: Snippet;
    nested: boolean;
    title: string;
    description?: string;
    class?: ClassValue;
    onCloseAutoFocus?: (e: Event) => void;
  };

  let {
    open = $bindable(),
    groups,
    header,
    nested,
    title,
    description,
    class: className,
    onCloseAutoFocus
  }: Props = $props();

  // The sheet closes before its action runs, as an iOS action sheet does, so the sheet or page
  // the action opens is the only thing on screen.
  function pick(action: RowAction) {
    if (action.disabled) return;
    open = false;
    action.run();
  }
</script>

<!-- showClose off: Cancel is the way out, at the bottom where the thumb is (see ActionSheet). -->
<BottomSheet.Root
  bind:open
  {nested}
  showClose={false}
  class={className}
  {title}
  {description}
  {onCloseAutoFocus}
>
  <div class={cn('flex flex-col', nested ? 'gap-3' : 'gap-4')}>
    {#if header}
      <GroupedList.Section>
        {@render header()}
      </GroupedList.Section>
    {/if}
    {#each groups as group, i (i)}
      <GroupedList.Section>
        {#each group as action (action.label)}
          <GroupedList.Row
            label={action.label}
            destructive={action.destructive}
            onclick={() => pick(action)}
          >
            {#snippet trailing()}
              <action.icon
                aria-hidden="true"
                class={cn(
                  'size-5',
                  action.destructive ? 'text-destructive-text' : 'text-muted-foreground',
                  action.busy && 'animate-spin motion-reduce:animate-none'
                )}
              />
            {/snippet}
          </GroupedList.Row>
        {/each}
      </GroupedList.Section>
    {/each}
    <GroupedList.Section>
      <GroupedList.Row onclick={() => (open = false)}>
        <span class="text-body text-primary text-center font-semibold">Cancel</span>
      </GroupedList.Row>
    </GroupedList.Section>
  </div>
</BottomSheet.Root>
