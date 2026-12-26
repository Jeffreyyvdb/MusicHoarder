<script lang="ts">
  import {
    fetchEnrichmentDetail,
    fetchSongQualityGrade,
    gradeSong,
    copyQualitySongDossier,
    type QualitySongRow
  } from '#lib/api-client.ts';
  import {
    candidatesFromDetail,
    beforeAfterRows,
    buildOriginMatrix,
    buildDestinationPath,
    type EditableFieldKey
  } from '#lib/review-helpers.ts';
  import {
    verdictTone,
    toneText,
    toneGlyph,
    toneBorder,
    classifyBucket,
    issueLabel
  } from '#lib/quality-ui.ts';
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { SegmentedControl, tabpanelProps } from '#lib/components/ui/segmented-control/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import CandidateGrid from '#lib/components/review/CandidateGrid.svelte';
  import BeforeAfterView from '#lib/components/review/BeforeAfterView.svelte';
  import OriginMatrixView from '#lib/components/review/OriginMatrixView.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import type { NavBack } from '#lib/nav.ts';
  import { cleanDisplayName } from '#lib/formatters.ts';
  import { coverUrlForSongId } from '#lib/components/v2/inbox/song-cover.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import {
    Check,
    CircleHelp,
    Copy,
    History,
    Loader2,
    Sparkles,
    TriangleAlert,
    X
  } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import {
    createQualityDetailLoader,
    type QualityDetailLoader
  } from './quality-detail-loader.svelte.ts';

  // One graded song: the algorithm's verdict against the AI's, the grader's reasoning, and the
  // provenance dossier. Two presentations:
  //  - `pane` (the desktop split view): a card column with its own scroll and an action bar.
  //  - `page` (the phone and tablet drill-down, pushed as /quality?detail=<id>): it renders the
  //    page's nav bar itself — so the bar is the first child of the page scroller — with Re-grade
  //    as the one prominent action and Copy dossier / View timeline in More; the content flows
  //    in the page's single scroller.
  type Props = {
    row: QualitySongRow | null;
    onRegraded?: () => void;
    layout?: 'pane' | 'page';
    /** `page`: where the nav bar's Back goes (the list). */
    back?: NavBack | null;
    /** `page`: the subtitle under the inline title, e.g. "3 of 57". */
    position?: string;
    /** Optional dossier loader override (defaults to the API-backed per-song cache). */
    loader?: QualityDetailLoader;
  };

  const {
    row,
    onRegraded,
    layout = 'pane',
    back,
    position,
    loader: providedLoader
  }: Props = $props();

  const defaultLoader = createQualityDetailLoader({
    fetchEnrichmentDetail,
    fetchSongQualityGrade
  });
  const loader = $derived(providedLoader ?? defaultLoader);
  let regradeBusy = $state(false);
  let view = $state<'before' | 'matrix'>('before');

  // Lazily load the provenance dossier + latest grade for the selected song (cached per id).
  $effect(() => {
    loader.ensureLoaded(row?.songId);
  });

  const detail = $derived(loader.detailOf(row?.songId));
  const grade = $derived(loader.gradeOf(row?.songId));
  const detailError = $derived(loader.errorOf(row?.songId));
  const loading = $derived(loader.isLoading(row?.songId));

  let announcedDossierLoadingFor: number | null = null;
  $effect(() => {
    const id = row?.songId ?? null;
    if (loading && !detail && !detailError && id !== null) {
      if (announcedDossierLoadingFor !== id) {
        announcedDossierLoadingFor = id;
        liveAnnouncer.announce('Loading provenance dossier…', {
          politeness: 'polite',
          channel: 'quality-detail-dossier-loading'
        });
      }
    } else {
      announcedDossierLoadingFor = null;
    }
  });

  let wasPageTrackLoading = false;
  $effect(() => {
    const isPageTrackLoading = layout === 'page' && !row;
    if (isPageTrackLoading && !wasPageTrackLoading) {
      liveAnnouncer.announce('Loading track…', {
        politeness: 'polite',
        channel: 'quality-detail-track-loading'
      });
    }
    wasPageTrackLoading = isPageTrackLoading;
  });

  // Prefer the freshly-fetched grade; fall back to the list row so the header paints instantly.
  const verdict = $derived(grade?.verdict ?? row?.verdict);
  const score = $derived(grade?.score ?? row?.score ?? null);
  const summary = $derived(grade?.summary ?? row?.summary ?? null);
  const issues = $derived(grade?.issues ?? row?.issues ?? []);
  const statusAtGrade = $derived(
    grade?.enrichmentStatusAtGrade ?? row?.enrichmentStatusAtGrade ?? null
  );
  const bucket = $derived(classifyBucket(statusAtGrade, verdict));

  const title = $derived(
    detail?.current.title ?? row?.title ?? detail?.fileName ?? row?.fileName ?? ''
  );
  const artist = $derived(detail?.current.artist ?? row?.artist ?? '');
  const album = $derived(detail?.current.album ?? row?.album ?? '');

  // Dossier inputs (read-only audit view — reuses the /review components).
  const candidates = $derived(candidatesFromDetail(detail));
  const beforeRows = $derived(beforeAfterRows(detail));
  const matrix = $derived(buildOriginMatrix(detail));
  const finalValues = $derived<Record<string, string>>(
    detail
      ? {
          title: detail.current.title ?? '',
          artist: detail.current.artist ?? '',
          albumArtist: detail.current.albumArtist ?? '',
          album: detail.current.album ?? '',
          year: detail.current.year != null ? String(detail.current.year) : '',
          trackNumber: detail.current.trackNumber != null ? String(detail.current.trackNumber) : ''
        }
      : {}
  );
  const ext = $derived(
    ((detail?.fileName ?? row?.fileName ?? '').split('.').pop() ?? '').toUpperCase() || 'FLAC'
  );
  const destinationPath = $derived(
    detail?.destinationPath ??
      grade?.destinationPathPreview ??
      row?.destinationPathPreview ??
      (detail ? buildDestinationPath(finalValues, detail.fileName) : '')
  );
  const fromFolder = $derived(
    detail ? detail.sourcePath.slice(0, detail.sourcePath.lastIndexOf('/')) : ''
  );

  // Algorithm verdict (left card) is inferred from the enrichment status at grade time.
  const algoTone = $derived(bucket === 'flagged' ? 'amber' : 'green');
  const algoLabel = $derived(bucket === 'flagged' ? "Wasn't confident" : 'Auto-accepted');
  const algoSub = $derived(
    bucket === 'flagged'
      ? detail?.matchWarnings?.length
        ? detail.matchWarnings.join('; ')
        : 'flagged for review'
      : detail?.matchConfidence != null
        ? `confidence ${detail.matchConfidence.toFixed(2)} · single-pass`
        : 'no flag raised'
  );
  const aiTone = $derived(verdictTone(verdict));
  const marker = $derived(
    bucket === 'silent'
      ? 'disagree'
      : bucket === 'flagged' || verdict === 'Ungradeable'
        ? 'neutral'
        : 'agree'
  );

  function fmtDate(iso: string | null | undefined): string {
    if (!iso) return '';
    const d = new Date(iso);
    return Number.isNaN(d.getTime()) ? '' : d.toISOString().slice(0, 10);
  }
  // The eyebrow is a status label in sentence case and the system font (it used to be a mono
  // uppercase console tag); its tone is the bucket's status colour.
  const eyebrow = $derived(
    bucket === 'flagged'
      ? 'Flagged for review'
      : bucket === 'silent'
        ? 'Silent failure'
        : bucket === 'verified'
          ? `Verified${grade?.gradedAtUtc ? ' · ' + fmtDate(grade.gradedAtUtc) : ''}`
          : verdict
            ? 'Graded'
            : 'No AI grade yet'
  );
  const eyebrowTone = $derived(
    bucket === 'silent'
      ? 'text-destructive-text'
      : bucket === 'flagged'
        ? 'text-warning-text'
        : 'text-muted-foreground'
  );

  const timelineHref = $derived(row ? `/track/${row.songId}` : '#');
  const writeLabel = $derived(bucket === 'flagged' ? 'Will write to' : 'Current write');

  const canRegrade = $derived(isAdmin(page.data.user));

  async function onRegrade() {
    if (!row || !canRegrade) return;
    const songId = row.songId; // another song may be selected before the grader answers
    regradeBusy = true;
    try {
      const r = await gradeSong(songId);
      loader.setGrade(songId, await fetchSongQualityGrade(songId));
      toast.success(
        `Re-graded: ${r.verdict ?? r.outcome}${r.score != null ? ` (${r.score})` : ''}`
      );
      onRegraded?.();
    } catch (e) {
      toast.error(e instanceof Error ? e.message : 'Grading failed');
    } finally {
      regradeBusy = false;
    }
  }

  async function onCopy() {
    if (!row) return;
    try {
      await copyQualitySongDossier(row.songId);
      toast.success(
        'Copied dossier to clipboard — paste into an AI assistant for a second opinion'
      );
    } catch (e) {
      toast.error(e instanceof Error ? e.message : 'Copy failed');
    }
  }

  const dossierTabIdPrefix = $props.id();
  const noop = (_k: EditableFieldKey, _v: string) => {};
  const views = [
    { value: 'before' as const, label: 'Before → After' },
    { value: 'matrix' as const, label: 'Origin matrix' }
  ];
</script>

{#snippet head(coverSize: number)}
  <div class="flex items-center gap-3.5">
    <Cover
      {artist}
      title={cleanDisplayName(title)}
      coverUrl={row ? coverUrlForSongId(row.songId) : null}
      size={coverSize}
      corner={6}
    />
    <div class="min-w-0 flex-1">
      <div class={cn('text-footnote font-semibold md:text-xs', eyebrowTone)}>{eyebrow}</div>
      <svelte:element
        this={layout === 'pane' ? 'h2' : 'div'}
        class="text-title-3 md:text-headline mt-0.5 line-clamp-2 md:truncate md:font-semibold"
      >
        {cleanDisplayName(title)}
      </svelte:element>
      <div class="text-subheadline text-muted-foreground truncate md:text-xs">
        {artist || 'Unknown artist'}{#if album}<span aria-hidden="true" class="mx-1">·</span><span
            class="sr-only"
          >
            ,
          </span><em>{album}</em>{/if}
      </div>
    </div>
  </div>
{/snippet}

{#snippet verdictBlock()}
  {#if verdict}
    <div
      class={cn(
        'grid grid-cols-1 items-center gap-3 rounded-xl p-4 sm:grid-cols-[1fr_auto_1fr]',
        bucket === 'silent' ? 'bg-destructive/8 ring-destructive/30 ring-1 ring-inset' : 'bg-card'
      )}
    >
      <div>
        <div class="text-footnote text-muted-foreground md:text-nav-xs font-medium">Algorithm</div>
        <div
          class={cn(
            'text-headline mt-1 inline-flex items-center gap-1.5 md:text-[0.9375rem]',
            toneText(algoTone)
          )}
        >
          {#if bucket === 'flagged'}
            <TriangleAlert class={cn('size-4 shrink-0', toneGlyph(algoTone))} aria-hidden="true" />
          {:else}
            <Check class={cn('size-4 shrink-0', toneGlyph(algoTone))} aria-hidden="true" />
          {/if}
          {algoLabel}
        </div>
        <div class="text-subheadline text-muted-foreground mt-1 md:text-xs">{algoSub}</div>
      </div>
      <div class="grid place-items-center self-stretch sm:pt-3">
        {#if marker === 'disagree'}
          <span class="text-destructive-text text-footnote md:text-nav-xs font-semibold">
            ≠ Disagree
          </span>
        {:else if marker === 'agree'}
          <span class="text-muted-foreground text-footnote md:text-nav-xs font-semibold">
            = Agree
          </span>
        {:else}
          <span class="text-muted-foreground text-lg" aria-hidden="true">→</span>
        {/if}
      </div>
      <div>
        <div class="text-footnote text-muted-foreground md:text-nav-xs font-medium">AI grader</div>
        <div
          class={cn(
            'text-headline mt-1 flex items-baseline gap-2 md:text-[0.9375rem]',
            toneText(aiTone)
          )}
        >
          <span class="inline-flex items-center gap-1.5">
            {#if verdict === 'Excellent' || verdict === 'Good'}
              <Check class={cn('size-4 shrink-0', toneGlyph(aiTone))} aria-hidden="true" />
            {:else if verdict === 'Wrong'}
              <X class={cn('size-4 shrink-0', toneGlyph(aiTone))} aria-hidden="true" />
            {:else if verdict === 'Questionable'}
              <CircleHelp class={cn('size-4 shrink-0', toneGlyph(aiTone))} aria-hidden="true" />
            {/if}
            {verdict}
          </span>
          {#if score != null}<span
              class="text-muted-foreground text-subheadline font-normal tabular-nums md:text-xs"
            >
              {score}/100
            </span>{/if}
        </div>
        {#if summary}<div class="text-subheadline text-muted-foreground mt-1 md:text-xs">
            {summary}
          </div>{/if}
      </div>
    </div>
  {/if}
{/snippet}

{#snippet reasoning()}
  {#if verdict && (summary || issues.length > 0)}
    <div class={cn('bg-card rounded-xl border-l-[3px] p-4', toneBorder(aiTone))}>
      <div class="flex flex-wrap items-center gap-2">
        <span class="text-subheadline font-semibold md:text-xs">Why the AI graded it this way</span>
        <span class="text-footnote text-muted-foreground md:text-nav-xs ml-auto">
          {#if grade?.model}<span class="font-mono">{grade.model}</span>{/if}{#if grade?.durationMs}
            · <span class="tabular-nums">{grade.durationMs} ms</span>{/if}{#if grade?.promptVersion}
            · prompt v{grade.promptVersion}{/if}
        </span>
      </div>
      {#if summary}<p class="text-callout text-muted-foreground md:text-nav-sm mt-2">
          {summary}
        </p>{/if}
      {#if issues.length > 0}
        <ul class="mt-2.5 flex flex-col gap-1.5">
          {#each issues as issue, i (i)}
            <!-- The detail used to be a hover tooltip; a finger never hovers, so it is text. -->
            <li class="text-subheadline md:text-xs">
              <span
                class="bg-muted text-foreground md:text-nav-xs rounded-full px-2 py-0.5 text-xs"
                title={issue.code}
              >
                {issueLabel(issue.code)}{#if issue.severity}<span class="text-muted-foreground">
                    {` · ${issue.severity}`}
                  </span>{/if}
              </span>
              {#if issue.detail}<span class="text-muted-foreground ml-1">{issue.detail}</span>{/if}
            </li>
          {/each}
        </ul>
      {/if}
    </div>
  {/if}
{/snippet}

{#snippet dossier()}
  {#if detail}
    <div class="space-y-3">
      <div class="flex flex-wrap items-center justify-between gap-2">
        <svelte:element
          this={layout === 'page' ? 'h2' : 'h3'}
          class="text-footnote text-muted-foreground font-semibold md:text-xs"
        >
          Provenance dossier
        </svelte:element>
        <SegmentedControl
          items={views}
          bind:value={view}
          label="Dossier view"
          role="tablist"
          idPrefix={dossierTabIdPrefix}
          class="w-full sm:w-auto"
        />
      </div>

      <!-- Each review table owns its own focusable horizontal scroll region so it scrolls sideways
           inside the page without nested scroll containers. -->
      <div {...tabpanelProps(dossierTabIdPrefix, view)} class="min-w-0 space-y-3">
        {#if candidates.length > 0}
          <CandidateGrid {candidates} pickedKey={null} onpick={() => {}} readonly />
        {/if}

        {#if view === 'before'}
          <BeforeAfterView
            rows={beforeRows}
            values={finalValues}
            readonly={true}
            {fromFolder}
            fileName={detail.fileName}
            fromMeta={ext}
            {destinationPath}
            destFormat={ext}
            onset={noop}
            oncopy={noop}
          />
        {:else}
          <OriginMatrixView {matrix} />
        {/if}
      </div>
    </div>
  {:else if detailError}
    <LoadErrorState
      variant="banner"
      class="mx-0"
      title="Couldn't load provenance dossier"
      detail={detailError}
      retrying={loading}
      announceChannel="quality-dossier-error"
      onRetry={() => (row ? loader.retry(row.songId) : undefined)}
    />
  {:else if loading}
    <div
      role="status"
      aria-live="off"
      class="text-muted-foreground text-subheadline md:text-nav-sm flex items-center gap-2 py-8"
    >
      <Loader2 class="size-4 animate-spin" aria-hidden="true" /> Loading provenance dossier…
    </div>
  {/if}
{/snippet}

{#snippet regradeAction()}
  <Button onclick={onRegrade} busy={regradeBusy} class="rounded-full">
    {#if regradeBusy}<Loader2 class="animate-spin" aria-hidden="true" />{:else}<Sparkles
        aria-hidden="true"
      />{/if}
    <span class="max-md:sr-only">Re-grade</span>
  </Button>
{/snippet}

{#if layout === 'page'}
  <PageToolbarV2
    title={row ? cleanDisplayName(title) || 'Track' : 'Track'}
    meta={position}
    largeTitle={false}
    {back}
    actions={row && canRegrade ? regradeAction : undefined}
    grouped
  >
    {#snippet more(DropdownMenu)}
      {#if row}
        <DropdownMenu.Item onSelect={onCopy}>
          <Copy />
          Copy dossier
        </DropdownMenu.Item>
        <DropdownMenu.Item onSelect={() => void goto(timelineHref)}>
          <History />
          View timeline
        </DropdownMenu.Item>
      {/if}
    {/snippet}
  </PageToolbarV2>

  {#if !row}
    <p role="status" aria-live="off" class="text-body text-muted-foreground px-8 py-14 text-center">
      Loading track…
    </p>
  {:else}
    <div class="mx-auto flex w-full max-w-3xl flex-col gap-5 px-4 pt-3 pb-8 md:px-7">
      {@render head(64)}
      {@render verdictBlock()}
      {@render reasoning()}
      {@render dossier()}
      <div>
        <div class="text-footnote text-muted-foreground px-4 pb-1.5 md:px-0">{writeLabel}</div>
        <div
          class="bg-card text-footnote text-muted-foreground rounded-xl px-4 py-3 font-mono break-all"
        >
          {destinationPath || '—'}
        </div>
      </div>
    </div>
  {/if}
{:else}
  <div class="bg-card flex h-full min-h-0 flex-col overflow-hidden rounded-xl">
    {#if !row}
      <div class="text-muted-foreground text-nav grid flex-1 place-items-center p-6">
        Pick a track from the list.
      </div>
    {:else}
      <!-- Detail head -->
      <div class="border-separator shrink-0 border-b px-[18px] py-3.5">
        {@render head(52)}
      </div>

      <ScrollArea class="bg-background-grouped min-h-0 flex-1" data-mh-no-clearance="">
        <div class="space-y-3.5 px-[18px] py-3.5">
          {@render verdictBlock()}
          {@render reasoning()}
          {@render dossier()}
        </div>
      </ScrollArea>

      <!-- Action bar — the app's own Button, 28px to look at with a 44px hit area on touch. -->
      <div
        class="border-separator bg-card flex shrink-0 flex-wrap items-center gap-3 border-t px-[18px] py-3"
      >
        <div class="min-w-0 flex-1">
          <div class="text-muted-foreground text-nav-xs font-medium">{writeLabel}</div>
          <div class="text-muted-foreground text-nav-xs truncate font-mono" title={destinationPath}>
            {destinationPath || '—'}
          </div>
        </div>
        <Button
          variant="gray"
          size="sm"
          class="relative shrink-0 pointer-coarse:after:absolute pointer-coarse:after:-inset-x-1.5 pointer-coarse:after:-inset-y-2"
          onclick={onCopy}
        >
          <Copy aria-hidden="true" /> Copy dossier
        </Button>
        <Button
          variant="gray"
          size="sm"
          class="relative shrink-0 pointer-coarse:after:absolute pointer-coarse:after:-inset-x-1.5 pointer-coarse:after:-inset-y-2"
          href={timelineHref}
        >
          <History aria-hidden="true" /> View timeline
        </Button>
        {#if canRegrade}
          <Button
            size="sm"
            class="relative shrink-0 pointer-coarse:after:absolute pointer-coarse:after:-inset-x-1.5 pointer-coarse:after:-inset-y-2"
            busy={regradeBusy}
            onclick={onRegrade}
          >
            {#if regradeBusy}<Loader2 class="animate-spin" aria-hidden="true" />{:else}<Sparkles
                aria-hidden="true"
              />{/if}
            Re-grade
          </Button>
        {/if}
      </div>
    {/if}
  </div>
{/if}
