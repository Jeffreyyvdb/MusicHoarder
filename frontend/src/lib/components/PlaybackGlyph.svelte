<script lang="ts">
  import { Pause, Play, RotateCw } from '@lucide/svelte';
  import PlaybackSpinner from '#lib/components/PlaybackSpinner.svelte';
  import { isPlaybackBusy, type PlaybackStatus } from '#lib/playback-status.ts';

  type Props = {
    status: PlaybackStatus;
    /** Size classes. */
    class: string;
    /** The Play triangle's nudge to its optical centre. */
    nudge?: string;
    /** For Play and Pause; the default is Lucide's own. */
    strokeWidth?: number;
  };
  const { status, class: size, nudge = 'translate-x-px', strokeWidth = 2 }: Props = $props();
</script>

<!-- What a Play button shows for each status: a bare <svg>, like PlaybackSpinner. -->
{#if isPlaybackBusy(status)}
  <PlaybackSpinner class={size} />
{:else if status === 'failed'}
  <RotateCw class={size} strokeWidth={2} />
{:else if status === 'playing'}
  <Pause class={size} fill="currentColor" {strokeWidth} />
{:else}
  <Play class="{size} {nudge}" fill="currentColor" {strokeWidth} />
{/if}
