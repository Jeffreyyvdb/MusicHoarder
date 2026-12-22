<script lang="ts">
  import { HardDrive, TriangleAlert } from '@lucide/svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { formatSongCount, type DownloadPlan } from '#lib/download-status.ts';
  import { formatBytesShort } from '#lib/formatters.ts';

  // Asked before a download that takes a lot of room: how big it is, and whether it fits.
  type Props = {
    open: boolean;
    title: string;
    plan: DownloadPlan;
    /** Null when the app does not say. */
    freeBytes: number | null;
    onDownload: () => void;
  };
  let { open = $bindable(), title, plan, freeBytes, onDownload }: Props = $props();

  const fits = $derived(freeBytes === null || plan.bytes <= freeBytes);

  function download() {
    open = false;
    onDownload();
  }
</script>

<BottomSheet.Root bind:open title={`Download ${title}`} showClose={false}>
  <div class="flex flex-col gap-4 px-4 pt-1 pb-2">
    <div class="bg-card flex items-start gap-3 rounded-xl p-4">
      <div
        class={fits
          ? 'bg-primary/12 text-primary mt-0.5 flex size-8 shrink-0 items-center justify-center rounded-full'
          : 'bg-warning/15 text-warning-text mt-0.5 flex size-8 shrink-0 items-center justify-center rounded-full'}
      >
        {#if fits}
          <HardDrive class="size-[18px]" />
        {:else}
          <TriangleAlert class="size-[18px]" />
        {/if}
      </div>
      <div class="min-w-0">
        <h3 class="text-headline text-foreground tabular-nums">
          About {formatBytesShort(plan.bytes)}
        </h3>
        <p class="text-footnote text-muted-foreground mt-1 leading-relaxed tabular-nums">
          {formatSongCount(plan.songs.length)} to download over Wi-Fi.
          {#if freeBytes !== null}
            {fits
              ? `This phone has ${formatBytesShort(freeBytes)} free.`
              : `This phone has only ${formatBytesShort(freeBytes)} free, so not every song will fit.`}
          {/if}
        </p>
      </div>
    </div>

    <div class="flex flex-col gap-2">
      <Button variant="default" size="pill" class="w-full" onclick={download}>
        {fits ? 'Download' : 'Download what fits'}
      </Button>
      <Button
        variant="ghost"
        size="pill"
        class="text-muted-foreground w-full font-medium"
        onclick={() => (open = false)}
      >
        Cancel
      </Button>
    </div>
  </div>
</BottomSheet.Root>
