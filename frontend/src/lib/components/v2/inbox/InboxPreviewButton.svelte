<script lang="ts">
  import { AlertCircle, Loader2, Pause, Play } from '@lucide/svelte';
  import { Button, type ButtonSize, type ButtonVariant } from '#lib/components/ui/button/index.ts';
  import { inboxPreviewStore } from '#lib/stores/inbox-preview.svelte.ts';
  import type { PlayerSong } from '#lib/stores/player.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import { previewStatusForSong, toggleInboxPreview } from './inbox-preview';

  type Props = {
    song: PlayerSong;
    size?: ButtonSize;
    compact?: boolean;
    class?: string;
  };

  const { song, size = 'sm', compact = false, class: className }: Props = $props();

  const status = $derived(
    previewStatusForSong(song, inboxPreviewStore.currentSong, inboxPreviewStore.status)
  );
  const loading = $derived(status === 'loading');
  const playing = $derived(status === 'playing');
  const failed = $derived(status === 'error');
  const errorMessage = $derived(failed ? inboxPreviewStore.errorMessage : null);

  const variant = $derived<ButtonVariant>(
    failed ? 'destructive' : playing || loading ? 'tinted' : 'outline'
  );
  const label = $derived(loading ? 'Loading' : playing ? 'Pause' : failed ? 'Retry' : 'Preview');
  const accessibleLabel = $derived(
    loading
      ? `Cancel preview of ${song.title}`
      : playing
        ? `Pause preview of ${song.title}`
        : failed
          ? errorMessage
            ? `Preview failed for ${song.title}: ${errorMessage} Retry preview`
            : `Preview failed for ${song.title}. Retry preview`
          : `Preview ${song.title}`
  );
</script>

<Button
  {variant}
  size={compact ? 'default' : size}
  class={cn('gap-1.5', compact && 'h-9 shrink-0 rounded-full px-3.5 text-sm', className)}
  aria-label={accessibleLabel}
  aria-pressed={playing || loading}
  aria-busy={loading ? 'true' : undefined}
  title={errorMessage ?? undefined}
  onclick={() => void toggleInboxPreview(song)}
>
  {#if loading}
    <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
  {:else if playing}
    <Pause class="size-3.5" aria-hidden="true" />
  {:else if failed}
    <AlertCircle class="size-3.5" aria-hidden="true" />
  {:else}
    <Play class="size-3.5" aria-hidden="true" />
  {/if}
  <span>{label}</span>
</Button>
