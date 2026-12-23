<script lang="ts">
  import { ArrowDownToLine, CircleAlert, WifiOff } from '@lucide/svelte';
  import type { DownloadMarkState } from '#lib/download-status.ts';
  import { cn } from '#lib/utils.ts';

  // The one mark for "is this on the phone", on tracks, collections and the download button. Only
  // music that plays without a connection gets the filled tint; everything else stays quiet, and
  // the Downloads page says what to do about it.
  type Props = {
    state: DownloadMarkState;
    /** Spoken name. Leave it out where the text beside the mark already says it. */
    label?: string;
    class?: string;
  };
  const { state, label, class: className }: Props = $props();

  const a11y = $derived(
    label ? ({ role: 'img', 'aria-label': label } as const) : ({ 'aria-hidden': true } as const)
  );
  const quiet = $derived(cn('text-muted-foreground size-3.5 shrink-0', className));
</script>

{#if state === 'ready'}
  <svg viewBox="0 0 16 16" class={cn('text-primary size-3.5 shrink-0', className)} {...a11y}>
    <circle cx="8" cy="8" r="8" fill="currentColor" />
    <path
      class="text-primary-foreground"
      d="M8 4v7.5M4.75 8.5 8 11.75l3.25-3.25"
      fill="none"
      stroke="currentColor"
      stroke-width="1.75"
      stroke-linecap="round"
      stroke-linejoin="round"
    />
  </svg>
{:else if state === 'waiting-wifi'}
  <WifiOff class={quiet} {...a11y} />
{:else if state === 'waiting'}
  <ArrowDownToLine class={quiet} {...a11y} />
{:else}
  <CircleAlert class={quiet} {...a11y} />
{/if}
