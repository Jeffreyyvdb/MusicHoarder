<script lang="ts">
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { mediaAppearance } from '#lib/hardware/hardware-mode.svelte.ts';
  import { SegmentedControl, tabpanelProps } from '#lib/components/ui/segmented-control/index.ts';
  import type { AiLyrics, LyricsSource } from '#lib/lyrics/ai-lyrics.svelte.ts';
  import type { LyricsDoc } from '#lib/lyrics/lyrics-doc.svelte.ts';
  import LyricsCompareColumn from './LyricsCompareColumn.svelte';

  /**
   * "Compare versions" on a phone: a nested sheet over Now Playing with a LRCLIB | AI switch, one
   * version at a time, each with "Use as player default". It is mounted by TrackPanel itself, not
   * by the lyrics view, so ⋯ › Lyrics › Compare versions… opens it from the artwork or Info too.
   */
  type Props = {
    open: boolean;
    ai: AiLyrics;
    songId: number;
    lrclibDoc: LyricsDoc;
    aiDoc: LyricsDoc;
    isCurrentlyLoaded: boolean;
    lrclibUrl?: string;
  };
  let {
    open = $bindable(false),
    ai,
    songId,
    lrclibDoc,
    aiDoc,
    isCurrentlyLoaded,
    lrclibUrl
  }: Props = $props();

  const tabIdPrefix = $props.id();
  let side = $state<LyricsSource>('lrclib');
  const items = $derived<{ value: LyricsSource; label: string }[]>([
    { value: 'lrclib', label: lrclibDoc.sourceLabel },
    { value: 'transcribed', label: 'AI' }
  ]);
</script>

<BottomSheet.Root
  bind:open
  nested
  class={mediaAppearance()}
  title="Compare lyrics"
  description="Pick which version the player shows."
>
  {#snippet trailing()}
    <BottomSheet.Action prominent onclick={() => (open = false)}>Done</BottomSheet.Action>
  {/snippet}
  <div class="flex flex-col gap-3 px-4">
    <SegmentedControl
      {items}
      bind:value={side}
      label="Lyrics version"
      role="tablist"
      idPrefix={tabIdPrefix}
    />
    <div {...tabpanelProps(tabIdPrefix, side)} class="flex h-[50svh] min-h-0 flex-col">
      <LyricsCompareColumn
        {ai}
        {songId}
        source={side}
        doc={side === 'lrclib' ? lrclibDoc : aiDoc}
        {isCurrentlyLoaded}
        lrclibUrl={side === 'lrclib' ? lrclibUrl : undefined}
      />
    </div>
  </div>
</BottomSheet.Root>
