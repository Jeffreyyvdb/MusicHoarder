<script lang="ts">
  import { untrack } from 'svelte';
  import { CircleAlert } from '@lucide/svelte';
  import * as Alert from '#lib/components/ui/alert/index.js';
  import { qualityGradingErrorAnnouncement } from '#lib/announcements.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { qualityProgressStore } from '#lib/stores/quality-progress.svelte.ts';

  const POLL_INTERVAL_MS = 30_000;

  // Shell banner policy: `visible` reports the underlying error state upward,
  // `suppressed` hides this banner while a higher-priority one (offline) shows.
  type Props = { visible?: boolean; suppressed?: boolean };
  let { visible = $bindable(false), suppressed = false }: Props = $props();

  // The server suppresses `lastError` when grading is disabled or unconfigured, so a non-null
  // value here always means "grading is on and erroring". A failed fetch leaves it null → nothing shows.
  const lastError = $derived(qualityProgressStore.lastError);
  const outOfCredits = $derived(lastError?.code === 'out_of_credits');

  $effect(() => {
    visible = lastError !== null;
  });

  let lastAnnounced: string | null = null;
  $effect(() => {
    if (!lastError || suppressed) {
      lastAnnounced = null;
      return;
    }
    const message = qualityGradingErrorAnnouncement(lastError);
    if (!message || message === lastAnnounced) return;
    lastAnnounced = message;
    liveAnnouncer.announce(message, { politeness: 'assertive', channel: 'banner-grading' });
  });

  // Pause this banner's subscription while a higher-priority banner suppresses it; when
  // `suppressed` returns to `false`, re-subscribing refreshes immediately if the snapshot is stale.
  $effect(() => {
    if (suppressed) return;
    return untrack(() =>
      qualityProgressStore.subscribe({
        intervalMs: POLL_INTERVAL_MS,
        pauseWhenDisabled: true
      })
    );
  });
</script>

{#if lastError && !suppressed}
  <Alert.Root
    variant="destructive"
    role={undefined}
    class="border-destructive/40 bg-destructive/10 mx-4 my-2 w-auto"
  >
    <CircleAlert class="size-4" />
    <Alert.Description class="min-w-0 break-words">
      {#if outOfCredits}
        AI quality grading is paused — your OpenRouter account is out of credits. Add credits at
        <a
          href="https://openrouter.ai/settings/credits"
          target="_blank"
          rel="noopener noreferrer"
          class="font-medium underline"
        >
          openrouter.ai/settings/credits
        </a>
        and grading resumes automatically.
      {:else}
        AI quality grading is failing: {lastError.message ?? 'unknown error'}.
      {/if}
    </Alert.Description>
  </Alert.Root>
{/if}
