<script lang="ts">
  import type { Snippet } from 'svelte';
  import { Pause, Play } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';
  import { StableLabel } from '#lib/components/ui/stable-label/index.ts';
  import ShuffleToggle from '#lib/components/v2/ShuffleToggle.svelte';
  import type { ShuffleScope } from '#lib/shuffle-prefs.ts';
  import { cn } from '#lib/utils.ts';

  const PLAY_LABELS = ['Play', 'Pause'] as const;

  interface Props {
    /** `pill`: full-width equal capsules on compact viewports. `sm`: compact desktop row. */
    appearance: 'pill' | 'sm';
    onplay: () => void;
    shuffleScope?: ShuffleScope | null;
    disabled?: boolean;
    loading?: boolean;
    /** When passed, toggles Play / Pause (with width-stable `StableLabel` on `sm`). */
    playing?: boolean;
    trailing?: Snippet;
    class?: string;
  }

  const {
    appearance,
    onplay,
    shuffleScope,
    disabled = false,
    loading = false,
    playing,
    trailing,
    class: className
  }: Props = $props();
</script>

{#if appearance === 'pill'}
  <div class={cn('flex w-full shrink-0 gap-3', className)}>
    <Button
      variant="gray"
      size="pill"
      class="text-primary flex-1"
      busy={loading}
      {disabled}
      onclick={onplay}
    >
      {#if loading}
        <Spinner /> Play
      {:else if playing}
        <Pause fill="currentColor" /> Pause
      {:else}
        <Play fill="currentColor" /> Play
      {/if}
    </Button>
    {#if shuffleScope}
      <ShuffleToggle scope={shuffleScope} appearance="pill" class="flex-1" />
    {/if}
    {@render trailing?.()}
  </div>
{:else}
  <div class={cn('flex shrink-0 gap-2', className)}>
    {#if playing != null && !loading}
      <!-- As wide as "Pause" from the start, so Shuffle beside it never moves on a press. -->
      <Button size="sm" class="h-8 rounded-full px-3" {disabled} onclick={onplay}>
        <StableLabel labels={PLAY_LABELS} current={playing ? 'Pause' : 'Play'} class="gap-1.5">
          {#snippet item(label)}
            {#if label === 'Pause'}
              <Pause class="size-4" fill="currentColor" />
            {:else}
              <Play class="size-4" fill="currentColor" />
            {/if}
            {label}
          {/snippet}
        </StableLabel>
      </Button>
    {:else}
      <Button
        size="sm"
        class="h-8 gap-1.5 rounded-full px-3"
        busy={loading}
        {disabled}
        onclick={onplay}
      >
        {#if loading}
          <Spinner class="size-4" />
        {:else}
          <Play class="size-4" fill="currentColor" />
        {/if}
        Play
      </Button>
    {/if}
    {#if shuffleScope}
      <ShuffleToggle scope={shuffleScope} appearance="sm" />
    {/if}
    {@render trailing?.()}
  </div>
{/if}
