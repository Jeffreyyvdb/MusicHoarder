<script lang="ts">
  import { Loader2 } from '@lucide/svelte';
  import { liveAnnouncer, type LivePoliteness } from '#lib/stores/live-announcer.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    kind: 'loading' | 'empty';
    message: string;
    /** Route the status announcement through the persistent live region. Defaults to `true`. */
    announce?: boolean;
    /** Optional channel key passed to `liveAnnouncer.announce` to isolate throttling. */
    announceChannel?: string;
    /** Live-region politeness passed to `liveAnnouncer.announce`. Defaults to `'polite'`. */
    politeness?: LivePoliteness;
    /** Render `message` as screen-reader-only text (e.g. for spinner-only loading layouts). */
    srOnlyMessage?: boolean;
    /** Optional class overrides for the loading spinner icon. */
    spinnerClass?: string;
    class?: string;
  };

  const {
    kind,
    message,
    announce = true,
    announceChannel,
    politeness = 'polite',
    srOnlyMessage = false,
    spinnerClass,
    class: className
  }: Props = $props();

  $effect(() => {
    if (!announce) return;
    liveAnnouncer.announce(message, {
      politeness,
      channel: announceChannel
    });
  });
</script>

{#if kind === 'loading'}
  <div
    role="status"
    aria-live={announce ? 'off' : undefined}
    class={cn(
      'text-muted-foreground text-subheadline flex items-center justify-center gap-2 py-10 md:text-sm',
      className
    )}
  >
    <Loader2 class={cn('size-4 animate-spin', spinnerClass)} aria-hidden="true" />
    {#if srOnlyMessage}
      <span class="sr-only">{message}</span>
    {:else}
      {message}
    {/if}
  </div>
{:else}
  <div
    role="status"
    aria-live={announce ? 'off' : undefined}
    class={cn(
      'bg-card text-muted-foreground text-subheadline rounded-xl px-4 py-8 text-center md:text-sm',
      className
    )}
  >
    {message}
  </div>
{/if}
