<script lang="ts">
  import { onMount } from 'svelte';
  import { poll } from '#lib/poll.ts';
  import { CircleAlert } from '@lucide/svelte';
  import { fetchQualityProgress, type QualityProgress } from '#lib/api-client.ts';
  import * as Alert from '#lib/components/ui/alert/index.js';
  import { qualityGradingErrorAnnouncement } from '#lib/announcements.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

  const POLL_INTERVAL_MS = 15_000;

  // Shell banner policy: `visible` reports the underlying error state upward,
  // `suppressed` hides this banner while a higher-priority one (offline) shows.
  type Props = { visible?: boolean; suppressed?: boolean };
  let { visible = $bindable(false), suppressed = false }: Props = $props();

  let lastError = $state<QualityProgress['lastError']>(null);

  // The server suppresses `lastError` when grading is disabled or unconfigured, so a non-null
  // value here always means "grading is on and erroring". A failed fetch leaves it null → nothing shows.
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

  async function refresh(): Promise<void> {
    try {
      const p = await fetchQualityProgress();
      lastError = p.lastError ?? null;
    } catch {
      lastError = null;
    }
  }

  onMount(() => poll(() => void refresh(), POLL_INTERVAL_MS, { immediate: true }));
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
          class="font-medium underline">openrouter.ai/settings/credits</a
        >
        and grading resumes automatically.
      {:else}
        AI quality grading is failing: {lastError.message ?? 'unknown error'}.
      {/if}
    </Alert.Description>
  </Alert.Root>
{/if}
