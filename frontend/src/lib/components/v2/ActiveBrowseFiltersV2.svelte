<script lang="ts">
  import { X } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import {
    browseFilterChips,
    type BrowseFilter,
    type BrowseFilterKey
  } from '#lib/browse-filter.ts';
  import { captureFilterRemovalHandoff, type FocusTargetCandidate } from '#lib/focus-handoff.ts';
  import { clearBrowseFilter, removeBrowseFilterParam } from '#lib/library/library-route.svelte.ts';
  import { cn } from '#lib/utils.js';

  type Props = {
    browse: BrowseFilter;
    onRemove?: (key: BrowseFilterKey) => Promise<void> | void;
    onClear?: () => Promise<void> | void;
    focusFallbacks?: readonly FocusTargetCandidate[];
    class?: string;
  };

  const {
    browse,
    onRemove = removeBrowseFilterParam,
    onClear = clearBrowseFilter,
    focusFallbacks = [],
    class: className
  }: Props = $props();

  const chips = $derived(browseFilterChips(browse));

  let groupEl = $state<HTMLDivElement | null>(null);
  let clearBtn = $state<HTMLElement | null>(null);

  function handleRemove(key: BrowseFilterKey) {
    const handoff = captureFilterRemovalHandoff({
      containers: groupEl,
      keys: chips.map((chip) => chip.key),
      removedKey: key,
      resolveChip: (k) => groupEl?.querySelector<HTMLElement>(`[data-browse-chip="${k}"]`),
      fallbacks: [() => clearBtn, ...focusFallbacks]
    });
    const pending = onRemove(key);
    void handoff.complete(pending ?? undefined);
  }

  function handleClear() {
    const handoff = captureFilterRemovalHandoff({
      containers: groupEl,
      fallbacks: focusFallbacks
    });
    const pending = onClear();
    void handoff.complete(pending ?? undefined);
  }
</script>

{#if chips.length > 0}
  <div
    bind:this={groupEl}
    role="group"
    aria-label="Active browse filters"
    class={cn('flex flex-wrap items-center gap-2', className)}
  >
    {#each chips as chip (chip.key)}
      <button
        type="button"
        data-browse-chip={chip.key}
        onclick={() => handleRemove(chip.key)}
        aria-label={chip.ariaLabel}
        class="bg-primary/12 text-primary text-subheadline focus-ring inline-flex h-7 items-center gap-1 rounded-full pr-2 pl-3 font-medium"
      >
        {chip.label}
        <X class="size-3.5" aria-hidden="true" />
      </button>
    {/each}
    <Button
      bind:ref={clearBtn}
      variant="ghost"
      size="sm"
      class="text-primary h-7 px-2"
      onclick={handleClear}
    >
      Clear
    </Button>
  </div>
{/if}
