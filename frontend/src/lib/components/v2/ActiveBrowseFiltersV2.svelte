<script lang="ts">
  import { X } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import {
    browseFilterChips,
    type BrowseFilter,
    type BrowseFilterKey
  } from '#lib/browse-filter.ts';
  import { clearBrowseFilter, removeBrowseFilterParam } from '#lib/library/library-route.svelte.ts';
  import { cn } from '#lib/utils.js';

  type Props = {
    browse: BrowseFilter;
    onRemove?: (key: BrowseFilterKey) => void;
    onClear?: () => void;
    class?: string;
  };

  const {
    browse,
    onRemove = removeBrowseFilterParam,
    onClear = clearBrowseFilter,
    class: className
  }: Props = $props();

  const chips = $derived(browseFilterChips(browse));
</script>

{#if chips.length > 0}
  <div
    role="group"
    aria-label="Active browse filters"
    class={cn('flex flex-wrap items-center gap-2', className)}
  >
    {#each chips as chip (chip.key)}
      <button
        type="button"
        onclick={() => onRemove(chip.key)}
        aria-label={chip.ariaLabel}
        class="bg-primary/12 text-primary text-subheadline focus-ring inline-flex h-7 items-center gap-1 rounded-full pr-2 pl-3 font-medium"
      >
        {chip.label}
        <X class="size-3.5" aria-hidden="true" />
      </button>
    {/each}
    <Button variant="ghost" size="sm" class="text-primary h-7 px-2" onclick={onClear}>Clear</Button>
  </div>
{/if}
