<script lang="ts">
  import DownloadMark from './DownloadMark.svelte';
  import type { DownloadMarkState } from '#lib/download-status.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';

  type Props = {
    songId: number;
    class?: string;
  };
  const { songId, class: className }: Props = $props();

  const LABEL: Record<DownloadMarkState, string> = {
    ready: 'Downloaded',
    waiting: 'Downloading',
    'waiting-wifi': 'Waiting for Wi-Fi to download',
    failed: 'Download failed'
  };

  const mark = $derived.by((): DownloadMarkState | null => {
    const state = downloadsStore.available ? downloadsStore.stateOf(songId) : null;
    return state === 'waiting' && downloadsStore.waitsForWifi ? 'waiting-wifi' : state;
  });
</script>

{#if mark}
  <DownloadMark state={mark} label={LABEL[mark]} class={className} />
{/if}
