<script lang="ts">
  import { Check } from '@lucide/svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { STREAM_QUALITY_OPTIONS, type StreamQuality } from '#lib/playback-quality.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = { detail?: (quality: StreamQuality) => string; class?: string };
  const { detail, class: className }: Props = $props();
</script>

<div role="radiogroup" aria-label="Download quality">
  {#each STREAM_QUALITY_OPTIONS as option (option.value)}
    {@const selected = downloadsStore.quality === option.value}
    <GroupedList.Row
      role="radio"
      aria-checked={selected}
      data-download-quality={String(option.value)}
      label={option.label}
      value={detail?.(option.value)}
      onclick={() => downloadsStore.setQuality(option.value)}
      class={cn('tabular-nums', className)}
    >
      {#snippet trailing()}
        <Check class={cn('text-primary size-4 shrink-0', !selected && 'invisible')} />
      {/snippet}
    </GroupedList.Row>
  {/each}
</div>
