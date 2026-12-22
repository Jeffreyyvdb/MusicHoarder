<script lang="ts">
  import { Pause, Play } from '@lucide/svelte';
  import { Button, type ButtonSize } from '#lib/components/ui/button/index.ts';
  import { playerStore, type PlayerSong } from '#lib/stores/player.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import { isPreviewPlaying, toggleInboxPreview } from './inbox-preview';

  type Props = {
    song: PlayerSong;
    size?: ButtonSize;
    compact?: boolean;
    class?: string;
  };

  const { song, size = 'sm', compact = false, class: className }: Props = $props();

  const playing = $derived(isPreviewPlaying(song, playerStore.currentSong, playerStore.isPlaying));
  const label = $derived(playing ? 'Pause' : 'Preview');
  const accessibleLabel = $derived(
    playing ? `Pause preview of ${song.title}` : `Preview ${song.title}`
  );
</script>

<Button
  variant={playing ? 'tinted' : 'outline'}
  size={compact ? 'default' : size}
  class={cn('gap-1.5', compact && 'h-9 shrink-0 rounded-full px-3.5 text-sm', className)}
  aria-label={accessibleLabel}
  aria-pressed={playing}
  onclick={() => void toggleInboxPreview(song)}
>
  {#if playing}
    <Pause class="size-3.5" aria-hidden="true" />
  {:else}
    <Play class="size-3.5" aria-hidden="true" />
  {/if}
  <span>{label}</span>
</Button>
