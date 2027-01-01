<script lang="ts">
  import DownloadQualityRows from './DownloadQualityRows.svelte';
  import SwitchRow from './SwitchRow.svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { formatBytesShort } from '#lib/formatters.ts';
  import { STORAGE_CAP_OPTIONS } from '#lib/native/downloads.ts';
  import type { StreamQuality } from '#lib/playback-quality.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { offlineSync } from '#lib/stores/offline-sync.svelte.ts';
  import { cn } from '#lib/utils.ts';

  // How music is kept on this phone. What is kept, and what went wrong, is the Downloads page.
  const perHour = (quality: StreamQuality) =>
    quality === 'original'
      ? 'Full size'
      : `${formatBytesShort((quality * 1000 * 3600) / 8)} per hour`;

  const usedBytes = $derived(downloadsStore.library.bytes);
  const capBytes = $derived(downloadsStore.policy.storageCapBytes);
  const selectedCapLabel = $derived(
    STORAGE_CAP_OPTIONS.find((option) => option.bytes === capBytes)?.label ??
      (capBytes !== null ? formatBytesShort(capBytes) : 'Unlimited')
  );
  const usagePercent = $derived(
    capBytes !== null && capBytes > 0 ? Math.min(100, Math.round((usedBytes / capBytes) * 100)) : 0
  );
  const mediaFooter = $derived(
    downloadsStore.policy.allowCellular
      ? 'Downloads can use Wi-Fi or mobile data. Videos can use a lot of space.'
      : 'Everything downloads over Wi-Fi only. Videos can use a lot of space.'
  );
</script>

<GroupedList.Section>
  <GroupedList.Row
    href="/downloads"
    label="Downloaded music"
    value={formatBytesShort(usedBytes)}
    chevron
  />
  {#if offlineStore.supported}
    <SwitchRow
      label="Offline mode"
      sublabel={
        offlineSync.syncError
          ? 'Couldn’t save your library. Check the available space on this phone.'
          : 'Play only what is downloaded.'
      }
      checked={offlineStore.active}
      busy={offlineSync.switching}
      onCheckedChange={(enabled) => void offlineSync.switchMode(enabled)}
    />
  {/if}
</GroupedList.Section>

{#if offlineStore.supported || downloadsStore.canSetPolicy}
  <GroupedList.Section headingLevel={2} header="Sync & network">
    {#if offlineStore.supported}
      <SwitchRow
        label="Auto-sync playlists"
        sublabel="Automatically download new tracks in saved playlists."
        checked={offlineSync.autoSync}
        disabled={offlineStore.active}
        onCheckedChange={(value) => offlineSync.setAutoSync(value)}
      />
    {/if}
    {#if downloadsStore.canSetPolicy}
      <SwitchRow
        label="Download over cellular"
        sublabel="Allow downloads on mobile data when off Wi-Fi."
        checked={downloadsStore.policy.allowCellular}
        disabled={offlineStore.active}
        busy={downloadsStore.policySaving}
        onCheckedChange={(value) => void downloadsStore.setPolicy({ allowCellular: value })}
      />
    {/if}
  </GroupedList.Section>
{/if}

{#if downloadsStore.canSetPolicy}
  <GroupedList.Section
    headingLevel={2}
    header="Storage limit"
    footer="Oldest unplayed downloads are removed automatically when space is needed."
  >
    <div class="space-y-4 p-4">
      <div class="space-y-2">
        <div class="flex items-baseline justify-between gap-2">
          <p class="text-subheadline tabular-nums">
            <span class="text-foreground font-medium">{formatBytesShort(usedBytes)}</span>
            {#if capBytes !== null}
              <span class="text-muted-foreground">of {selectedCapLabel} used</span>
            {:else}
              <span class="text-muted-foreground">used</span>
            {/if}
          </p>
          <span class="text-footnote text-muted-foreground tabular-nums">
            {capBytes !== null ? `${usagePercent}%` : 'Unlimited'}
          </span>
        </div>
        <div
          role="progressbar"
          aria-label="Offline storage usage"
          aria-valuemin={0}
          aria-valuemax={100}
          aria-valuenow={capBytes !== null ? usagePercent : 0}
          class="bg-secondary h-1.5 w-full overflow-hidden rounded-full"
        >
          <div
            class="bg-primary h-full rounded-full transition-[width] duration-300"
            style="width: {capBytes !== null ? usagePercent : 0}%"
          ></div>
        </div>
      </div>

      <div
        role="radiogroup"
        aria-label="Storage limit"
        class="bg-muted grid grid-cols-4 gap-1 rounded-lg p-1"
      >
        {#each STORAGE_CAP_OPTIONS as option (option.label)}
          {@const selected = capBytes === option.bytes}
          <button
            type="button"
            role="radio"
            aria-checked={selected}
            disabled={offlineStore.active || downloadsStore.policySaving}
            data-storage-cap={option.label}
            onclick={() => void downloadsStore.setPolicy({ storageCapBytes: option.bytes })}
            class={cn(
              'text-footnote min-h-11 rounded-md px-1.5 py-1.5 font-medium tabular-nums transition-colors',
              selected
                ? 'bg-card text-foreground shadow-xs'
                : 'text-muted-foreground hover:text-foreground',
              (offlineStore.active || downloadsStore.policySaving) && 'cursor-not-allowed'
            )}
          >
            {option.label}
          </button>
        {/each}
      </div>
    </div>
  </GroupedList.Section>
{/if}

{#if downloadsStore.picksQuality}
  <GroupedList.Section
    headingLevel={2}
    header="Download quality"
    footer="For new downloads. Songs already on this phone keep their quality."
  >
    <DownloadQualityRows
      quality={downloadsStore.quality}
      onPick={(quality) => downloadsStore.setQuality(quality)}
      detail={perHour}
    />
  </GroupedList.Section>
{/if}

{#if offlineStore.supported}
  <GroupedList.Section headingLevel={2} header="Download with your music" footer={mediaFooter}>
    <SwitchRow
      label="Lyrics"
      checked={offlineStore.preferences.lyrics}
      disabled={offlineStore.active}
      onCheckedChange={(value) => offlineSync.setPreference('lyrics', value)}
    />
    <SwitchRow
      label="Music videos"
      checked={offlineStore.preferences.videos}
      disabled={offlineStore.active}
      onCheckedChange={(value) => offlineSync.setPreference('videos', value)}
    />
  </GroupedList.Section>
{/if}
