<script lang="ts">
  import type { Snippet } from 'svelte';
  import { formatDuration } from '#lib/formatters.ts';
  import type { ShareAudioController } from './share-audio-controller.svelte.ts';
  import ShareVolumeControl from './ShareVolumeControl.svelte';

  export interface ShareQueuePreviewEntry {
    id: number;
    title: string;
    artist: string;
    durationSeconds?: number | null;
    onSelect: () => void;
  }

  type Props = {
    controller: ShareAudioController;
    wide: boolean;
    trackTitle: string;
    isCurrentlyLoaded: boolean;
    isCurrentlyPlaying: boolean;
    durationSeconds?: number | null;
    metaLine?: string;
    showQueuePreview?: boolean;
    queuePreview?: readonly ShareQueuePreviewEntry[];
    volumeClass: string;
    art: Snippet;
    titleBlock: Snippet;
    transport: Snippet<[layout?: Snippet<[Snippet, Snippet, Snippet]>]>;
  };

  const {
    controller,
    wide,
    trackTitle,
    isCurrentlyLoaded,
    isCurrentlyPlaying,
    durationSeconds = null,
    metaLine = '',
    showQueuePreview = false,
    queuePreview = [],
    volumeClass,
    art,
    titleBlock,
    transport
  }: Props = $props();

  const elapsed = $derived(
    isCurrentlyLoaded && controller.currentTime > 0
      ? formatDuration(controller.currentTime)
      : '0:00'
  );
  const upcoming = $derived(queuePreview.slice(0, wide ? 5 : 3));
</script>

<section data-mh-console aria-label="MH-1 Player">
  <div data-mh-console-plate data-playing={isCurrentlyPlaying || undefined} aria-hidden="true">
    <strong>MH-1</strong> Player
  </div>
  {#snippet layout(scrubber: Snippet, times: Snippet, buttons: Snippet)}
    <div data-mh-console-art>{@render art()}</div>
    <div data-mh-np="readout">
      {#if metaLine}<p data-mh-console-meta>{metaLine}</p>{/if}
      {@render titleBlock()}
      <span data-mh-console-clock aria-hidden="true">{elapsed}</span>
    </div>
    <div data-mh-console-rocker>{@render buttons()}</div>
    <div data-mh-console-like>
      <div class={volumeClass} data-mh-np="volume">
        <ShareVolumeControl {controller} />
      </div>
    </div>
    <div data-mh-console-scrub data-drag-ignore>
      {@render scrubber()}
      {@render times()}
    </div>
  {/snippet}
  <div data-mh-np="keys">{@render transport(layout)}</div>
  {#if showQueuePreview}
    <div data-mh-console-queue>
      <div aria-hidden="true"><span>No</span><span>Title</span><span>Time</span></div>
      <ol aria-label="Queue preview">
        <li aria-current="true">
          <span>01</span><span>{trackTitle}</span><span>{formatDuration(durationSeconds)}</span>
        </li>
        {#each upcoming as entry, index (`${entry.id}:${index}`)}
          <li>
            <button
              type="button"
              onclick={entry.onSelect}
              aria-label={`Play ${entry.title} by ${entry.artist} now`}
            >
              <span>{String(index + 2).padStart(2, '0')}</span>
              <span>{entry.title} <small>{entry.artist}</small></span>
              <span>{formatDuration(entry.durationSeconds)}</span>
            </button>
          </li>
        {/each}
      </ol>
    </div>
  {/if}
</section>
