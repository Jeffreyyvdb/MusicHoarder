<script lang="ts">
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { onMount } from 'svelte';
  import { page } from '$app/state';
  import { Disc3, History, Loader2, RefreshCw, Sparkles } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { Skeleton, SkeletonRegion } from '#lib/components/ui/skeleton/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import GradingNotices from '#lib/components/quality/GradingNotices.svelte';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { createGradingRunController } from '#lib/quality/grading-run.svelte.ts';
  import {
    fetchAlbumQualityOverview,
    fetchAlbumQualityProgress,
    gradeAllAlbums,
    gradeOutdatedAlbums,
    isPermissionError,
    type AlbumQualityOverview,
    type AlbumQualityRow
  } from '#lib/api-client.ts';
  import { verdictBadge, scoreColor, verdictGlyph } from '#lib/quality-ui.ts';
  import { cn } from '#lib/utils.ts';

  // Album matches: how well each owned album matches its canonical release. The bar carries one
  // prominent action (Grade all albums, which asks first: it spends AI credits) and a More menu
  // (Re-grade outdated, Refresh); a run shows its progress in the subtitle and a determinate bar
  // under the title. The page is one scroller: the rollup, then the worst offenders as rows that
  // open the album.

  let overview = $state<AlbumQualityOverview | null>(null);
  let loading = $state(true);
  let error = $state<string | null>(null);
  /** Starting a run failed (grading off or unconfigured): a notice row until the next attempt. */
  let gradeUnavailable = $state(false);
  let confirmGradeAll = $state(false);
  let destroyed = false;

  const admin = $derived(isAdmin(page.data.user));
  const gradingRun = createGradingRunController({
    user: () => page.data.user,
    fetchProgress: fetchAlbumQualityProgress,
    gradeAll: gradeAllAlbums,
    gradeOutdated: gradeOutdatedAlbums,
    onComplete: () => load(),
    pollIntervalMs: 1500
  });

  const gradeDisabledTitle = $derived(
    !gradingRun.aiGradingConfigured
      ? 'AI quality grading is not turned on for this server'
      : !gradingRun.aiGradingEnabled
        ? 'AI quality grading is turned off in Settings'
        : undefined
  );

  async function load() {
    loading = true;
    try {
      const [overviewResult] = await Promise.all([
        fetchAlbumQualityOverview(),
        gradingRun.loadProgress()
      ]);
      if (destroyed) return;
      overview = overviewResult;
      error = null;
    } catch (e) {
      if (destroyed) return;
      error = e instanceof Error ? e.message : 'Failed to load album quality overview';
    } finally {
      if (!destroyed) loading = false;
    }
  }

  onMount(() => {
    void load();
    return () => {
      destroyed = true;
      gradingRun.destroy();
    };
  });

  /** Deep-link to an album in the library (matches AlbumSummary.key). */
  function albumHref(row: AlbumQualityRow): string {
    // By the owned songs' names: the provider's title can carry an edition theirs do not.
    const artist = row.ownedArtist ?? row.artist ?? '';
    const album = row.ownedAlbum ?? row.album ?? '';
    const key = `${artist.toLowerCase()}::${album.toLowerCase()}`;
    return `/library?album=${encodeURIComponent(key)}`;
  }

  async function regrade(outdatedOnly = false) {
    gradeUnavailable = false;
    const result = await gradingRun.start(outdatedOnly ? 'outdated' : 'all');
    if (result.status === 'empty') {
      // A passing confirmation, not a state of the page: it must not take over the subtitle.
      toast.success('Everything is up to date', { description: 'No album needed grading.' });
    } else if (result.status === 'error') {
      // This account may not grade (the read-only demo): say so, rather than blame the server.
      if (isPermissionError(result.error))
        toast.error(result.error instanceof Error ? result.error.message : 'Not allowed');
      else gradeUnavailable = true;
    }
  }

  const lib = $derived(overview?.library);

  const progressText = $derived(
    gradingRun.busy
      ? 'Queuing…'
      : gradingRun.active
        ? gradingRun.progress
          ? `Grading ${gradingRun.progress.processed.toLocaleString()} of ${gradingRun.progress.total.toLocaleString()}…`
          : 'Grading in progress…'
        : null
  );

  const headerMeta = $derived(
    progressText ??
      (overview && lib
        ? `${lib.graded.toLocaleString()} graded · ${Math.round(overview.coverage * 100)}% coverage${lib.averageScore != null ? ` · avg ${lib.averageScore}` : ''}`
        : loading
          ? null
          : undefined)
  );

  const rollup = $derived(
    overview && lib
      ? [
          { label: 'Graded', value: lib.graded.toLocaleString() },
          { label: 'Coverage', value: `${Math.round(overview.coverage * 100)}%` },
          { label: 'Avg score', value: lib.averageScore != null ? String(lib.averageScore) : '—' },
          {
            label: 'Wrong',
            value: lib.verdicts.wrong.toLocaleString(),
            tone: lib.verdicts.wrong > 0 ? 'text-destructive-text' : undefined
          },
          {
            label: 'Questionable',
            value: lib.verdicts.questionable.toLocaleString(),
            tone: lib.verdicts.questionable > 0 ? 'text-warning-text' : undefined
          },
          { label: 'Excellent', value: lib.verdicts.excellent.toLocaleString() }
        ]
      : []
  );
</script>

{#snippet gradeActions()}
  <!-- Sparkles is the grading glyph (AI quality's Re-grade uses it too); the circular arrow
       is kept for Refresh alone, in More. -->
  <Button
    onclick={() => (confirmGradeAll = true)}
    busy={gradingRun.running}
    disabled={!gradingRun.canTrigger}
    title={gradeDisabledTitle}
    class="rounded-full"
  >
    {#if gradingRun.running}
      <Loader2 class="animate-spin" aria-hidden="true" />
    {:else}
      <Sparkles aria-hidden="true" />
    {/if}
    <!-- The phone bar shows the glyph alone; the words stay its accessible name. -->
    <span class="max-md:sr-only">Grade all albums</span>
  </Button>
{/snippet}

<!-- One scroller; the nav bar is its first child. -->
<div class="bg-background-grouped flex min-h-0 flex-1 flex-col">
  <ScrollArea class="min-h-0 flex-1" viewportClass="overscroll-contain">
    <PageToolbarV2
      title="Album matches"
      meta={headerMeta}
      actions={admin ? gradeActions : undefined}
      grouped
    >
      {#snippet more(DropdownMenu)}
        {#if admin && overview && overview.outdatedCount > 0}
          <DropdownMenu.Item onSelect={() => regrade(true)} disabled={!gradingRun.canTrigger}>
            <History />
            Re-grade {overview.outdatedCount.toLocaleString()} outdated
          </DropdownMenu.Item>
        {/if}
        <DropdownMenu.Item onSelect={load}>
          <RefreshCw />
          Refresh
        </DropdownMenu.Item>
      {/snippet}
    </PageToolbarV2>

    <div class="mx-auto flex w-full max-w-4xl flex-col gap-7 pt-2 pb-8 md:gap-6 md:px-7 md:pt-6">
      <GradingNotices
        run={gradingRun}
        target="albums"
        progressLabel="Album grading progress"
        unavailable={gradeUnavailable}
      />

      {#if error && (!overview || lib === undefined)}
        <LoadErrorState
          variant="row"
          title="Couldn't load album grades"
          detail={error}
          onRetry={load}
          retrying={loading}
        />
      {:else if loading && (!overview || lib === undefined)}
        <SkeletonRegion label="Loading album grades…" announceChannel="album-quality-loading">
          <GroupedList.Section>
            {#each Array(5) as _, i (i)}
              <div class="flex items-center justify-between px-4 py-3">
                <Skeleton class="h-4 w-24" />
                <Skeleton class="h-4 w-10" />
              </div>
            {/each}
          </GroupedList.Section>
        </SkeletonRegion>
      {:else if !overview || lib === undefined}
        <p class="text-body text-muted-foreground px-8 py-14 text-center md:text-sm">
          No album grades yet.
        </p>
      {:else}
        {#if error}
          <LoadErrorState
            variant="banner"
            title="Couldn't refresh album grades"
            detail={error}
            onRetry={load}
            retrying={loading}
          />
        {/if}
        <!-- Rollup: value rows on a phone, a strip of six figures on a desktop. -->
        <GroupedList.Section headingLevel={2} header="Summary">
          <div class="md:hidden">
            {#each rollup as r (r.label)}
              <GroupedList.Row label={r.label}>
                {#snippet trailing()}
                  <span class={cn('text-body tabular-nums', r.tone ?? 'text-muted-foreground')}>
                    {r.value}
                  </span>
                {/snippet}
              </GroupedList.Row>
            {/each}
          </div>
          <div class="divide-separator hidden grid-cols-6 divide-x md:grid">
            {#each rollup as r (r.label)}
              <div class="min-w-0 px-4 py-3.5">
                <div class={cn('text-lg font-semibold tabular-nums', r.tone)}>{r.value}</div>
                <div class="text-muted-foreground truncate text-xs">{r.label}</div>
              </div>
            {/each}
          </div>
        </GroupedList.Section>

        <!-- Worst offenders: each row opens the album. -->
        <GroupedList.Section
          headingLevel={2}
          header="Worst matches"
          footer={overview.worstOffenders.length > 0
            ? 'Owned tracks against the canonical release, worst grade first.'
            : undefined}
        >
          {#if overview.worstOffenders.length === 0}
            <div class="flex flex-col items-center gap-2 px-6 py-10 text-center">
              <Disc3 class="text-muted-foreground size-8" aria-hidden="true" />
              <p class="text-body text-muted-foreground md:text-sm">
                {admin ? 'No graded albums yet — run “Grade all albums”.' : 'No graded albums yet.'}
              </p>
            </div>
          {:else}
            {#each overview.worstOffenders as row (row.canonicalAlbumId)}
              <GroupedList.Row href={albumHref(row)} chevron>
                {#snippet leading()}
                  <span
                    class={cn(
                      'text-caption-1 inline-flex h-6 w-14 shrink-0 items-center justify-center gap-1 rounded-full border font-semibold tabular-nums',
                      verdictBadge(row.verdict)
                    )}
                  >
                    <span aria-hidden="true">{verdictGlyph(row.verdict)}</span>
                    <span class={scoreColor(row.score)}>{row.score}</span>
                    <span class="sr-only">{row.verdict}</span>
                  </span>
                {/snippet}
                <span class="flex min-w-0 items-center gap-1.5">
                  <span class="text-body truncate md:text-sm">{row.album ?? '—'}</span>
                  {#if row.isOutdated}
                    <span
                      class="text-caption-1 bg-warning/6 text-warning-text dark:bg-warning/15 inline-flex shrink-0 items-center gap-1 rounded-full px-1.5 py-px"
                    >
                      <History class="size-3" aria-hidden="true" /> Outdated
                    </span>
                  {/if}
                </span>
                <span class="text-subheadline text-muted-foreground line-clamp-2 md:text-xs">
                  {row.artist ?? '—'} · {row.ownedTrackCount} of {row.canonicalTrackCount} owned
                  {#if row.summary}— {row.summary}{/if}
                </span>
              </GroupedList.Row>
            {/each}
          {/if}
        </GroupedList.Section>
      {/if}
    </div>
  </ScrollArea>
</div>

{#if admin}
  <AlertDialog.Root bind:open={confirmGradeAll}>
    <AlertDialog.Content>
      <AlertDialog.Header>
        <AlertDialog.Title>Grade all albums?</AlertDialog.Title>
        <AlertDialog.Description>
          Queues every linked album for the AI grader, to check it against its canonical release.
          Albums unchanged since their last grade are skipped; the rest use your OpenRouter credits.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
        <AlertDialog.Action
          onclick={() => {
            confirmGradeAll = false;
            void regrade(false);
          }}
        >
          Grade all
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>
{/if}
