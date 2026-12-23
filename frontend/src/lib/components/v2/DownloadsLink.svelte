<script lang="ts">
  import { ArrowDownToLine } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import {
    DOWNLOAD_RING_CIRCUMFERENCE,
    DOWNLOAD_RING_RADIUS,
    downloadRingMetrics,
    summarizeDownloads
  } from '#lib/download-status.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';

  // Your Library's way to the Downloads page: a ring while music is coming in, a dot when some of it
  // needs a hand. Its own component, so progress redraws this button and not the library.
  const summary = $derived(summarizeDownloads(downloadsStore.library));
  const ring = $derived(downloadRingMetrics(summary.ready, summary.total));
  const label = $derived.by(() => {
    if (summary.waiting > 0) {
      return `Downloads, ${downloadsStore.waitsForWifi ? 'waiting for Wi-Fi' : `${summary.ready} of ${summary.total} songs`}`;
    }
    return summary.failed > 0 ? 'Downloads, some songs could not be downloaded' : 'Downloads';
  });
</script>

{#if downloadsStore.available}
  <Button
    variant="ghost"
    size="icon"
    href="/downloads"
    aria-label={label}
    title={label}
    class="relative"
  >
    {#if summary.waiting > 0 && !downloadsStore.waitsForWifi}
      <svg viewBox="0 0 44 44" aria-hidden="true">
        <g fill="none" stroke="currentColor" stroke-width="4" stroke-linecap="round">
          <circle class="text-separator" cx="22" cy="22" r={DOWNLOAD_RING_RADIUS} />
          <circle
            class="text-primary transition-[stroke-dashoffset] duration-300"
            cx="22"
            cy="22"
            r={DOWNLOAD_RING_RADIUS}
            transform="rotate(-90 22 22)"
            stroke-dasharray={DOWNLOAD_RING_CIRCUMFERENCE}
            stroke-dashoffset={ring.dashOffset}
          />
          <path stroke-linejoin="round" d="M22 13v17M15 24l7 7 7-7" />
        </g>
      </svg>
    {:else}
      <ArrowDownToLine />
      {#if summary.failed > 0}
        <span
          aria-hidden="true"
          class="bg-warning absolute top-2 right-2 size-2 rounded-full md:top-1 md:right-1"
        ></span>
      {/if}
    {/if}
  </Button>
{/if}
