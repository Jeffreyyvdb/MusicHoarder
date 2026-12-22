<script lang="ts">
  import { ChevronRight } from '@lucide/svelte';
  import type { PlaybackSource } from '#lib/player-snapshot.ts';

  type Props = {
    source: PlaybackSource | null;
    onNavigate: () => void;
  };
  const { source, onNavigate }: Props = $props();
</script>

{#if source}
  <div class="flex min-w-0 flex-1 justify-center">
    <a
      href={source.href}
      onclick={onNavigate}
      data-drag-ignore
      class="text-subheadline focus-visible:ring-ring inline-flex min-h-11 min-w-0 items-center gap-1 rounded-lg px-3 font-semibold focus-visible:ring-2 focus-visible:outline-hidden pointer-fine:hover:underline"
      aria-label={`Started from ${source.label}. Open source`}
    >
      <span class="truncate">{source.label}</span>
      <ChevronRight class="text-muted-foreground size-3.5 shrink-0" />
    </a>
  </div>
{:else}
  <div class="flex-1"></div>
{/if}
