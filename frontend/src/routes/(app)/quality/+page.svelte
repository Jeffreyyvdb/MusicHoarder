<script lang="ts">
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import FilterChip from '#lib/components/v2/FilterChip.svelte';
  import { page } from '$app/state';
  import {
    fetchQualityOverview,
    fetchQualitySongs,
    gradeAllSongs,
    gradeOutdatedSongs,
    type QualityOverview,
    type QualityCategory
  } from '#lib/api-client.ts';
  import GradingNotices from '#lib/components/quality/GradingNotices.svelte';
  import QualityStatusCards from '#lib/components/quality/QualityStatusCards.svelte';
  import QualityFixesRow from '#lib/components/quality/QualityFixesRow.svelte';
  import QualityList from '#lib/components/quality/QualityList.svelte';
  import QualityDetail from '#lib/components/quality/QualityDetail.svelte';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SheetStatusNotice } from '#lib/components/ui/sheet-status-notice/index.ts';
  import { createAsyncResource } from '#lib/async-resource.svelte.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import { prefersReducedMotion } from '#lib/motion.ts';
  import { createGradingRunController } from '#lib/quality/grading-run.svelte.ts';
  import { qualityProgressStore } from '#lib/stores/quality-progress.svelte.ts';
  import {
    QUALITY_BUCKETS,
    VERDICT_TABS,
    issueLabel,
    qualityCategoryLabel
  } from '#lib/quality-ui.ts';
  import { cn, isAbortError } from '#lib/utils.ts';
  import { ChevronDown, History, Loader2, RefreshCw, Sparkles, X } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import { onMount, tick, untrack } from 'svelte';

  // The AI-quality workbench. Two shapes, split at lg rather than the usual md, because the
  // master-detail needs the width:
  //  - lg+: the desktop split view — bucket cards, algorithm patterns, verdict chips, and the
  //    worst-first list beside the selected song's detail.
  //  - below lg: a drill-down with ONE scroller per page. The list page carries the buckets and
  //    top issues as inset lists and the songs as rows; a row pushes /quality?detail=<id>, whose
  //    nav bar goes Back to the list. (`detail`, not `song`: tab memory treats `song` as a
  //    one-shot parameter and would fold the detail into its list.)
  // The selected song lives in the URL at both widths, so a deep link opens it either way.

  let overview = $state<QualityOverview | null>(null);
  let isLoading = $state(true);
  let error = $state<string | null>(null);
  let destroyed = false;

  const admin = $derived(isAdmin(page.data.user));
  const gradingRun = createGradingRunController({
    user: () => page.data.user,
    progressStore: qualityProgressStore,
    gradeAll: gradeAllSongs,
    gradeOutdated: gradeOutdatedSongs,
    onComplete: () => loadOverview()
  });

  const gradeDisabledTitle = $derived(
    !gradingRun.aiGradingConfigured
      ? 'AI quality grading is not turned on for this server'
      : !gradingRun.aiGradingEnabled
        ? 'AI quality grading is turned off in Settings'
        : undefined
  );

  let category = $state<QualityCategory>('silent');
  let categoryInit = false;
  const songsResource = createAsyncResource(
    (cat: QualityCategory) => fetchQualitySongs(cat, 0, 300),
    { fallbackError: 'Failed to load quality tracks' }
  );
  const songs = $derived(songsResource.data?.items ?? []);
  const songsTotal = $derived(songsResource.data?.total ?? 0);
  const songsLoading = $derived(songsResource.isLoading && !songsResource.isRetrying);
  const songsLoaded = $derived(songsResource.isReady);
  let issueFilter = $state<string | null>(null);

  const narrowQuery = new IsMobile(1024);
  const narrow = $derived(narrowQuery.current);

  const detailParam = $derived.by(() => {
    const n = Number(page.url.searchParams.get('detail'));
    return Number.isInteger(n) && n > 0 ? n : null;
  });

  let overviewController: AbortController | null = null;

  async function loadOverview() {
    if (destroyed) return;
    overviewController?.abort();
    const controller = new AbortController();
    overviewController = controller;
    isLoading = true;
    try {
      // Grading progress is the admin's to see; everyone else (the demo account) gets the rollups alone.
      const [ov] = await Promise.all([
        fetchQualityOverview(controller.signal),
        gradingRun.loadProgress()
      ]);
      if (destroyed || controller.signal.aborted) return;
      overview = ov;
      error = null;
      if (!categoryInit) {
        categoryInit = true;
        category = ov.silentFailureCount > 0 ? 'silent' : ov.flaggedCount > 0 ? 'flagged' : 'all';
      }
    } catch (e) {
      if (destroyed || controller.signal.aborted || isAbortError(e)) return;
      error = e instanceof Error ? e.message : 'Failed to load quality overview';
    } finally {
      if (overviewController === controller) overviewController = null;
      if (!destroyed && !controller.signal.aborted) isLoading = false;
    }
  }

  onMount(() => {
    void loadOverview();
    return () => {
      destroyed = true;
      gradingRun.destroy();
      overviewController?.abort();
      overviewController = null;
    };
  });

  // Reload the list whenever the category changes (or the overview reloads after a re-grade).
  $effect(() => {
    if (!overview) return;
    const cat = category;
    void songsResource.load(cat);
    return () => {
      songsResource.cancel();
    };
  });

  function withDetail(id: number | null): string {
    const url = new URL(page.url.href);
    if (id == null) url.searchParams.delete('detail');
    else url.searchParams.set('detail', String(id));
    return `${url.pathname}${url.search}`;
  }

  function selectCategory(c: QualityCategory) {
    category = c;
    issueFilter = null;
    void revealList();
  }

  // On the drill-down a bucket or issue row changes the song list further down the page. When
  // that list's header is below the fold the tap would seem to do nothing, so bring it into view
  // (HIG scroll views: scroll automatically when relevant content is no longer in view). The
  // anchor's scroll-margin keeps it clear of the sticky nav bar.
  let listAnchor = $state<HTMLElement | null>(null);
  async function revealList() {
    if (!narrow) return;
    await tick();
    const el = listAnchor;
    const root = listScroller;
    if (!el || !root) return;
    const top = el.getBoundingClientRect().top;
    const view = root.getBoundingClientRect();
    // The scroller runs under the floating tab bar and mini player; its bottom padding is their
    // height (--mh-content-pad), so what is really visible ends that much higher.
    const visibleBottom = view.bottom - (parseFloat(getComputedStyle(root).paddingBottom) || 0);
    // Already showing: the header sits in view with room for a few rows under it.
    if (top >= view.top && top <= visibleBottom - 200) return;
    el.scrollIntoView({ block: 'start', behavior: prefersReducedMotion() ? 'auto' : 'smooth' });
  }

  // The split view swaps the detail in place (a replace, so Back leaves the page rather than
  // walking every row you looked at); the drill-down's rows are links that push.
  function selectSong(id: number) {
    void replaceUrl(withDetail(id));
  }

  function handleRegraded() {
    // Re-grade may move the song between buckets — refresh counts + the list.
    void loadOverview();
  }

  const displayedSongs = $derived(
    issueFilter ? songs.filter((s) => s.issues.some((i) => i.code === issueFilter)) : songs
  );

  // The URL's song while it is in the list; otherwise the split view shows the first row and the
  // drill-down shows the list.
  const selectedId = $derived.by(() => {
    if (detailParam != null && displayedSongs.some((s) => s.songId === detailParam))
      return detailParam;
    return narrow ? null : (displayedSongs[0]?.songId ?? null);
  });
  const selectedRow = $derived(displayedSongs.find((s) => s.songId === selectedId) ?? null);
  const showDetailPage = $derived(narrow && detailParam != null);

  // A pushed detail whose song is not in the list (a deep link into another bucket, or a re-grade
  // that moved it out) goes back to the list rather than showing an empty page.
  $effect(() => {
    if (!showDetailPage || !songsLoaded || songsLoading) return;
    if (!displayedSongs.some((s) => s.songId === detailParam)) {
      void replaceUrl(untrack(() => withDetail(null)));
    }
  });

  const position = $derived.by(() => {
    const i = displayedSongs.findIndex((s) => s.songId === selectedId);
    return i < 0
      ? undefined
      : `${(i + 1).toLocaleString()} of ${displayedSongs.length.toLocaleString()}`;
  });

  // The list page's scroll position survives a trip into a detail and back (the two pages are
  // separate scrollers, and the list's is recreated on return).
  let listScroller = $state<HTMLElement | null>(null);
  let savedListScroll = 0;
  function rememberListScroll() {
    savedListScroll = listScroller?.scrollTop ?? 0;
  }
  $effect(() => {
    const el = listScroller;
    if (!el || savedListScroll === 0) return;
    const frame = requestAnimationFrame(() => (el.scrollTop = savedListScroll));
    return () => cancelAnimationFrame(frame);
  });

  const lib = $derived(overview?.library ?? null);
  const coveragePct = $derived(overview ? Math.round(overview.coverage * 100) : 0);
  const avgScore = $derived(lib?.averageScore ?? null);
  const headerMeta = $derived(
    lib
      ? `${lib.graded.toLocaleString()} of ${overview?.gradeableTotal.toLocaleString()} graded · ${coveragePct}% coverage${avgScore != null ? ` · avg ${avgScore}` : ''}`
      : isLoading
        ? null
        : 'An AI grader checks each enrichment so you can benchmark the algorithm'
  );

  const tabCounts = $derived<Record<QualityCategory, number>>({
    all: lib?.graded ?? 0,
    wrong: lib?.verdicts.wrong ?? 0,
    questionable: lib?.verdicts.questionable ?? 0,
    good: lib?.verdicts.good ?? 0,
    excellent: lib?.verdicts.excellent ?? 0,
    ungradeable: lib?.verdicts.ungradeable ?? 0,
    'wrong-or-questionable': overview?.aiFlaggedCount ?? 0,
    silent: overview?.silentFailureCount ?? 0,
    flagged: overview?.flaggedCount ?? 0,
    verified: overview?.verifiedCleanCount ?? 0
  });

  // Re-grading the library queues every gradeable song for the LLM — whatever changed since its
  // last grade spends OpenRouter credits — and it is now the one tint-filled control on the page,
  // so it asks first. The outdated-only pass (a smaller, deliberate choice in More) does not.
  let confirmGradeAll = $state(false);

  async function onGradeAll() {
    const result = await gradingRun.start('all');
    if (result.status === 'started') {
      toast.success(`Queued ${result.enqueued.toLocaleString()} songs for grading`);
    } else if (result.status === 'empty') {
      toast.success('Everything is up to date', { description: 'No songs needed grading.' });
    } else if (result.status === 'error') {
      toast.error(result.error instanceof Error ? result.error.message : 'Failed to start grading');
    }
  }

  async function onGradeOutdated() {
    const result = await gradingRun.start('outdated');
    if (result.status === 'started') {
      toast.success(`Queued ${result.enqueued.toLocaleString()} outdated songs for re-grading`);
    } else if (result.status === 'empty') {
      toast.success('Everything is up to date', {
        description: 'No outdated songs needed re-grading.'
      });
    } else if (result.status === 'error') {
      toast.error(result.error instanceof Error ? result.error.message : 'Failed to start grading');
    }
  }

  function onSelectIssue(code: string) {
    // Jump to the full graded set so the issue is findable across the whole library.
    if (category !== 'all') category = 'all';
    issueFilter = code;
    void revealList();
  }
</script>

{#snippet gradeActions()}
  <Button
    onclick={() => (confirmGradeAll = true)}
    disabled={!gradingRun.canTrigger}
    title={gradeDisabledTitle}
    class="rounded-full"
  >
    {#if gradingRun.running}<Loader2 class="animate-spin" aria-hidden="true" />{:else}<Sparkles
        aria-hidden="true"
      />{/if}
    <span class="max-md:sr-only">Re-grade library</span>
  </Button>
{/snippet}

<!-- ── the list page's nav bar (both shapes) ─────────────────────────────────── -->
{#snippet listToolbar()}
  <PageToolbarV2
    title="AI quality"
    meta={headerMeta}
    metaFrom="lg"
    actions={admin ? gradeActions : undefined}
    grouped
  >
    {#snippet more(DropdownMenu)}
      {#if admin && overview && overview.outdatedCount > 0}
        <!-- Grades made with an older prompt or model: re-grade just those. -->
        <DropdownMenu.Item onSelect={onGradeOutdated} disabled={!gradingRun.canTrigger}>
          <History />
          Re-grade {overview.outdatedCount.toLocaleString()} outdated
        </DropdownMenu.Item>
      {/if}
      <DropdownMenu.Item onSelect={loadOverview}>
        <RefreshCw />
        Refresh
      </DropdownMenu.Item>
    {/snippet}
  </PageToolbarV2>
{/snippet}

<!-- Configuration, credit and failure notices, and a running pass's progress. -->
{#snippet notices()}
  <GradingNotices run={gradingRun} target="tracks" progressLabel="Grading progress" />
{/snippet}

<!-- The list section's header on the drill-down: which songs it shows, as a pull-down of every
     category (the three buckets, then the verdicts) with counts, plus the issue filter. -->
{#snippet categoryPicker()}
  <div class="flex flex-wrap items-center justify-between gap-2">
    <LazyDropdownMenu>
      {#snippet trigger({ props })}
        <!-- 26px (the 18px header line plus its padding) and 9px of pseudo-element either
             side: a 44pt target that does not push the section down. -->
        <button
          {...props}
          type="button"
          class="text-primary focus-ring relative -my-1 inline-flex items-center gap-1 rounded-md py-1 font-semibold pointer-coarse:after:absolute pointer-coarse:after:-inset-x-2 pointer-coarse:after:-inset-y-[9px]"
        >
          {qualityCategoryLabel(category)}
          <span class="text-muted-foreground font-normal tabular-nums">
            {tabCounts[category].toLocaleString()}
          </span>
          <ChevronDown class="size-3.5" aria-hidden="true" />
          <span class="sr-only">— change what the list shows</span>
        </button>
      {/snippet}
      {#snippet content(DropdownMenu)}
        <DropdownMenu.Content align="start" class="min-w-60">
          <DropdownMenu.RadioGroup
            value={category}
            onValueChange={(v) => selectCategory(v as QualityCategory)}
          >
            {#each QUALITY_BUCKETS as b (b.id)}
              <DropdownMenu.RadioItem value={b.id}>
                <span class="flex-1">{b.label}</span>
                <span class="text-muted-foreground tabular-nums">
                  {tabCounts[b.id].toLocaleString()}
                </span>
              </DropdownMenu.RadioItem>
            {/each}
            <DropdownMenu.Separator />
            {#each VERDICT_TABS as t (t.id)}
              <DropdownMenu.RadioItem value={t.id}>
                <span class="flex-1">{t.label}</span>
                <span class="text-muted-foreground tabular-nums">
                  {tabCounts[t.id].toLocaleString()}
                </span>
              </DropdownMenu.RadioItem>
            {/each}
          </DropdownMenu.RadioGroup>
        </DropdownMenu.Content>
      {/snippet}
    </LazyDropdownMenu>
    {#if issueFilter}
      {@render issuePill()}
    {/if}
  </div>
{/snippet}

<!-- The active issue filter as a removable token, in words ("Wrong recording ✕"); its 44pt hit
     area grows sideways as well as up and down. -->
{#snippet issuePill()}
  {@const label = issueFilter ? issueLabel(issueFilter) : ''}
  <button
    type="button"
    onclick={() => (issueFilter = null)}
    aria-label="Clear the issue filter {label}"
    title={issueFilter ?? undefined}
    class="mh-target-min bg-primary/12 text-primary focus-ring relative gap-1.5 rounded-full px-2.5 py-0.5 text-xs pointer-coarse:after:absolute pointer-coarse:after:-inset-x-2 pointer-coarse:after:-inset-y-2.5"
  >
    <span>{label}</span>
    <X class="size-3" aria-hidden="true" />
  </button>
{/snippet}

{#if showDetailPage}
  <!-- Drill-down, level 2: one song. QualityDetail renders the nav bar as this scroller's first
       child. -->
  <div class="bg-background-grouped flex min-h-0 flex-1 flex-col">
    {#key detailParam}
      <ScrollArea class="min-h-0 flex-1" viewportClass="overscroll-contain">
        <QualityDetail
          layout="page"
          row={selectedRow}
          back={{ label: 'AI quality', href: withDetail(null) }}
          {position}
          onRegraded={handleRegraded}
        />
      </ScrollArea>
    {/key}
  </div>
{:else}
  <div class="bg-background-grouped flex min-h-0 flex-1 flex-col">
    <!-- The page's one scroller. On a desktop its content is a flex column, so the split view
         grows to fill the viewport when there is room while keeping a height floor (below) so the
         blocks above can never squeeze the detail into a sliver. -->
    <ScrollArea
      bind:viewportRef={listScroller}
      class="min-h-0 flex-1 lg:[&>[data-slot=scroll-area-viewport]>*]:flex lg:[&>[data-slot=scroll-area-viewport]>*]:flex-col"
      viewportClass="overscroll-contain"
    >
      {@render listToolbar()}

      <div
        class={cn(
          'mx-auto flex w-full flex-col gap-7 pt-2 pb-8 md:px-7 md:pt-6',
          narrow ? 'max-w-3xl' : 'gap-4 lg:flex-1'
        )}
      >
        {@render notices()}

        {#if error && !(overview && lib)}
          <LoadErrorState
            variant="row"
            title="Couldn't load quality rollups"
            detail={error}
            onRetry={loadOverview}
            retrying={isLoading}
          />
        {:else if isLoading && !(overview && lib)}
          <SheetStatusNotice
            kind="loading"
            message="Loading quality rollups…"
            announceChannel="quality-rollups-loading"
            class="text-body md:text-nav"
          />
        {:else if overview && lib}
          {#if error}
            <LoadErrorState
              variant="banner"
              title="Couldn't refresh quality rollups"
              detail={error}
              onRetry={loadOverview}
              retrying={isLoading}
              class="shrink-0"
            />
          {/if}
          {#if narrow}
            <!-- Drill-down, level 1. -->
            <QualityStatusCards
              layout="rows"
              flagged={overview.flaggedCount}
              silent={overview.silentFailureCount}
              verified={overview.verifiedCleanCount}
              graded={lib.graded}
              active={category}
              onSelect={selectCategory}
            />
            <QualityFixesRow layout="rows" topIssues={lib.topIssues} {onSelectIssue} />
            {#if lib.graded === 0}
              <p class="text-body text-muted-foreground px-8 py-8 text-center md:px-4">
                {#if admin}
                  Nothing graded yet. Use Re-grade library to start grading, or grade a single song
                  from its provenance timeline.
                {:else}
                  Nothing graded yet.
                {/if}
              </p>
            {:else}
              <div bind:this={listAnchor} class="scroll-mt-[calc(var(--mh-navbar-h,0px)+8px)]">
                <QualityList
                  layout="inline"
                  songs={displayedSongs}
                  {selectedId}
                  loading={songsLoading}
                  error={songsResource.error}
                  retrying={songsResource.isRetrying}
                  onretry={() => void songsResource.retry()}
                  total={issueFilter ? null : songsTotal}
                  hrefFor={(id) => withDetail(id)}
                  onNavigate={rememberListScroll}
                  header={categoryPicker}
                />
              </div>
            {/if}
          {:else}
            <!-- The desktop split view. -->
            <div class="shrink-0">
              <QualityStatusCards
                flagged={overview.flaggedCount}
                silent={overview.silentFailureCount}
                verified={overview.verifiedCleanCount}
                graded={lib.graded}
                active={category}
                onSelect={selectCategory}
              />
            </div>
            <div class="shrink-0">
              <QualityFixesRow topIssues={lib.topIssues} {onSelectIssue} />
            </div>

            {#if lib.graded === 0}
              <div class="bg-card text-muted-foreground text-nav rounded-xl px-4 py-10 text-center">
                {#if admin}
                  Nothing graded yet. Use <span class="text-foreground font-medium">
                    Re-grade library
                  </span> to start grading, or grade a single song from the Provenance &amp; review page.
                {:else}
                  Nothing graded yet.
                {/if}
              </div>
            {:else}
              <!-- Verdict chips (the same categories as the cards, by AI verdict). -->
              <div
                class="flex shrink-0 flex-wrap items-center gap-2"
                role="group"
                aria-label="Show songs"
              >
                {#each VERDICT_TABS as t (t.id)}
                  <FilterChip
                    pressed={category === t.id}
                    onclick={() => selectCategory(t.id)}
                    count={tabCounts[t.id]}
                  >
                    {#if t.dot}<span class={cn('size-2 rounded-full', t.dot)} aria-hidden="true"
                      ></span>{/if}
                    {t.label}
                  </FilterChip>
                {/each}
                {#if issueFilter}
                  <span class="ml-auto">{@render issuePill()}</span>
                {/if}
              </div>

              <!-- Master–detail split: the grid grows to fill the remaining height but never below
                   a usable floor, so each pane keeps real height and scrolls internally, once. -->
              <div class="grid min-h-[640px] flex-1 grid-cols-[340px_1fr] grid-rows-1 gap-3">
                <div class="min-h-0">
                  <QualityList
                    songs={displayedSongs}
                    {selectedId}
                    onSelect={selectSong}
                    loading={songsLoading}
                    error={songsResource.error}
                    retrying={songsResource.isRetrying}
                    onretry={() => void songsResource.retry()}
                    total={issueFilter ? null : songsTotal}
                  />
                </div>
                <div class="min-h-0">
                  <QualityDetail row={selectedRow} onRegraded={handleRegraded} />
                </div>
              </div>
            {/if}
          {/if}
        {/if}
      </div>
    </ScrollArea>
  </div>
{/if}

{#if admin}
  <AlertDialog.Root bind:open={confirmGradeAll}>
    <AlertDialog.Content>
      <AlertDialog.Header>
        <AlertDialog.Title>Re-grade the library?</AlertDialog.Title>
        <AlertDialog.Description>
          {overview
            ? `Queues all ${overview.gradeableTotal.toLocaleString()} gradeable songs for the AI grader.`
            : 'Queues every gradeable song for the AI grader.'}
          Songs unchanged since their last grade are skipped; the rest use your OpenRouter credits.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
        <AlertDialog.Action
          onclick={() => {
            confirmGradeAll = false;
            void onGradeAll();
          }}
        >
          Re-grade
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>
{/if}
