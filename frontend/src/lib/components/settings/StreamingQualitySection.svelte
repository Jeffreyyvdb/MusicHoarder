<script lang="ts">
  import { Check } from '@lucide/svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import {
    formatStreamQuality,
    STREAM_QUALITY_OPTIONS,
    type StreamQuality
  } from '#lib/playback-quality.ts';
  import { cn } from '#lib/utils.ts';
  import { playbackQualityStore } from '#lib/stores/playback-quality.svelte.ts';

  let wifiPickerOpen = $state(false);

  const cellularQuality = $derived(playbackQualityStore.cellularQuality);
  const wifiQuality = $derived(playbackQualityStore.wifiQuality);
  const skipSmallerFiles = $derived(playbackQualityStore.skipSmallerFiles);
  const cellularOverride = $derived(playbackQualityStore.cellularOverride);
  const networkKind = $derived(playbackQualityStore.networkKind);
  const transcodingDisabled = $derived(
    cellularQuality === 'original' && wifiQuality === 'original'
  );

  const wifiPickerId = 'wifi-quality-options';
</script>

{#snippet qualityOptions(
  network: 'cellular' | 'wifi',
  current: StreamQuality,
  select: (quality: StreamQuality) => void
)}
  {#each STREAM_QUALITY_OPTIONS as option (option.value)}
    {@const selected = current === option.value}
    <GroupedList.Row
      role="radio"
      aria-checked={selected}
      data-quality-option={network === 'cellular' ? String(option.value) : undefined}
      data-wifi-quality-option={network === 'wifi' ? String(option.value) : undefined}
      label={option.label}
      value={option.hint}
      onclick={() => select(option.value)}
      class={cn(network === 'wifi' && 'pl-8', typeof option.value === 'number' && 'tabular-nums')}
    >
      {#snippet trailing()}
        {#if selected}
          <Check class="text-primary size-4 shrink-0" aria-hidden="true" />
        {/if}
      {/snippet}
    </GroupedList.Row>
  {/each}
{/snippet}

<GroupedList.Section
  headingLevel={2}
  header="Cellular streaming"
  footer="Automatically compresses lossless and higher-bitrate tracks using AAC on Apple devices and Safari, or Opus on Android and other browsers. Transcoded streams are cached on your server for fast seeking."
>
  <div role="radiogroup" aria-label="Cellular streaming quality">
    {@render qualityOptions('cellular', cellularQuality, (quality) =>
      playbackQualityStore.setCellularQuality(quality)
    )}
  </div>
</GroupedList.Section>

<GroupedList.Section headingLevel={2} header="Wi-Fi streaming">
  <GroupedList.Row
    label="Wi-Fi quality"
    value={formatStreamQuality(wifiQuality)}
    chevron
    disclosure={{ open: wifiPickerOpen, controls: wifiPickerId }}
    onclick={() => (wifiPickerOpen = !wifiPickerOpen)}
  />

  {#if wifiPickerOpen}
    <div id={wifiPickerId} role="radiogroup" aria-label="Wi-Fi streaming quality">
      {@render qualityOptions('wifi', wifiQuality, (quality) =>
        playbackQualityStore.setWifiQuality(quality)
      )}
    </div>
  {/if}
</GroupedList.Section>

<GroupedList.Section
  headingLevel={2}
  header="Transcoding"
  footer={
    transcodingDisabled
      ? 'Inactive while both cellular and Wi-Fi quality are set to Original.'
      : undefined
  }
>
  <SwitchRow
    label="Skip transcoding for smaller files"
    sublabel="Stream lossy tracks at or below the target bitrate without transcoding on both Wi-Fi and cellular"
    checked={skipSmallerFiles}
    disabled={transcodingDisabled}
    onCheckedChange={(checked) => playbackQualityStore.setSkipSmallerFiles(checked)}
  />
</GroupedList.Section>

<GroupedList.Section
  headingLevel={2}
  header="Network"
  footer={
    networkKind === 'unknown'
      ? 'This browser does not report whether you are on Wi-Fi or cellular. Turn on the override above to stream at your cellular bitrate.'
      : 'Preferences are saved per device and apply to upcoming tracks in your queue.'
  }
>
  {#if networkKind !== 'unknown'}
    <GroupedList.Row
      label="Detected connection"
      value={networkKind === 'cellular' ? 'Cellular' : 'Wi-Fi'}
    />
  {/if}
  <SwitchRow
    label="Use cellular quality on this device"
    sublabel={
      networkKind === 'unknown'
        ? 'Manual override when network type is unavailable'
        : 'Force cellular bitrate even while on Wi-Fi'
    }
    checked={cellularOverride}
    onCheckedChange={(checked) => playbackQualityStore.setCellularOverride(checked)}
  />
</GroupedList.Section>
