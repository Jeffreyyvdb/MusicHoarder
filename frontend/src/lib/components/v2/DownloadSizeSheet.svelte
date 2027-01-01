<script lang="ts">
  import { HardDrive, TriangleAlert } from '@lucide/svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { formatSongCount, type DownloadPlan } from '#lib/download-status.ts';
  import { formatBytesShort } from '#lib/formatters.ts';
  import type { StreamQuality } from '#lib/playback-quality.ts';
  import DownloadQualityRows from '#lib/components/settings/DownloadQualityRows.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import { downloadSizeAnnouncement } from '#lib/announcements.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

  // Asked before a download that takes a lot of room: how big it is in each quality, and whether
  // it fits.
  type Props = {
    open: boolean;
    title: string;
    plan: DownloadPlan;
    /** Null when the app does not say. */
    freeBytes: number | null;
    onDownload: (bytes: number, quality: StreamQuality) => void;
  };
  let { open = $bindable(), title, plan, freeBytes, onDownload }: Props = $props();

  // Scoped to this download unless the user opts into updating the saved default. A new plan or
  // reopened sheet starts from the saved quality with the opt-in switch off.
  let picked = $derived.by(() => {
    void plan;
    void open;
    return downloadsStore.quality;
  });
  let saveAsDefault = $derived.by(() => {
    void plan;
    void open;
    void downloadsStore.quality;
    return false;
  });
  const differsFromDefault = $derived(
    downloadsStore.picksQuality && picked !== downloadsStore.quality
  );

  function sizeFor(quality: StreamQuality) {
    return downloadsStore.picksQuality ? downloadsStore.sizeOf(plan.songs, quality) : plan.bytes;
  }

  const bytes = $derived(sizeFor(picked));
  const fits = $derived(freeBytes === null || bytes <= freeBytes);

  function pickQuality(next: StreamQuality) {
    const wasFits = freeBytes === null || sizeFor(picked) <= freeBytes;
    const nextBytes = sizeFor(next);
    const nextFits = freeBytes === null || nextBytes <= freeBytes;
    picked = next;
    if (next === downloadsStore.quality) {
      saveAsDefault = false;
    }
    liveAnnouncer.announce(downloadSizeAnnouncement(nextBytes, freeBytes), {
      channel: 'download-size',
      politeness: wasFits && !nextFits ? 'assertive' : 'polite'
    });
  }

  function download() {
    const chosen = picked;
    const size = sizeFor(chosen);
    if (downloadsStore.picksQuality && saveAsDefault && chosen !== downloadsStore.quality) {
      downloadsStore.setQuality(chosen);
    }
    open = false;
    onDownload(size, chosen);
  }
</script>

<BottomSheet.Root bind:open title={`Download ${title}`} showClose={false}>
  <div class="flex flex-col gap-4 px-4 pt-1 pb-2">
    <div class="bg-card flex items-start gap-3 rounded-xl p-4">
      <div
        class={
          fits
            ? 'bg-primary/12 text-primary mt-0.5 flex size-8 shrink-0 items-center justify-center rounded-full'
            : 'bg-warning/15 text-warning-text mt-0.5 flex size-8 shrink-0 items-center justify-center rounded-full'
        }
      >
        {#if fits}
          <HardDrive class="size-[18px]" />
        {:else}
          <TriangleAlert class="size-[18px]" />
        {/if}
      </div>
      <div class="min-w-0">
        <h3 class="text-headline text-foreground tabular-nums">About {formatBytesShort(bytes)}</h3>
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

    {#if downloadsStore.picksQuality}
      <div class="bg-card overflow-hidden rounded-xl">
        <DownloadQualityRows
          quality={picked}
          onPick={pickQuality}
          detail={(quality) => formatBytesShort(downloadsStore.sizeOf(plan.songs, quality))}
        />
      </div>
    {/if}

    {#if differsFromDefault}
      <div class="bg-card overflow-hidden rounded-xl">
        <SwitchRow
          label="Use for future downloads"
          sublabel="Updates Settings > Downloads"
          checked={saveAsDefault}
          onCheckedChange={(checked) => (saveAsDefault = checked)}
        />
      </div>
    {/if}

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
