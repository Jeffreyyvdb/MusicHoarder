<script lang="ts">
  import { Check } from '@lucide/svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import {
    formatStreamQuality,
    STREAM_QUALITY_OPTIONS,
    type StreamQuality
  } from '#lib/playback-quality.ts';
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

  function selectCellular(quality: StreamQuality) {
    playbackQualityStore.setCellularQuality(quality);
  }

  function selectWifi(quality: StreamQuality) {
    playbackQualityStore.setWifiQuality(quality);
  }
</script>

<!-- Section 1: CELLULAR STREAMING -->
<GroupedList.Section
  headingLevel={2}
  header="Cellular streaming"
  footer="Automatically compresses lossless and higher-bitrate tracks using AAC on Apple devices and Safari, or Opus on Android and other browsers. Transcoded streams are cached on your server for fast seeking."
>
  <div role="radiogroup" aria-label="Cellular streaming quality">
    {#each STREAM_QUALITY_OPTIONS as option (option.value)}
      {@const selected = cellularQuality === option.value}
      <GroupedList.Row
        role="radio"
        aria-checked={selected}
        data-quality-option={String(option.value)}
        label={option.label}
        value={option.hint}
        onclick={() => selectCellular(option.value)}
        class={typeof option.value === 'number' ? 'tabular-nums' : undefined}
      >
        {#snippet trailing()}
          {#if selected}
            <Check class="text-primary size-4 shrink-0" aria-hidden="true" />
          {/if}
        {/snippet}
      </GroupedList.Row>
    {/each}
  </div>
</GroupedList.Section>

<!-- Section 2: WI-FI STREAMING -->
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
      {#each STREAM_QUALITY_OPTIONS as option (option.value)}
        {@const selected = wifiQuality === option.value}
        <GroupedList.Row
          role="radio"
          aria-checked={selected}
          data-wifi-quality-option={String(option.value)}
          label={option.label}
          value={option.hint}
          onclick={() => selectWifi(option.value)}
          class={typeof option.value === 'number' ? 'pl-8 tabular-nums' : 'pl-8'}
        >
          {#snippet trailing()}
            {#if selected}
              <Check class="text-primary size-4 shrink-0" aria-hidden="true" />
            {/if}
          {/snippet}
        </GroupedList.Row>
      {/each}
    </div>
  {/if}
</GroupedList.Section>

<!-- Section 3: TRANSCODING -->
<GroupedList.Section
  headingLevel={2}
  header="Transcoding"
  footer={transcodingDisabled
    ? 'Inactive while both cellular and Wi-Fi quality are set to Original.'
    : undefined}
>
  <SwitchRow
    label="Skip transcoding for smaller files"
    sublabel="Stream lossy tracks at or below the target bitrate without transcoding on both Wi-Fi and cellular"
    checked={skipSmallerFiles}
    disabled={transcodingDisabled}
    onCheckedChange={(checked) => playbackQualityStore.setSkipSmallerFiles(checked)}
  />
</GroupedList.Section>

<!-- Section 4: NETWORK DETECTION / MANUAL OVERRIDE -->
<GroupedList.Section
  headingLevel={2}
  header="Network"
  footer={networkKind === 'unknown'
    ? 'This browser does not report whether you are on Wi-Fi or cellular. Turn on the override above to stream at your cellular bitrate.'
    : 'Preferences are saved per device and apply to upcoming tracks in your queue.'}
>
  {#if networkKind !== 'unknown'}
    <GroupedList.Row
      label="Detected connection"
      value={networkKind === 'cellular' ? 'Cellular' : 'Wi-Fi'}
    />
  {/if}
  <SwitchRow
    label="Use cellular quality on this device"
    sublabel={networkKind === 'unknown'
      ? 'Manual override when network type is unavailable'
      : 'Force cellular bitrate even while on Wi-Fi'}
    checked={cellularOverride}
    onCheckedChange={(checked) => playbackQualityStore.setCellularOverride(checked)}
  />
</GroupedList.Section>
