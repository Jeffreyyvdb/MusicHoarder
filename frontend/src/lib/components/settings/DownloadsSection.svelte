<script lang="ts">
  import DownloadQualityRows from './DownloadQualityRows.svelte';
  import SwitchRow from './SwitchRow.svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { formatBytesShort } from '#lib/formatters.ts';
  import type { StreamQuality } from '#lib/playback-quality.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { offlineSync } from '#lib/stores/offline-sync.svelte.ts';

  // How music is kept on this phone. What is kept, and what went wrong, is the Downloads page.
  const perHour = (quality: StreamQuality) =>
    quality === 'original'
      ? 'Full size'
      : `${formatBytesShort((quality * 1000 * 3600) / 8)} per hour`;
</script>

<GroupedList.Section>
  <GroupedList.Row
    href="/downloads"
    label="Downloaded music"
    value={formatBytesShort(downloadsStore.library.bytes)}
    chevron
  />
  {#if offlineStore.supported}
    <SwitchRow
      label="Offline mode"
      sublabel={offlineSync.syncError
        ? 'Couldn’t save your library. Check the available space on this phone.'
        : 'Play only what is downloaded.'}
      checked={offlineStore.active}
      busy={offlineSync.switching}
      onCheckedChange={(enabled) => void offlineSync.switchMode(enabled)}
    />
  {/if}
</GroupedList.Section>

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
  <GroupedList.Section
    headingLevel={2}
    header="Download with your music"
    footer="Everything downloads over Wi-Fi only. Videos can use a lot of space."
  >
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
