<script lang="ts">
  import { qualityGradingErrorAnnouncement } from '#lib/announcements.ts';
  import FeatureSetupNotice from '#lib/components/settings/FeatureSetupNotice.svelte';
  import { instanceGroupHref } from '#lib/components/settings/sections.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LinearProgress } from '#lib/components/ui/progress/index.ts';
  import type { GradingRunController } from '#lib/quality/grading-run.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { Loader2, TriangleAlert } from '@lucide/svelte';

  /**
   * Shared status notices for `/quality` and `/album-quality`: configuration/disabled setup
   * prompts, OpenRouter credit or failure errors (`lastError`), and the inline determinate
   * progress card while a grading run is active.
   */
  type Props = {
    run: GradingRunController;
    /** Target noun used in setup descriptions, e.g. `"tracks"` or `"albums"`. */
    target: string;
    /** Accessible label for the determinate progress bar. */
    progressLabel: string;
    /** Optional fallback flag when a trigger failed with an unavailability error. */
    unavailable?: boolean;
  };

  const { run, target, progressLabel, unavailable = false }: Props = $props();

  let lastGradingErrorKey: string | null = null;
  $effect(() => {
    const gradingError = run.lastError;
    if (!gradingError) {
      lastGradingErrorKey = null;
      return;
    }
    const key = `${gradingError.code ?? ''}:${gradingError.message ?? ''}`;
    if (key === lastGradingErrorKey) return;
    lastGradingErrorKey = key;
    const message = qualityGradingErrorAnnouncement(gradingError);
    if (message) {
      liveAnnouncer.announce(message, {
        politeness: 'assertive',
        channel: 'quality-grading-error'
      });
    }
  });
</script>

{#if !run.aiGradingConfigured || unavailable}
  <FeatureSetupNotice
    title="AI quality grading is not configured"
    description={`Add your OpenRouter API key in Keys and integrations to start grading ${target}.`}
    nonAdminDescription="AI quality grading is not turned on for this server. Ask your server administrator to configure it."
    actionLabel="Configure AI grading in Settings"
    settingsHref={instanceGroupHref('ai-grading')}
    settingsLocation="Keys and integrations · AI grading"
  />
{:else if run.canGrade && !run.aiGradingEnabled}
  <FeatureSetupNotice
    title="AI quality grading is turned off"
    description={`Enable AI quality grading in Keys and integrations to start grading ${target}.`}
    actionLabel="Enable AI grading in Settings"
    settingsHref={instanceGroupHref('ai-grading')}
    settingsLocation="Keys and integrations · AI grading"
  />
{/if}

{#if run.lastError}
  <GroupedList.Section>
    <GroupedList.Row
      role="alert"
      aria-live="off"
      icon={TriangleAlert}
      iconClass="bg-destructive/12 text-destructive-text"
    >
      <span class="text-subheadline md:text-nav-sm">
        {#if run.lastError.code === 'out_of_credits'}
          AI quality grading is paused — your OpenRouter account is out of credits. Add credits at
          <a
            href="https://openrouter.ai/settings/credits"
            target="_blank"
            rel="noopener noreferrer"
            class="text-primary font-medium underline"
          >
            openrouter.ai/settings/credits
          </a>
          and grading resumes automatically.
        {:else}
          AI quality grading is failing: {run.lastError.message ?? 'unknown error'}.
        {/if}
      </span>
    </GroupedList.Row>
  </GroupedList.Section>
{/if}

{#if run.running}
  <GroupedList.Section footer="Rollups refresh when it finishes.">
    <GroupedList.Row>
      {#snippet leading()}
        <Loader2 class="text-primary size-5 animate-spin" aria-hidden="true" />
      {/snippet}
      <div class="flex items-center justify-between gap-2">
        <span class="text-body text-foreground font-medium tabular-nums md:text-sm">
          {#if run.progress}
            Grading {run.progress.processed.toLocaleString()} of
            {run.progress.total.toLocaleString()}
          {:else if run.busy}
            Queuing…
          {:else}
            Grading in progress
          {/if}
        </span>
        {#if run.percent != null}
          <span class="text-subheadline text-primary font-semibold tabular-nums md:text-xs">
            {run.percent}%
          </span>
        {/if}
      </div>
      {#if run.progress}
        <LinearProgress
          label={progressLabel}
          value={run.progress.processed}
          max={run.progress.total}
          class="mt-2 mb-0.5"
        />
      {/if}
    </GroupedList.Row>
  </GroupedList.Section>
{/if}
